using System.Collections.Immutable;
using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Schema;
using Plank.Writing;
using Plank.Writing.Thrift;

namespace Plank.Tests.Reading;

// Without an offset index, OpenPages() scans the page headers. A header that declares an impossible compressed size
// is a corrupt file, whatever the size, for the page metadata scan and for the page cursor alike.
internal sealed class PageMetadataScanOverflowTests
{
    [Test]
    [Arguments(ParquetDataPageVersion.V1, 1_000_000)]
    [Arguments(ParquetDataPageVersion.V1, int.MaxValue)]
    [Arguments(ParquetDataPageVersion.V2, int.MaxValue - 1)]
    [Arguments(ParquetDataPageVersion.V2, int.MaxValue)]
    public void OversizedCompressedPageSizeIsCorrupt(ParquetDataPageVersion version, int compressedPageSize)
    {
        var file = Write(version, compressedPageSize);
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(file, writable: false));
        var metadata = reader.RowGroups[0].GetColumnMetadata(0);
        if (metadata.HasOffsetIndex)
            throw new InvalidOperationException("The page metadata must come from a page header scan.");
        Assert.Throws<CorruptParquetException>(() =>
        {
            using var pages = metadata.OpenPages();
            _ = pages.Count;
        });
        // The data read paths walk the same headers with the page cursor.
        Assert.Throws<CorruptParquetException>(() =>
        {
            foreach (var buffer in reader.RowGroups[0].Column<int>(0))
                _ = buffer.Values.Length;
        });
        Assert.Throws<CorruptParquetException>(() =>
        {
            foreach (var buffer in reader.RowGroups[0].NestedColumn<int>(0))
                _ = buffer.Values.Count;
        });
    }

    static byte[] Write(ParquetDataPageVersion version, int compressedPageSize)
    {
        var schema = new ParquetSchema([
            ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.Int32,
                new ColumnOptions(encodings: ImmutableArray.Create(EncodingKind.Plain)))
        ]);
        using var output = new MemoryStream();
        using (var writer = schema.CreateWriter(output, new ParquetWriterOptions
        {
            Compression = CompressionKind.None, DataPageVersion = version, WritePageIndexes = false
        }))
        {
            var column = writer.CreateSerializedColumn<int>(schema.LeafColumns[0]);
            column.Serialize([1, 2, 3, 4]);
            ref var page = ref column.Pages[0];
            var size = page.Content.WrittenLength;
            page.Header.Reset();
            if (version == ParquetDataPageVersion.V1)
                ParquetMetadataThriftWriter.WriteDataPageHeaderV1(ref page.Header, page.ValueCount, page.Encoding,
                    size, compressedPageSize, page.Statistics, null);
            else
                ParquetMetadataThriftWriter.WriteDataPageHeaderV2(ref page.Header, page.RowCount, page.ValueCount,
                    page.NullCount, page.RepetitionLevelsByteLength, page.DefinitionLevelsByteLength, page.Encoding,
                    size, compressedPageSize, false, page.Statistics, null);
            writer.StartRowGroup().Write(column);
            writer.CloseFile();
        }
        return output.ToArray();
    }
}

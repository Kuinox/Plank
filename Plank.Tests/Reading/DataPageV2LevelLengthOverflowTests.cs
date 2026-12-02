using System.Collections.Immutable;
using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Schema;
using Plank.Writing;
using Plank.Writing.Thrift;

namespace Plank.Tests.Reading;

// DataPageV2 level byte lengths are two unsigned header fields; lengths whose sum does not fit the page, including
// sums past Int32.MaxValue, are a corrupt file.
internal sealed class DataPageV2LevelLengthOverflowTests
{
    [Test]
    [Arguments((uint)int.MaxValue, false)]
    [Arguments((uint)int.MaxValue, true)]
    [Arguments((uint)int.MaxValue - 1, true)]
    public void OversizedLevelLengthsAreCorrupt(uint length, bool repetition)
    {
        var file = Write(length, repetition);
        foreach (var nested in new[] { false, true })
        {
            using var reader = new ParquetReader();
            reader.Reset(new MemoryStream(file, writable: false));
            var group = reader.RowGroups[0];
            Assert.Throws<CorruptParquetException>(() =>
            {
                if (nested)
                    foreach (var buffer in group.NestedColumn<int>(0))
                        _ = buffer.Values.Count;
                else
                    foreach (var buffer in group.Column<int?>(0))
                        _ = buffer.Values.Length;
            });
        }
    }

    // An optional column, so the page has a non-empty definition-level stream to add to the oversized length.
    static byte[] Write(uint length, bool repetition)
    {
        var schema = new ParquetSchema([
            ColumnDefinition.OptionalLeaf("value", ParquetPhysicalType.Int32,
                new ColumnOptions(encodings: ImmutableArray.Create(EncodingKind.Plain)))
        ]);
        using var output = new MemoryStream();
        using (var writer = schema.CreateWriter(output, new ParquetWriterOptions
            { Compression = CompressionKind.None, DataPageVersion = ParquetDataPageVersion.V2 }))
        {
            var column = writer.CreateSerializedColumn<int?>(schema.LeafColumns[0]);
            column.Serialize([1, null, 3, 4]);
            ref var page = ref column.Pages[0];
            if (page.DefinitionLevelsByteLength == 0)
                throw new InvalidOperationException("Expected definition levels.");
            var repetitionLength = repetition ? length : page.RepetitionLevelsByteLength;
            var definitionLength = repetition ? page.DefinitionLevelsByteLength : length;
            var size = page.Content.WrittenLength;
            page.Header.Reset();
            ParquetMetadataThriftWriter.WriteDataPageHeaderV2(ref page.Header, page.RowCount, page.ValueCount,
                page.NullCount, repetitionLength, definitionLength, page.Encoding, size, size, false,
                page.Statistics, null);
            writer.StartRowGroup().Write(column);
            writer.CloseFile();
        }
        return output.ToArray();
    }
}

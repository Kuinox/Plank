using System.Collections.Immutable;
using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Schema;
using Plank.Writing;
using Plank.Writing.PageStrategy;
using Plank.Writing.Thrift;

namespace Plank.Tests.Reading;

// The whole-page decoder behind NestedColumn must reject the same malformed dictionary pages as the flat decoders.
internal sealed class NestedDictionaryPageValidationTests
{
    static readonly int[] Values = [1, 2, 3, 1, 2, 3, 1, 2, 3, 1, 2, 3, 1, 2, 3, 1, 2, 3, 1, 2];

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void RequiredV2PageWithLevelBytesIsRejected(bool definition)
    {
        // Three bytes of "levels" in front of valid dictionary indexes, declared in the page header.
        var file = Write(ParquetDataPageVersion.V2, (ref Page page, byte[] content) =>
        {
            byte[] rewritten = [0, 0, 0, .. content];
            WriteHeader(ref page, ParquetDataPageVersion.V2, rewritten.Length,
                repetitionLevelsByteLength: definition ? 0u : 3u, definitionLevelsByteLength: definition ? 3u : 0u);
            return rewritten;
        });

        AssertBothPathsReject(file);
    }

    [Test]
    [Arguments(ParquetDataPageVersion.V1)]
    [Arguments(ParquetDataPageVersion.V2)]
    public void ZeroLengthDictionaryRleRunIsRejected(ParquetDataPageVersion version)
    {
        // An RLE run header of 0 (no values) with its index value, placed before the page's real runs.
        var file = Write(version, (ref Page page, byte[] content) =>
        {
            var bitWidth = content[0];
            var valueWidth = (bitWidth + 7) / 8;
            byte[] rewritten = [bitWidth, 0x00, .. new byte[valueWidth], .. content.AsSpan(1)];
            WriteHeader(ref page, version, rewritten.Length, 0, 0);
            return rewritten;
        });

        AssertBothPathsReject(file);
    }

    [Test]
    [Arguments(ParquetDataPageVersion.V1)]
    [Arguments(ParquetDataPageVersion.V2)]
    public void EmptyDictionaryLiteralRunIsRejected(ParquetDataPageVersion version)
    {
        var file = Write(version, (ref Page page, byte[] content) =>
        {
            // Insert a bit-packed run with zero groups after the bit width.
            byte[] rewritten = [content[0], 0x01, .. content.AsSpan(1)];
            WriteHeader(ref page, version, rewritten.Length, 0, 0);
            return rewritten;
        });

        AssertBothPathsReject(file);
    }

    static void AssertBothPathsReject(byte[] file)
    {
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(file, writable: false));
        var group = reader.RowGroups[0];
        Assert.Throws<CorruptParquetException>(() =>
        {
            foreach (var buffer in group.Column<int>(0))
                _ = buffer.Values.Length;
        });
        Assert.Throws<CorruptParquetException>(() =>
        {
            foreach (var buffer in group.NestedColumn<int>(0))
                _ = buffer.Values.Count;
        });
    }

    delegate byte[] RewritePage(ref Page page, byte[] content);

    static byte[] Write(ParquetDataPageVersion version, RewritePage rewrite)
    {
        var schema = new ParquetSchema([
            ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.Int32,
                new ColumnOptions(encodings: ImmutableArray.Create(EncodingKind.RleDictionary)),
                pageStrategy: ForceDictionaryPageStrategy.Shared)
        ]);
        using var output = new MemoryStream();
        using (var writer = schema.CreateWriter(output, new ParquetWriterOptions
            { Compression = CompressionKind.None, DataPageVersion = version }))
        {
            var column = writer.CreateSerializedColumn<int>(schema.LeafColumns[0]);
            column.Serialize(Values);
            var rewritten = 0;
            for (var i = 0; i < column.Pages.Count; i++)
            {
                ref var page = ref column.Pages[i];
                if (page.Kind == PageKind.Dictionary)
                    continue;
                if (page.Encoding != EncodingKind.RleDictionary)
                    throw new InvalidOperationException($"Expected a dictionary-encoded data page, got {page.Encoding}.");
                var content = new byte[page.Content.WrittenLength];
                page.Content.CopyTo(content);
                var replacement = rewrite(ref page, content);
                page.Content.Reset();
                page.Content.Write(replacement);
                page.UncompressedContentSize = replacement.Length;
                rewritten++;
            }
            if (rewritten != 1)
                throw new InvalidOperationException($"Expected one data page, got {rewritten}.");
            writer.StartRowGroup().Write(column);
            writer.CloseFile();
        }
        return output.ToArray();
    }

    static void WriteHeader(ref Page page, ParquetDataPageVersion version, int size,
        uint repetitionLevelsByteLength, uint definitionLevelsByteLength)
    {
        page.RepetitionLevelsByteLength = repetitionLevelsByteLength;
        page.DefinitionLevelsByteLength = definitionLevelsByteLength;
        page.Header.Reset();
        if (version == ParquetDataPageVersion.V1)
            ParquetMetadataThriftWriter.WriteDataPageHeaderV1(ref page.Header, page.ValueCount, page.Encoding,
                size, size, page.Statistics, null);
        else
            ParquetMetadataThriftWriter.WriteDataPageHeaderV2(ref page.Header, page.RowCount, page.ValueCount,
                page.NullCount, repetitionLevelsByteLength, definitionLevelsByteLength, page.Encoding, size, size,
                false, page.Statistics, null);
    }
}

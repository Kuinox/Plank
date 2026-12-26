using System.Buffers.Binary;
using System.Collections.Immutable;
using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Schema;
using Plank.Writing;
using Plank.Writing.Thrift;

namespace Plank.Tests.Reading;

// A repetition level r >= 1 continues the r-th repeated field, so that field holds an element and the definition level
// must reach that field's own level. A continuation that is also empty (or null) cannot be built into a row.
internal sealed class NestedLevelPairValidationTests
{
    [Test]
    [Arguments(ParquetDataPageVersion.V1)]
    [Arguments(ParquetDataPageVersion.V2)]
    public void ValidLevelsAreRead(ParquetDataPageVersion version)
    {
        // Rows [1] [2, 3] [4].
        var file = Write(version, [0, 0, 1, 0], [1, 1, 1, 1], [1, 2, 3, 4]);
        var levels = ReadLevels(file);
        if (levels != "rep=[0,0,1,0] def=[1,1,1,1] values=[1,2,3,4]")
            throw new InvalidOperationException($"Unexpected levels: {levels}");
    }

    [Test]
    [Arguments(ParquetDataPageVersion.V1)]
    [Arguments(ParquetDataPageVersion.V2)]
    public void ContinuationWithEmptyDefinitionIsRejected(ParquetDataPageVersion version)
    {
        // Position 2 continues the list of row 1 (rep 1) but says the list is empty (def 0).
        var file = Write(version, [0, 0, 1, 0], [1, 1, 0, 1], [1, 2, 4]);
        var error = Assert.Throws<CorruptParquetException>(() => ReadLevels(file));
        if (!error.Message.Contains("repetition level 1", StringComparison.Ordinal))
            throw new InvalidOperationException($"Unexpected message: {error.Message}");
    }

    [Test]
    public void OptionalListContinuationBelowListLevelIsRejected()
    {
        // optional list<optional int32>: def 0 = null list, 1 = empty list, 2 = null element, 3 = value.
        // A continuation (rep 1) needs def >= 2; def 2 (null element) is valid, def 1 is not.
        var valid = Write(ParquetDataPageVersion.V2, [0, 1, 0], [3, 2, 3], [1, 2], optional: true);
        var levels = ReadLevels(valid);
        if (levels != "rep=[0,1,0] def=[3,2,3] values=[1,2]")
            throw new InvalidOperationException($"Unexpected levels: {levels}");

        var invalid = Write(ParquetDataPageVersion.V2, [0, 1, 0], [3, 1, 3], [1, 2], optional: true);
        Assert.Throws<CorruptParquetException>(() => ReadLevels(invalid));
    }

    // The value counts agree here, so only the repetition levels show that a row is missing.
    [Test]
    [Arguments(ParquetDataPageVersion.V1, false)]
    [Arguments(ParquetDataPageVersion.V2, false)]
    [Arguments(ParquetDataPageVersion.V2, true)]
    public void LevelsWithFewerRowsThanTheRowGroupAreRejected(ParquetDataPageVersion version, bool pruner)
    {
        // Rows [1, 2] [3] in a row group of three rows.
        var file = Write(version, [0, 1, 0], [1, 1, 1], [1, 2, 3], declaredRows: 3);
        var error = Assert.Throws<CorruptParquetException>(() =>
            ReadLevels(file, pruner ? static (in ParquetDataPageMetadata _) => true : null));
        if (!error.Message.Contains("has 2 rows but row group 0 has 3 rows", StringComparison.Ordinal))
            throw new InvalidOperationException($"Unexpected message: {error.Message}");
    }

    static string ReadLevels(byte[] file, ParquetPagePruner? pruner = null)
    {
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(file, writable: false), pruner);
        var repetition = new List<int>();
        var definition = new List<int>();
        var values = new List<int>();
        foreach (var buffer in reader.RowGroups[0].NestedColumn<int>(0))
        {
            repetition.AddRange(buffer.RepetitionLevels.ToArray());
            definition.AddRange(buffer.DefinitionLevels.ToArray());
            values.AddRange(buffer.Values.Values.ToArray());
        }
        return $"rep=[{string.Join(",", repetition)}] def=[{string.Join(",", definition)}] " +
            $"values=[{string.Join(",", values)}]";
    }

    // Writes a one-page list column, then replaces the page's levels and values with the given ones.
    static byte[] Write(ParquetDataPageVersion version, int[] repetition, int[] definition, int[] values,
        bool optional = false, int? declaredRows = null)
    {
        var options = new ColumnOptions(encodings: ImmutableArray.Create(EncodingKind.Plain));
        var schema = new ParquetSchema([
            optional
                ? ColumnDefinition.List("numbers",
                    ColumnDefinition.OptionalLeaf("element", ParquetPhysicalType.Int32, options),
                    repetition: ParquetRepetition.Optional)
                : ColumnDefinition.List("numbers",
                    ColumnDefinition.RequiredLeaf("element", ParquetPhysicalType.Int32, options),
                    repetition: ParquetRepetition.Required)
        ]);
        var maxDefinition = optional ? 3 : 1;
        using var output = new MemoryStream();
        using (var writer = schema.CreateWriter(output, new ParquetWriterOptions
            { Compression = CompressionKind.None, DataPageVersion = version }))
        {
            var rowCount = declaredRows ?? repetition.Count(static r => r == 0);
            var levelCount = repetition.Length;
            var nullCount = definition.Count(d => d != maxDefinition);
            var page = BuildPage(version, repetition, definition, maxDefinition, values);
            // Same row and level counts as the replacement, so the column chunk metadata stays consistent.
            var rows = new int[rowCount][];
            for (var i = 0; i < rowCount; i++)
                rows[i] = [0];
            rows[0] = new int[1 + levelCount - rowCount];
            if (optional)
            {
                var column = writer.CreateSerializedColumn<int?[]?>(schema.LeafColumns[0]);
                column.Serialize(rows.Select(static row => (int?[]?)row.Select(static v => (int?)v).ToArray()).ToArray());
                Replace(column.Pages, version, page, levelCount, nullCount);
                writer.StartRowGroup().Write(column);
            }
            else
            {
                var column = writer.CreateSerializedColumn<int[]>(schema.LeafColumns[0]);
                column.Serialize(rows);
                Replace(column.Pages, version, page, levelCount, nullCount);
                writer.StartRowGroup().Write(column);
            }
            writer.CloseFile();
        }
        return output.ToArray();
    }

    static (byte[] Content, uint RepetitionLength, uint DefinitionLength) BuildPage(ParquetDataPageVersion version,
        int[] repetition, int[] definition, int maxDefinition, int[] values)
    {
        var repetitionLevels = EncodeLevels(repetition, bitWidth: 1);
        var definitionLevels = EncodeLevels(definition, bitWidth: maxDefinition > 1 ? 2 : 1);
        var content = new List<byte>();
        foreach (var levels in new[] { repetitionLevels, definitionLevels })
        {
            if (version == ParquetDataPageVersion.V1)
            {
                var length = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(length, levels.Length);
                content.AddRange(length);
            }
            content.AddRange(levels);
        }
        foreach (var value in values)
        {
            var bytes = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            content.AddRange(bytes);
        }
        return (content.ToArray(), (uint)repetitionLevels.Length, (uint)definitionLevels.Length);
    }

    // One bit-packed group of up to eight levels.
    static byte[] EncodeLevels(int[] levels, int bitWidth)
    {
        if (levels.Length > 8)
            throw new ArgumentOutOfRangeException(nameof(levels));
        var packed = new byte[1 + bitWidth];
        packed[0] = 0x03;
        for (var i = 0; i < levels.Length; i++)
        {
            var bit = i * bitWidth;
            packed[1 + (bit >> 3)] |= (byte)(levels[i] << (bit & 7));
        }
        return packed;
    }

    static void Replace(PageList pages, ParquetDataPageVersion version,
        (byte[] Content, uint RepetitionLength, uint DefinitionLength) replacement, int levelCount,
        int nullCount)
    {
        var replaced = 0;
        for (var i = 0; i < pages.Count; i++)
        {
            ref var page = ref pages[i];
            if (page.Kind == PageKind.Dictionary)
                continue;
            if (page.ValueCount != levelCount)
                throw new InvalidOperationException($"Unexpected page shape: {page.ValueCount} levels.");
            var content = replacement.Content;
            page.Content.Reset();
            page.Content.Write(content);
            page.UncompressedContentSize = content.Length;
            page.RepetitionLevelsByteLength = replacement.RepetitionLength;
            page.DefinitionLevelsByteLength = replacement.DefinitionLength;
            page.NullCount = (uint)nullCount;
            page.Header.Reset();
            if (version == ParquetDataPageVersion.V1)
                ParquetMetadataThriftWriter.WriteDataPageHeaderV1(ref page.Header, page.ValueCount, page.Encoding,
                    content.Length, content.Length, default, null);
            else
                ParquetMetadataThriftWriter.WriteDataPageHeaderV2(ref page.Header, page.RowCount, page.ValueCount,
                    page.NullCount, page.RepetitionLevelsByteLength, page.DefinitionLevelsByteLength, page.Encoding,
                    content.Length, content.Length, false, default, null);
            replaced++;
        }
        if (replaced != 1)
            throw new InvalidOperationException($"Expected one data page, got {replaced}.");
    }
}

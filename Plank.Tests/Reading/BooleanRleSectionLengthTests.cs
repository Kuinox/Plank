using System.Buffers.Binary;
using System.Collections.Immutable;
using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Schema;
using Plank.Writing;

namespace Plank.Tests.Reading;

// Boolean RLE data starts with a 4-byte length of the RLE section; runs must not read past it, even when the page has
// more bytes after the section.
internal sealed class BooleanRleSectionLengthTests
{
    public static IEnumerable<(ParquetDataPageVersion, bool)> Cases()
    {
        foreach (var version in new[] { ParquetDataPageVersion.V1, ParquetDataPageVersion.V2 })
        foreach (var optional in new[] { false, true })
            yield return (version, optional);
    }

    [Test]
    [MethodDataSource(nameof(Cases))]
    public void SectionLengthIsEnforced(ParquetDataPageVersion version, bool optional)
    {
        var values = new bool[300];
        for (var i = 0; i < values.Length; i++)
            values[i] = i % 3 == 0;

        var valid = Write(version, optional, values, shortenSection: false);
        foreach (var nested in new[] { false, true })
        {
            var read = Read(valid, optional, nested);
            if (!read.SequenceEqual(values))
                throw new InvalidOperationException($"nested={nested}: valid page read back different values.");
        }

        // The declared section ends one byte before the last run's data; that byte is still in the page.
        var shortened = Write(version, optional, values, shortenSection: true);
        foreach (var nested in new[] { false, true })
            Assert.Throws<CorruptParquetException>(() => Read(shortened, optional, nested));
    }

    static byte[] Write(ParquetDataPageVersion version, bool optional, bool[] values, bool shortenSection)
    {
        var options = new ColumnOptions(encodings: ImmutableArray.Create(EncodingKind.Rle));
        var schema = new ParquetSchema([
            optional
                ? ColumnDefinition.OptionalLeaf("value", ParquetPhysicalType.Boolean, options)
                : ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.Boolean, options)
        ]);
        using var output = new MemoryStream();
        using (var writer = schema.CreateWriter(output, new ParquetWriterOptions
            { Compression = CompressionKind.None, DataPageVersion = version }))
        {
            if (optional)
            {
                var column = writer.CreateSerializedColumn<bool?>(schema.LeafColumns[0]);
                column.Serialize(values.Select(static v => (bool?)v).ToArray());
                if (shortenSection)
                    ShortenSection(column.Pages, version, optional);
                writer.StartRowGroup().Write(column);
            }
            else
            {
                var column = writer.CreateSerializedColumn<bool>(schema.LeafColumns[0]);
                column.Serialize(values);
                if (shortenSection)
                    ShortenSection(column.Pages, version, optional);
                writer.StartRowGroup().Write(column);
            }
            writer.CloseFile();
        }
        return output.ToArray();
    }

    // Decrements the RLE section length prefix of the (only) data page; the page itself is unchanged.
    static void ShortenSection(PageList pages, ParquetDataPageVersion version, bool optional)
    {
        var shortened = 0;
        for (var i = 0; i < pages.Count; i++)
        {
            ref var page = ref pages[i];
            if (page.Kind == PageKind.Dictionary)
                continue;
            if (page.Encoding != EncodingKind.Rle)
                throw new InvalidOperationException($"Expected an RLE data page, got {page.Encoding}.");
            var content = new byte[page.Content.WrittenLength];
            page.Content.CopyTo(content);
            var offset = 0;
            if (version == ParquetDataPageVersion.V2)
                offset = checked((int)(page.RepetitionLevelsByteLength + page.DefinitionLevelsByteLength));
            else if (optional)
                offset = sizeof(int) + BinaryPrimitives.ReadInt32LittleEndian(content);
            var length = BinaryPrimitives.ReadInt32LittleEndian(content.AsSpan(offset));
            if (offset + sizeof(int) + length != content.Length)
                throw new InvalidOperationException("Expected the RLE section to end the page.");
            BinaryPrimitives.WriteInt32LittleEndian(content.AsSpan(offset), length - 1);
            page.Content.Reset();
            page.Content.Write(content);
            shortened++;
        }
        if (shortened != 1)
            throw new InvalidOperationException($"Expected one data page, got {shortened}.");
    }

    static bool[] Read(byte[] file, bool optional, bool nested)
    {
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(file, writable: false));
        var group = reader.RowGroups[0];
        var result = new List<bool>();
        if (nested)
            foreach (var buffer in group.NestedColumn<bool>(0))
                result.AddRange(buffer.Values.Values.ToArray());
        else if (optional)
            foreach (var buffer in group.Column<bool?>(0))
                foreach (var value in buffer.Values)
                    result.Add(value!.Value);
        else
            foreach (var buffer in group.Column<bool>(0))
                result.AddRange(buffer.Values.ToArray());
        return result.ToArray();
    }
}

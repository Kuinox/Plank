using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Schema;

namespace Plank.Tests.Reading;

[NotInParallel]
internal sealed class LeafPathSizeTests
{
    // The schema stores a group name once, but every leaf below the group repeats it in its path. Both files are
    // small and need more than 16 MiB of paths, just enough to be refused; larger ones exhausted the memory.
    [Test]
    [Arguments(1, 20_000, 1_000)]
    [Arguments(300, 1, 30_000)]
    public void PathsFarLargerThanTheFooterAreRejected(int groups, int nameLength, int leaves)
    {
        var bytes = CreateFile(groups, nameLength, leaves, rowGroup: false);
        if (bytes.Length > 1 << 20)
            throw new InvalidOperationException($"The file has {bytes.Length} bytes.");
        using var reader = new ParquetReader(new ParquetReaderOptions { Strict = false });
        Assert.Throws<NotSupportedException>(() => reader.Reset(new MemoryReadSource(bytes)));
    }

    // Row groups repeat the path of every column, so a file with rows always has room for its paths in its footer.
    [Test]
    [Arguments(true, 20_000)]
    [Arguments(false, 10_000)]
    public void PathsAreAcceptedWhenTheFooterHoldsThemOrTheyAreSmall(bool rowGroup, int nameLength)
    {
        const int leaves = 1_000;
        using var reader = new ParquetReader(new ParquetReaderOptions { Strict = false });
        reader.Reset(new MemoryReadSource(CreateFile(1, nameLength, leaves, rowGroup)));
        if (reader.Schema.LeafColumns.Length != leaves || reader.RowGroups.Count != (rowGroup ? 1 : 0))
            throw new InvalidOperationException("The file was not read completely.");
    }

    static byte[] CreateFile(int groups, int nameLength, int leaves, bool rowGroup)
    {
        var name = new string('g', nameLength);
        var definition = ColumnDefinition.RequiredGroup(name, Enumerable.Range(0, leaves)
            .Select(i => ColumnDefinition.RequiredLeaf($"c{i}", ParquetPhysicalType.Int32)).ToArray());
        for (var i = 1; i < groups; i++)
            definition = ColumnDefinition.RequiredGroup(name, definition);
        var schema = new ParquetSchema([definition]);
        using var stream = new MemoryStream();
        var writer = schema.CreateWriter(stream);
        if (rowGroup)
        {
            var group = writer.StartRowGroup();
            foreach (var leaf in schema.LeafColumns)
            {
                var column = group.CreateSerializedColumn<int>(leaf);
                column.Serialize([1]);
                group.Write(column);
            }
        }
        writer.CloseFile();
        return stream.ToArray();
    }
}

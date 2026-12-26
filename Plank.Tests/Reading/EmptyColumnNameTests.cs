using System.Text;
using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Reading.Physical;
using Plank.Schema;

namespace Plank.Tests.Reading;

// SchemaElement.name is a required string, but nothing forbids an empty one: Arrow and Polars write such columns.
internal sealed class EmptyColumnNameTests
{
    [Test]
    public void ReadsTopLevelColumnWithEmptyName()
        => AssertReads(new([
            ColumnDefinition.RequiredLeaf("a", ParquetPhysicalType.Int32),
            ColumnDefinition.RequiredLeaf("", ParquetPhysicalType.Int32)
        ]), "a", "");

    [Test]
    public void ReadsStructFieldWithEmptyName()
        => AssertReads(new([
            ColumnDefinition.RequiredGroup("s",
                ColumnDefinition.RequiredLeaf("", ParquetPhysicalType.Int32),
                ColumnDefinition.RequiredLeaf("b", ParquetPhysicalType.Int32))
        ]), "s.", "s.b");

    [Test]
    public void ReadsGroupWithEmptyName()
        => AssertReads(new([
            ColumnDefinition.RequiredGroup("", ColumnDefinition.RequiredLeaf("a", ParquetPhysicalType.Int32))
        ]), ".a");

    static void AssertReads(ParquetSchema schema, params string[] paths)
    {
        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream))
        {
            var rowGroup = writer.StartRowGroup();
            foreach (var leaf in schema.LeafColumns)
            {
                var column = writer.CreateSerializedColumn<int>(leaf);
                column.Serialize([leaf.Ordinal * 10, leaf.Ordinal * 10 + 1]);
                rowGroup.Write(column);
            }
            writer.CloseFile();
        }

        var file = stream.ToArray();
        using (var physical = new ParquetFileReader())
        {
            physical.Reset(new MemoryStream(file, writable: false));
            var names = new List<string>();
            for (var i = 1; i < physical.Metadata.SchemaNodeCount; i++)
                names.Add(Encoding.UTF8.GetString(physical.Metadata.SchemaNodeNameUtf8(i)));
            if (!names.Contains(""))
                throw new InvalidOperationException($"Expected an empty node name, got '{string.Join("', '", names)}'.");
        }

        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(file, writable: false));
        var actualPaths = reader.Schema.LeafColumns.Select(static leaf => leaf.Path);
        if (!actualPaths.SequenceEqual(paths))
            throw new InvalidOperationException($"Unexpected leaf paths '{string.Join("', '", actualPaths)}'.");
        AssertValues(reader, reader.Schema);

        // The caller's own schema has to find the column too.
        using var projected = schema.CreateReader(new MemoryStream(file, writable: false));
        AssertValues(projected, schema);
    }

    static void AssertValues(ParquetReader reader, ParquetSchema schema)
    {
        foreach (var leaf in schema.LeafColumns)
        {
            var values = new List<int>();
            foreach (var buffer in reader.RowGroups[0].Column<int>(leaf))
                values.AddRange(buffer.Values);
            if (!values.SequenceEqual([leaf.Ordinal * 10, leaf.Ordinal * 10 + 1]))
                throw new InvalidOperationException($"Column '{leaf.Path}' read {string.Join(", ", values)}.");
        }
    }
}

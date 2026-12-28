using System.Diagnostics;
using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Schema;

namespace Plank.Tests.Reading;

[NotInParallel]
internal sealed class StrictSchemaBindingTests
{
    // Looking up each column by scanning all the others made this open take more than ten seconds of CPU.
    // It takes milliseconds now, so the limit leaves room for a slow machine.
    [Test]
    public void OpeningManyDeepColumnsDoesNotScanThemForEachColumn()
    {
        const int depth = 90;
        const int leaves = 1000;
        var definition = ColumnDefinition.RequiredGroup("g", Enumerable.Range(0, leaves)
            .Select(i => ColumnDefinition.RequiredLeaf($"c{i}", ParquetPhysicalType.Int32)).ToArray());
        for (var i = 2; i < depth; i++)
            definition = ColumnDefinition.RequiredGroup("g", definition);
        using var stream = new MemoryStream();
        new ParquetSchema([definition]).CreateWriter(stream).CloseFile();

        using var reader = new ParquetReader();
        var start = Stopwatch.GetTimestamp();
        reader.Reset(new MemoryReadSource(stream.ToArray()));
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (reader.Schema.LeafColumns.Length != leaves)
            throw new InvalidOperationException("The schema lost columns.");
        if (elapsed > TimeSpan.FromSeconds(5))
            throw new InvalidOperationException($"Opening {leaves} columns took {elapsed}.");
    }

    [Test]
    public void RequestedColumnsBindToTheirFileColumnsInAnyOrder()
    {
        const int count = 300;
        var fileSchema = new ParquetSchema([
            .. Enumerable.Range(0, count).Select(i => ColumnDefinition.RequiredLeaf($"c{i}", ParquetPhysicalType.Int32))
        ]);
        using var stream = new MemoryStream();
        var writer = fileSchema.CreateWriter(stream);
        var rowGroup = writer.StartRowGroup();
        for (var i = 0; i < count; i++)
        {
            var column = rowGroup.CreateSerializedColumn<int>(fileSchema.LeafColumns[i]);
            column.Serialize([i]);
            rowGroup.Write(column);
        }
        writer.CloseFile();

        var requested = Enumerable.Range(0, count).Where(i => i % 3 != 0).Reverse().ToArray();
        var requestedSchema = new ParquetSchema([
            .. requested.Select(i => ColumnDefinition.RequiredLeaf($"c{i}", ParquetPhysicalType.Int32))
        ]);
        using var reader = requestedSchema.CreateReader(new MemoryStream(stream.ToArray()));
        for (var i = 0; i < requested.Length; i++)
            foreach (var buffer in reader.RowGroups[0].Column<int>(i))
                if (buffer.Count != 1 || buffer.Values[0] != requested[i])
                    throw new InvalidOperationException($"Requested column c{requested[i]} read another column.");

        var missing = new ParquetSchema([ColumnDefinition.RequiredLeaf("c300", ParquetPhysicalType.Int32)]);
        Assert.Throws<InvalidOperationException>(() => missing.CreateReader(new MemoryStream(stream.ToArray())));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void DuplicateColumnPathIsCorrupt(bool requestSchema)
    {
        var schema = new ParquetSchema([
            ColumnDefinition.RequiredLeaf("a", ParquetPhysicalType.Int32),
            ColumnDefinition.RequiredLeaf("b", ParquetPhysicalType.Int32)
        ]);
        using var stream = new MemoryStream();
        schema.CreateWriter(stream).CloseFile();
        var bytes = stream.ToArray();
        // Rename schema element "b": the only one-byte string "b" in a file without row groups.
        var name = bytes.AsSpan().IndexOf(new byte[] { 0x18, 0x01, (byte)'b' });
        if (name < 0)
            throw new InvalidOperationException("Column name not found in the footer.");
        bytes[name + 2] = (byte)'a';

        var requested = new ParquetSchema([ColumnDefinition.RequiredLeaf("a", ParquetPhysicalType.Int32)]);
        Assert.Throws<CorruptParquetException>(() =>
        {
            using var reader = requestSchema ? requested.CreateReader(new MemoryStream(bytes)) : new ParquetReader();
            reader.Reset(new MemoryStream(bytes));
        });
    }
}

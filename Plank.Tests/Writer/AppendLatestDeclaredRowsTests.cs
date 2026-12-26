using Plank.Schema;
using Plank.Writing;

namespace Plank.Tests.Writer;

[NotInParallel]
internal sealed class AppendLatestDeclaredRowsTests
{
    // One REQUIRED column "x" whose only page holds one value, in a row group that declares 50,000,000 rows.
    const string Int32File = "UEFSMRUAFQgVCCwVAhUAFQYVBgAAAQAAABUCGSxIAXIVAgAVAiUAGAF4ABaAwtcvGRwZHCYAHBUCGSUABhkYAXgVABaAwtcvFioWKiYIAAAWyAEWgMLXLwAAQQAAAFBBUjE=";
    const string ByteArrayFile = "UEFSMRUAFQoVCiwVAhUAFQYVBgAAAQAAAGEVAhksSAFyFQIAFQwlABgBeAAWgMLXLxkcGRwmABwVDBklAAYZGAF4FQAWgMLXLxYsFiwmCAAAFsgBFoDC1y8AAEEAAABQQVIx";

    [Test]
    [Arguments(ParquetPhysicalType.Int32)]
    [Arguments(ParquetPhysicalType.ByteArray)]
    public void DeclaredRowCountDoesNotDecideTheAllocation(ParquetPhysicalType type)
    {
        var schema = new ParquetSchema([ColumnDefinition.RequiredLeaf("x", type)]);
        var bytes = Convert.FromBase64String(type == ParquetPhysicalType.Int32 ? Int32File : ByteArrayFile);
        var options = new ParquetAppendOptions { AppendToLatestRowGroup = true };
        using var stream = new MemoryStream();
        stream.Write(bytes);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<CorruptParquetException>(() => schema.CreateAppender(stream, options));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (allocated > 32 << 20)
            throw new InvalidOperationException($"Rejecting a file of {bytes.Length} bytes allocated {allocated} bytes.");
    }

    // More rows than the first arrays hold.
    [Test]
    public void LargeRowGroupKeepsItsValues()
    {
        const int rows = 2_500_001;
        var schema = new ParquetSchema([
            ColumnDefinition.RequiredLeaf("i", ParquetPhysicalType.Int32),
            ColumnDefinition.OptionalLeaf("b", ParquetPhysicalType.ByteArray)
        ]);
        byte[][] names = [null!, [1], [2, 2]];
        using var original = new MemoryStream();
        using (var writer = schema.CreateWriter(original))
        {
            Write(writer, Enumerable.Range(0, rows).ToArray());
            writer.CloseFile();
        }
        using var stream = new MemoryStream();
        stream.Write(original.ToArray());
        using (var writer = schema.CreateAppender(stream, new ParquetAppendOptions { AppendToLatestRowGroup = true }))
        {
            Write(writer, [rows, rows + 1]);
            writer.CloseFile();
        }

        using var reader = schema.CreateReader(new MemoryStream(stream.ToArray()));
        if (reader.RowGroups.Count != 1 || reader.RowGroups[0].RowCount != rows + 2)
            throw new InvalidOperationException("The rows were not appended to the latest row group.");
        var row = 0;
        foreach (var buffer in reader.RowGroups[0].Column<int>(0))
            foreach (var value in buffer.Values)
                if (value != row++)
                    throw new InvalidOperationException($"Row {row - 1} holds {value}.");
        row = 0;
        foreach (var buffer in reader.RowGroups[0].Column<byte>(1))
            for (var i = 0; i < buffer.Count; i++)
            {
                var expected = names[row++ % 3];
                if (expected is null ? !buffer.IsNull(i) : buffer.IsNull(i) || !buffer.GetValue(i).SequenceEqual(expected))
                    throw new InvalidOperationException($"Row {row - 1} holds another binary value.");
            }
        if (row != rows + 2)
            throw new InvalidOperationException($"Read {row} binary values.");

        void Write(ParquetWriter writer, int[] values)
        {
            var integers = writer.CreateSerializedColumn<int>(schema.LeafColumns[0]);
            integers.Serialize(values);
            var binaries = writer.CreateSerializedColumn<byte[]>(schema.LeafColumns[1]);
            binaries.Serialize(values.Select(value => names[value % 3]).ToArray());
            var group = writer.StartRowGroup();
            group.Write(integers);
            group.Write(binaries);
        }
    }
}

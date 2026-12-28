using System.Buffers.Binary;
using System.Diagnostics;
using Plank.Reading;
using Plank.Reading.Physical;
using Plank.Schema;

namespace Plank.Tests.Reading;

[NotInParallel]
internal sealed class SchemaParseCostTests
{
    // Climbing from every leaf to the root, or from the leaf for every path segment, took many seconds here.
    // Parsing takes milliseconds now, so the limit leaves room for a slow machine.
    static readonly TimeSpan _limit = TimeSpan.FromSeconds(5);

    [Test]
    public void ManyDeepLeavesAreReadInOnePass()
    {
        const int depth = 40_000;
        const int leaves = 40_000;
        List<byte> bytes = [.. "PAR1"u8];
        AddSchema(bytes, depth, leaves);
        bytes.AddRange([0x19, 0x0c, 0x00]);

        using var reader = new ParquetFileReader();
        Reset(reader, Finish(bytes));
        if (reader.Metadata.ColumnCount != leaves ||
            reader.Metadata.ColumnSchema(leaves - 1).PathSegmentCount != depth ||
            reader.Metadata.ColumnSchema(leaves - 1).MaxDefinitionLevel != depth - 1)
            throw new InvalidOperationException("Unexpected column metadata.");
    }

    [Test]
    [Arguments(64, true)]
    [Arguments(65, true)]
    [Arguments(65, false)]
    [Arguments(50_000, true)]
    public void ColumnPathIsReadInOnePass(int depth, bool valid)
    {
        List<byte> bytes = [.. "PAR1"u8];
        AddSchema(bytes, depth, leaves: 1);
        // One row group without rows whose column chunk repeats the path.
        bytes.AddRange([0x19, 0x1c, 0x19, 0x1c, 0x26, 0x00, 0x1c, 0x15, 0x02, 0x19, 0x15, 0x00, 0x19, 0xf8]);
        AddVarint(bytes, depth);
        for (var i = 1; i < depth; i++)
            bytes.AddRange([0x01, (byte)(valid || i != depth / 2 ? 'g' : 'h')]);
        bytes.AddRange([0x01, (byte)'x']);
        bytes.AddRange([0x15, 0x00, 0x16, 0x00, 0x16, 0x00, 0x16, 0x00, 0x26, 0x08, 0x00, 0x00]);
        bytes.AddRange([0x16, 0x00, 0x16, 0x00, 0x00, 0x00]);

        using var reader = new ParquetFileReader();
        var file = Finish(bytes);
        if (!valid)
        {
            var error = Assert.Throws<CorruptParquetException>(() => reader.Reset(new MemoryReadSource(file)));
            if (!error.Message.Contains("does not match schema column", StringComparison.Ordinal))
                throw new InvalidOperationException($"Rejected for another reason: {error.Message}");
            return;
        }
        Reset(reader, file);
        if (reader.Metadata.RowGroupCount != 1 || reader.Metadata.RowGroup(0).ColumnCount != 1)
            throw new InvalidOperationException("Unexpected row group metadata.");
    }

    [Test]
    public void LevelsCountRepeatedAndOptionalAncestors()
    {
        var schema = new ParquetSchema([
            ColumnDefinition.RequiredLeaf("a", ParquetPhysicalType.Int32),
            ColumnDefinition.OptionalGroup("b",
                ColumnDefinition.RequiredGroup("c",
                    ColumnDefinition.Leaf("d", ParquetPhysicalType.Int32, new ColumnOptions(ParquetRepetition.Optional)),
                    ColumnDefinition.RequiredLeaf("e", ParquetPhysicalType.Int32)),
                ColumnDefinition.Leaf("f", ParquetPhysicalType.Int32, new ColumnOptions(ParquetRepetition.Repeated))),
            ColumnDefinition.Leaf("g", ParquetPhysicalType.Int32, new ColumnOptions(ParquetRepetition.Optional))
        ]);
        using var stream = new MemoryStream();
        schema.CreateWriter(stream).CloseFile();
        using var reader = new ParquetFileReader();
        reader.Reset(new MemoryReadSource(stream.ToArray()));
        var levels = new List<(int, int)>();
        foreach (var column in reader.Metadata.Columns)
            levels.Add((column.MaxRepetitionLevel, column.MaxDefinitionLevel));
        if (!levels.SequenceEqual([(0, 0), (0, 2), (0, 1), (1, 2), (0, 1)]))
            throw new InvalidOperationException($"Unexpected levels: {string.Join(", ", levels)}");
    }

    static void Reset(ParquetFileReader reader, byte[] file)
    {
        var start = Stopwatch.GetTimestamp();
        reader.Reset(new MemoryReadSource(file));
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (elapsed > _limit)
            throw new InvalidOperationException($"Reading a footer of {file.Length} bytes took {elapsed}.");
    }

    // File version, schema and row count: optional groups "g" inside each other, the innermost holding INT32 leaves "x".
    static void AddSchema(List<byte> bytes, int depth, int leaves)
    {
        bytes.AddRange([0x15, 0x02, 0x19, 0xfc]);
        AddVarint(bytes, depth + leaves);
        bytes.AddRange([0x48, 0x01, (byte)'r', 0x15, 0x02, 0x00]);
        for (var level = 1; level < depth; level++)
        {
            bytes.AddRange([0x35, 0x02, 0x18, 0x01, (byte)'g', 0x15]);
            AddVarint(bytes, level == depth - 1 ? leaves * 2 : 2);
            bytes.Add(0x00);
        }
        for (var leaf = 0; leaf < leaves; leaf++)
            bytes.AddRange([0x15, 0x02, 0x25, 0x00, 0x18, 0x01, (byte)'x', 0x00]);
        bytes.AddRange([0x16, 0x00]);
    }

    static void AddVarint(List<byte> bytes, int value)
    {
        for (; value >= 0x80; value >>= 7)
            bytes.Add((byte)(value & 0x7f | 0x80));
        bytes.Add((byte)value);
    }

    static byte[] Finish(List<byte> bytes)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Count - 4);
        bytes.AddRange(length);
        bytes.AddRange("PAR1"u8);
        return bytes.ToArray();
    }
}

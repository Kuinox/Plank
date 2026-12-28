using System.Buffers.Binary;
using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Reading.Physical;

namespace Plank.Tests.Reading;

internal sealed class SchemaDepthTests
{
    // Building the logical schema recurses once per level, and a stack overflow ends the process.
    [Test]
    [Arguments(500, true, true)]
    [Arguments(501, true, false)]
    [Arguments(501, false, false)]
    public void LogicalReaderLimitsSchemaDepth(int depth, bool endsInLeaf, bool accepted)
    {
        var bytes = CreateNestedGroups(depth, endsInLeaf);
        using var physical = new ParquetFileReader();
        physical.Reset(new MemoryReadSource(bytes));
        if (physical.Metadata.SchemaNodeCount != depth + 1)
            throw new InvalidOperationException("The physical reader did not read every schema node.");

        // Small enough to show that the limit leaves room on secondary threads, which often get 1 MB or less.
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var reader = new ParquetReader();
                reader.Reset(new MemoryReadSource(bytes));
                if (reader.Schema.LeafPaths[0].Length != depth)
                    throw new InvalidOperationException("The leaf path lost a level.");
            }
            catch (Exception ex)
            {
                error = ex;
            }
        }, maxStackSize: 768 * 1024);
        thread.Start();
        thread.Join();

        if (accepted ? error is not null : error is not NotSupportedException)
            throw new InvalidOperationException($"Unexpected result for {depth} levels: {error?.ToString() ?? "opened"}");
    }

    [Test]
    public void ResetAfterTooDeepSchemaReadsNextFile()
    {
        using var reader = new ParquetReader();
        Assert.Throws<NotSupportedException>(() => reader.Reset(new MemoryReadSource(CreateNestedGroups(501, true))));
        reader.Reset(new MemoryReadSource(CreateNestedGroups(3, true)));
        if (reader.Schema.LeafPaths[0].Length != 3)
            throw new InvalidOperationException("The reader did not recover from the rejected schema.");
    }

    // A file without rows: required groups named "g" inside each other, ending in an INT32 leaf or a childless group.
    static byte[] CreateNestedGroups(int depth, bool endsInLeaf)
    {
        List<byte> bytes = [.. "PAR1"u8, 0x15, 0x02, 0x19, 0xfc];
        for (var count = depth + 1; ; count >>= 7)
        {
            bytes.Add((byte)(count >= 0x80 ? count & 0x7f | 0x80 : count));
            if (count < 0x80)
                break;
        }
        bytes.AddRange([0x48, 0x01, (byte)'r', 0x15, 0x02, 0x00]);
        for (var level = 1; level < depth; level++)
            bytes.AddRange([0x35, 0x00, 0x18, 0x01, (byte)'g', 0x15, 0x02, 0x00]);
        bytes.AddRange(endsInLeaf
            ? [0x15, 0x02, 0x25, 0x00, 0x18, 0x01, (byte)'x', 0x00]
            : [0x35, 0x00, 0x18, 0x01, (byte)'x', 0x00]);
        bytes.AddRange([0x16, 0x00, 0x19, 0x0c, 0x00]);
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Count - 4);
        bytes.AddRange(length);
        bytes.AddRange("PAR1"u8);
        return bytes.ToArray();
    }
}

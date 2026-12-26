using System.Buffers.Binary;
using Plank.Reading;
using Plank.Reading.Physical;

namespace Plank.Tests.Reading;

[NotInParallel]
internal sealed class RowGroupCapacityTests
{
    // A column and a row group take a few bytes each here, but the reader reserves an entry for every pair of them.
    [Test]
    [Arguments(5_000, 60_000)] // the entries need more than Int32.MaxValue bytes
    [Arguments(50_000, 50_000)] // so many pairs that their number exceeds Int32.MaxValue
    public void DeclaredRowGroupsDoNotOverflowTheColumnChunkCapacity(int columns, int rowGroups)
    {
        List<byte> bytes = [.. "PAR1"u8, 0x15, 0x02, 0x19, 0xfc];
        AddVarint(bytes, columns + 1);
        bytes.AddRange([0x48, 0x01, (byte)'r', 0x15]);
        AddVarint(bytes, columns * 2);
        bytes.Add(0x00);
        for (var i = 0; i < columns; i++)
            bytes.AddRange([0x15, 0x02, 0x25, 0x00, 0x18, 0x01, (byte)'x', 0x00]);
        bytes.AddRange([0x16, 0x00, 0x19, 0xfc]);
        AddVarint(bytes, rowGroups);
        // Row groups without any field: the first one is already invalid.
        bytes.AddRange(new byte[rowGroups]);
        using var reader = new ParquetFileReader();
        Assert.Throws<CorruptParquetException>(() => reader.Reset(new MemoryReadSource(Finish(bytes))));
    }

    [Test]
    public void SchemaTooLargeForOneBufferIsNotSupported()
    {
        const int nodes = 60_000_000;
        List<byte> header = [.. "PAR1"u8, 0x15, 0x02, 0x19, 0xfc];
        AddVarint(header, nodes);
        var file = new byte[header.Count + nodes + 8];
        header.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(file.Length - 8), file.Length - 12);
        "PAR1"u8.CopyTo(file.AsSpan(file.Length - 4));
        using var reader = new ParquetFileReader();
        Assert.Throws<NotSupportedException>(() => reader.Reset(new MemoryReadSource(file)));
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

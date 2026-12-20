using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Reading.Logical.Internal;

namespace Plank.Tests.Reading;

internal sealed class DeltaTruncatedBlockHeaderTests
{
    const string Fixture = "UEFSMRUGFfYBFfYBXBUKFQAVChUKFQQVABIcGAT/WyYFGAQAAAAAFgAoBP9bJgUYBAAAAAAREQAAAAoBgAEEBQCt//////////8AAAAAAAAAAAAA/////////////+CyUhscAAEbHAAAAIE8CP///wAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABkRAhkYBAAAAAAZGAT/WyYFFQAZFgAAGRwWCBXiAhYAAAAVAhksSAZzY2hlbWEVAgAVAiUCGAFjJQ5MfBIcHAAAAAAAFgoZHBkcJgAcFQIZJQoGGRgBYxUAFgoW4gIW4gImCDwYBP9bJgUYBAAAAAAWACgE/1smBRgEAAAAABERAAAWmAMVFhbqAhUuABbiAhYKJggW4gIAORwcAAAAfAAAAFBBUjE=";

    [Test]
    public void Int32MinimumDeltaVarintWraps64BitZigZagAndChecksTruncation()
    {
        foreach (var (encoded, expected) in new (byte[], ulong)[]
        {
            ([0], 0UL),
            ([0x80, 1], 128UL),
            ([0xff, 0xff, 0xff, 0xff, 0x0f], uint.MaxValue),
            ([0x80, 0x80, 0x80, 0x80, 0], 0UL),
            ([0xea, 0xff, 0xff, 0xff, 0x1f], 8_589_934_570UL),
            ([0xfe, 0xff, 0xff, 0xff, 0x1f], 8_589_934_590UL),
            ([0x80, 0x80, 0x80, 0x80, 0x10], 1UL << 32),
            ([0x80, 0x80, 0x80, 0x80, 0x80, 0], 0UL),
            ([0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x01], ulong.MaxValue)
        })
        {
            byte[] payload = [0x80, 1, 4, 2, 0, .. encoded, 0, 0, 0, 0];
            var values = new int[2];
            DeltaBinaryPackedDecoder.ReadInt32(payload, values);
            var delta = unchecked((int)((long)(expected >> 1) ^ -((long)expected & 1L)));
            if (values[0] != 0 || values[1] != delta ||
                DeltaBinaryPackedDecoder.GetEncodedLength(payload, 2) != payload.Length)
                throw new InvalidOperationException("Incorrect INT32 varint decoding.");
        }

        foreach (var encoded in new byte[][]
        {
            [],
            [0x80],
            [0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80],
            [0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x02, 0, 0, 0, 0],
            [0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 0, 0, 0, 0]
        })
        {
            byte[] payload = [0x80, 1, 4, 2, 0, .. encoded];
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt32(payload, new int[2]));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.GetEncodedLength(payload, 2));
        }
    }

    [Test]
    public async Task Int32MinimumDeltaWraps64BitZigZagAndRejectsOver64Bits()
    {
        int[] expected = [0, 41, 82, 123, 164];

        using var stream = new MemoryStream(Convert.FromBase64String(Fixture));
        using var reader = new ParquetReader();
        reader.Reset(stream);
        var read = new List<int?>();
        foreach (var buffer in reader.RowGroups[0].Column<int?>(0))
            read.AddRange(buffer.Values.ToArray());
        await Assert.That(read).IsEquivalentTo(expected.Select(static value => (int?)value));

        byte[] encoded = [0x80, 1, 4, 5, 0, 0xad, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0, 0, 0, 0, 0];
        var values = new int[5];
        DeltaBinaryPackedDecoder.ReadInt32(encoded, values);
        await Assert.That(values).IsEquivalentTo(expected);

        var nullableValues = new int?[5];
        DeltaBinaryPackedDecoderTests.ReadNullableInt32Batched(encoded, nullableValues, true);
        await Assert.That(nullableValues).IsEquivalentTo(expected.Select(static value => (int?)value));

        var narrowValues = new byte[5];
        DeltaBinaryPackedDecoder.ReadNarrowInt32(encoded, narrowValues);
        await Assert.That(narrowValues).IsEquivalentTo(expected.Select(static value => (byte)value));

        byte[] over64Bits = [0x80, 1, 4, 5, 0, 0xad, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x02, 0, 0, 0, 0];
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt32(over64Bits, new int[5]));
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoderTests.ReadNullableInt32Batched(over64Bits, new int?[5], true));
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadNarrowInt32<byte>(over64Bits, new byte[5]));
    }
}

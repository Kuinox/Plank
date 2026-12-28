using Plank.Reading;
using Plank.Schema;

namespace Plank.Tests.Reading;

// Snappier before 1.3.2 decoded these corrupt blocks into plausible-looking data
// instead of rejecting them, so Plank accepted pages that Arrow and Google's snappy
// reject. Found by the Plank-Lab reader differential fuzzer; fixed upstream in
// https://github.com/brantburnett/Snappier/pull/156 (issue #152).
internal sealed class SnappyCorruptionTests
{
    public static IEnumerable<Func<byte[]>> LiteralOverrunBlocks()
    {
        // Declared length 10, literal tag 0x44 declares 18 bytes, only 10 follow.
        yield return () => [0x0a, 0x44, 0x01, 0x00, 0x00, 0x00, 0x01, 0x01, 0x00, 0x00, 0x00, 0x02];
        // Declared length 10, literal tag 0x34 declares 14 bytes, all present.
        yield return () => [0x0a, 0x34, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e];
        // Declared length 1, long literal with 4-byte length 0xFFFFFFFF, then a valid 1-byte literal.
        yield return () => [0x01, 0xFC, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x42];
    }

    [Test]
    [MethodDataSource(nameof(LiteralOverrunBlocks))]
    public void LiteralOverrunIsCorrupt(byte[] payload)
    {
        var destination = new byte[payload[0]];
        Assert.Throws<CorruptParquetException>(() =>
            ParquetDecompressor.DecompressInto(payload, CompressionKind.Snappy, destination));
    }

    public static IEnumerable<Func<byte[]>> TruncatedTrailingElementBlocks()
    {
        // The literal lost a byte to an insertion, which leaves its last byte (0x05) as a copy tag without an offset.
        yield return () => [0x04, 0x0c, 0x00, 0x01, 0x02, 0x03, 0x05];
        // Complete blocks followed by the start of each kind of copy.
        yield return () => [0x01, 0x00, 0x42, 0x01];
        yield return () => [0x01, 0x00, 0x42, 0x02, 0x01];
        yield return () => [0x01, 0x00, 0x42, 0x03, 0x01, 0x00, 0x00];
        // Complete blocks followed by a long literal tag whose length is cut short.
        yield return () => [0x01, 0x00, 0x42, 0xf0];
        yield return () => [0x01, 0x00, 0x42, 0xfc, 0xff, 0xff, 0xff];
        // The same after a copy, and after a literal with an explicit length byte.
        yield return () => [0x08, 0x00, 0x42, 0x0d, 0x01, 0x02];
        yield return () => [0x3d, 0xf0, 0x3c, .. new byte[61], 0x02, 0x01];
    }

    // Snappier stops once the output is full and says nothing about a last tag it could not finish reading.
    [Test]
    [MethodDataSource(nameof(TruncatedTrailingElementBlocks))]
    public void TruncatedTrailingElementIsCorrupt(byte[] payload)
    {
        var destination = new byte[payload[0]];
        Assert.Throws<CorruptParquetException>(() =>
            ParquetDecompressor.DecompressInto(payload, CompressionKind.Snappy, destination));
    }

    // Literal data may look like an unfinished tag, so the last bytes alone do not decide.
    [Test]
    public void LiteralsEndingLikeTruncatedTagsStillDecode()
    {
        foreach (var length in new[] { 1, 4, 60, 61, 256, 257, 65536, 65537 })
            foreach (var tag in new byte[] { 0x00, 0x01, 0x02, 0x03, 0xf0, 0xf4, 0xf8, 0xfc })
            {
                // Random data, so that Snappier stores it as literals and the block ends with the tail set here.
                var expected = new byte[length];
                new Random(length).NextBytes(expected);
                expected.AsSpan(Math.Max(0, length - 4)).Fill(tag);
                var destination = new byte[length];
                ParquetDecompressor.DecompressInto(Snappier.Snappy.CompressToArray(expected), CompressionKind.Snappy,
                    destination);
                if (!destination.AsSpan().SequenceEqual(expected))
                    throw new InvalidOperationException($"Snappy block of {length} bytes did not round-trip.");
            }
    }

    [Test]
    public void CompleteLiteralStillDecodes()
    {
        byte[] payload = [0x05, 0x10, 1, 2, 3, 4, 5];
        var destination = new byte[5];
        ParquetDecompressor.DecompressInto(payload, CompressionKind.Snappy, destination);
        if (!destination.AsSpan().SequenceEqual(new byte[] { 1, 2, 3, 4, 5 }))
            throw new InvalidOperationException("Snappy literal did not round-trip.");
    }
}

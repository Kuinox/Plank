using System.IO.Compression;
using Plank.K4os.LZ4;
using Plank.Schema;
using ZstdSharp.Unsafe;

namespace Plank.Reading;

static class ParquetDecompressor
{
    internal static byte[] Decompress(ReadOnlySpan<byte> payload, uint expectedLength, CompressionKind compression)
    {
        var buffer = new byte[(int)expectedLength];
        DecompressInto(payload, compression, buffer);
        return buffer;
    }

    internal static void DecompressInto(ReadOnlySpan<byte> payload, CompressionKind compression,
        Span<byte> destination)
    {
        // A page that declares no uncompressed bytes has nothing to produce, and
        // it is a shape mainstream writers emit: Arrow writes an empty dictionary
        // page for an all-null column, with a non-empty compressed payload — the
        // codec's own framing — wrapping zero bytes of content.
        //
        // Snappy, Gzip, Zstd and Brotli decode that payload back to zero bytes
        // and read those files today. Both LZ4 decoders return -1 for a
        // zero-length destination whatever the payload holds, which the length
        // check below reported as "produced -1 bytes but 0 were expected". There
        // is nothing to recover either way, so the six agree here rather than two
        // of them learning the same special case.
        if (destination.IsEmpty)
            return;

        try
        {
            var written = compression switch
            {
                CompressionKind.Gzip => GzipInflater.Decompress(payload, destination),
                CompressionKind.Brotli => DecompressBrotliInto(payload, destination),
                CompressionKind.Lz4 => DecompressLz4Into(payload, destination),
                CompressionKind.Lz4Legacy => Lz4LegacyDecompressor.Decompress(payload, destination),
                CompressionKind.Zstd => DecompressZstdInto(payload, destination),
                CompressionKind.Snappy => DecompressSnappyInto(payload, destination),
                _ => throw new NotSupportedException($"Compression '{compression}' is not supported.")
            };

            if (written != destination.Length)
                throw new CorruptParquetException(
                    $"{compression} decompression produced {written} bytes but {destination.Length} were expected.");
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or EndOfStreamException)
        {
            throw new CorruptParquetException($"{compression} decompression failed due to invalid compressed data.", ex);
        }
    }

    static int DecompressSnappyInto(ReadOnlySpan<byte> payload, Span<byte> destination)
    {
        try
        {
            // Snappier rents its internal buffer from the block's length preamble
            // before checking the destination. Validate it against the page size first.
            if (Snappier.Snappy.GetUncompressedLength(payload) != destination.Length)
                throw new CorruptParquetException("Snappy block length does not match the expected uncompressed size.");
            var written = Snappier.Snappy.Decompress(payload, destination);
            // Snappier does not report a last tag that the payload cuts short, which is what a byte inserted into a
            // literal leaves behind. Only the last few bytes can hold one, so most payloads need no further look.
            if (MayEndInsideSnappyTag(payload) && !EndsOnSnappyElement(payload))
                throw new CorruptParquetException("Snappy block ends with an incomplete element.");
            return written;
        }
        catch (InvalidOperationException ex)
        {
            throw new CorruptParquetException("Snappy decompression failed due to invalid compressed data.", ex);
        }
    }

    // Bytes a Snappy tag occupies with its literal length or copy offset, without literal data.
    static int SnappyTagLength(byte tag)
        => (tag & 3) switch
        {
            0 => tag < 60 << 2 ? 1 : (tag >> 2) - 58,
            1 => 2,
            2 => 3,
            _ => 5
        };

    static bool MayEndInsideSnappyTag(ReadOnlySpan<byte> payload)
    {
        for (var tail = 1; tail <= 4 && tail <= payload.Length; tail++)
            if (SnappyTagLength(payload[^tail]) > tail)
                return true;
        return false;
    }

    // Total size of a Snappy element by its tag; zero for literals that store their length in the following bytes.
    static readonly byte[] SnappyElementLengths = CreateSnappyElementLengths();

    static byte[] CreateSnappyElementLengths()
    {
        var lengths = new byte[256];
        for (var tag = 0; tag < lengths.Length; tag++)
            if ((tag & 3) != 0)
                lengths[tag] = (byte)SnappyTagLength((byte)tag);
            else if (tag < 60 << 2)
                lengths[tag] = (byte)((tag >> 2) + 2);
        return lengths;
    }

    // Steps over the tags of a block that decompressed successfully: its complete elements are known to be valid.
    static bool EndsOnSnappyElement(ReadOnlySpan<byte> payload)
    {
        var elementLengths = SnappyElementLengths;
        var offset = 0L;
        while (payload[(int)offset++] >= 0x80)
        {
        }

        while (offset < payload.Length)
        {
            var tag = payload[(int)offset];
            var length = (long)elementLengths[tag];
            if (length == 0)
            {
                var tagLength = SnappyTagLength(tag);
                if (tagLength > payload.Length - offset)
                    return false;
                var literalLength = 1L;
                for (var i = 1; i < tagLength; i++)
                    literalLength += (long)payload[(int)offset + i] << (8 * (i - 1));
                length = tagLength + literalLength;
            }
            offset += length;
        }
        return offset == payload.Length;
    }

    static int DecompressLz4Into(ReadOnlySpan<byte> payload, Span<byte> destination) =>
        LZ4Codec.Decode(payload, destination);

    static int DecompressBrotliInto(ReadOnlySpan<byte> payload, Span<byte> destination)
    {
        try
        {
            if (!BrotliDecoder.TryDecompress(payload, destination, out var written))
                throw new CorruptParquetException("Brotli decompression failed due to invalid compressed data.");
            return written;
        }
        catch (InvalidOperationException ex)
        {
            throw new CorruptParquetException("Brotli decompression failed due to invalid compressed data.", ex);
        }
    }

    static unsafe int DecompressZstdInto(ReadOnlySpan<byte> payload, Span<byte> destination)
    {
        fixed (byte* source = payload)
        fixed (byte* output = destination)
        {
            var written = Methods.ZSTD_decompress(output, (nuint)destination.Length, source, (nuint)payload.Length);
            if (Methods.ZSTD_isError(written))
                throw new CorruptParquetException($"Zstd decompression failed with code {written}.");
            return checked((int)written);
        }
    }
}

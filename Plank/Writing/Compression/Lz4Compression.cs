using Plank.K4os.LZ4;

namespace Plank.Writing.Compression;

static class Lz4Compression
{
    internal static void Compress(int compressionLevel, CompressionContext context, ref BufferWriter source,
        ref BufferWriter destination)
    {
        var sourceSpan = context.GetContiguousSourceSpan(ref source);
        if (sourceSpan.IsEmpty)
        {
            // LZ4Codec.Encode returns 0 for no input. The LZ4 block format of an empty input is a single
            // zero token (no literals, no match), which is what other LZ4 encoders emit.
            destination.GetSpan(1)[0] = 0;
            destination.Advance(1);
            return;
        }

        var maxLength = LZ4Codec.MaximumOutputSize(sourceSpan.Length);
        var destinationSpan = destination.GetSpan(maxLength);
        var written = LZ4Codec.Encode(sourceSpan, destinationSpan, (LZ4Level)compressionLevel);
        if (written <= 0)
            throw new InvalidOperationException("LZ4 compression failed.");
        destination.Advance(written);
    }
}

using System.Buffers;
using System.IO.Compression;

namespace Plank.Writing.Compression;

static class BrotliCompression
{
    internal static void Compress(int compressionLevel, CompressionContext context, ref BufferWriter source,
        ref BufferWriter destination)
    {
        if (!source.TryGetSingleWrittenSpan(out var sourceSpan))
        {
            using var encoder = new BrotliEncoder(compressionLevel, window: 22);
            var index = 0;
            var remaining = source.WrittenLength;
            while (source.TryReadSegment(ref index, out var block))
            {
                remaining -= block.Length;
                while (true)
                {
                    var status = encoder.Compress(block, destination.GetSpan(), out var consumed, out var produced,
                        isFinalBlock: remaining == 0);
                    destination.Advance(produced);
                    block = block[consumed..];
                    if (status == OperationStatus.Done && block.IsEmpty)
                        break;
                    if (status != OperationStatus.DestinationTooSmall || (consumed == 0 && produced == 0))
                        throw new InvalidOperationException($"Brotli compression failed: {status}.");
                }
            }
            return;
        }
        var maxLength = BrotliEncoder.GetMaxCompressedLength(sourceSpan.Length);
        var destinationSpan = destination.GetSpan(maxLength);
        if (!BrotliEncoder.TryCompress(sourceSpan, destinationSpan, out var written, compressionLevel, window: 22))
            throw new InvalidOperationException("Brotli compression failed.");
        destination.Advance(written);
    }
}

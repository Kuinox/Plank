using Plank.Schema;

namespace Plank.Writing.Compression;

static class Compression
{
    internal static void Compress(CompressionKind compression, int compressionLevel, CompressionContext context,
        ref BufferWriter source, ref BufferWriter destination)
    {
        destination.Reset();
        switch (compression)
        {
            case CompressionKind.None:
            {
                destination.CopyFrom(ref source);
                return;
            }
            case CompressionKind.Snappy:
                SnappyCompression.Compress(context, ref source, ref destination);
                return;
            case CompressionKind.Gzip:
                GzipCompression.Compress(compressionLevel, context, ref source, ref destination);
                return;
            case CompressionKind.Zstd:
                ZstdCompression.Compress(compressionLevel, context, ref source, ref destination);
                return;
            case CompressionKind.Lz4:
                Lz4Compression.Compress(compressionLevel, context, ref source, ref destination);
                return;
            case CompressionKind.Brotli:
                BrotliCompression.Compress(compressionLevel, context, ref source, ref destination);
                return;
            default:
                throw new NotSupportedException($"Compression '{compression}' is not supported.");
        }
    }
}

using Plank.Schema;
using Plank.Writing;
using Plank.Writing.Compression;

namespace Plank.Tests.Writer;

internal sealed class EmptyCompressionTests
{
    [Test]
    [Arguments(CompressionKind.None)]
    [Arguments(CompressionKind.Snappy)]
    [Arguments(CompressionKind.Gzip)]
    [Arguments(CompressionKind.Zstd)]
    [Arguments(CompressionKind.Lz4)]
    [Arguments(CompressionKind.Brotli)]
    public void EmptyBufferCompressesToAStreamThatDecodesToNothing(CompressionKind codec)
    {
        var factory = new BufferWriterFactory(DefaultParquetBufferPool.Shared, 4096, 4096, 4096, 4096);
        var context = new CompressionContext(factory);
        var source = factory.CreatePageBufferWriter();
        var destination = factory.CreatePageBufferWriter();
        try
        {
            Compression.Compress(codec, codec is CompressionKind.Gzip or CompressionKind.Zstd ? 1 : 0, context,
                ref source, ref destination);

            destination.TryGetSingleWrittenSpan(out var compressed);
            if (codec == CompressionKind.Lz4 && !compressed.SequenceEqual(new byte[] { 0 }))
                throw new InvalidOperationException(
                    $"Expected the single zero token, got {Convert.ToHexString(compressed)}.");
            var decoded = Plank.Reading.ParquetDecompressor.Decompress(compressed, 0, codec);
            if (decoded.Length != 0)
                throw new InvalidOperationException($"{codec} decoded {decoded.Length} bytes from an empty buffer.");
        }
        finally
        {
            source.Dispose();
            destination.Dispose();
            context.Dispose();
        }
    }
}

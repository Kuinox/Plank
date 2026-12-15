using Plank.Internal.Compression;

namespace Plank.Writing.Compression;

unsafe static class GzipDeflater
{
    internal static void Compress(int compressionLevel, in BufferWriter source, Span<byte> outputBuffer,
        ref BufferWriter destination)
    {
        Span<byte> streamState = stackalloc byte[ZlibNative.StreamStateSize];
        streamState.Clear();
        fixed (byte* stream = streamState)
        fixed (byte* output = outputBuffer)
        {
            var version = ZlibNative.GetVersion();
            var initCode = ZlibNative.DeflateInit2(stream, compressionLevel, ZlibNative.CompressionMethodDeflate,
                ZlibNative.WindowBitsGzip, ZlibNative.MemoryLevelDefault, ZlibNative.CompressionStrategyDefault,
                (byte*)version, ZlibNative.StreamStateSize);
            if (initCode != ZlibNative.ResultOk)
                throw new InvalidOperationException($"zlib deflateInit2_ failed with code {initCode}.");

            try
            {
                // Keep one zlib stream across all segments; only the last gets Z_FINISH.
                var index = 0;
                var remaining = source.WrittenLength;
                while (source.TryReadSegment(ref index, out var block))
                {
                    remaining -= block.Length;
                    fixed (byte* start = block)
                        DeflateInput(stream, start, block.Length, output, outputBuffer.Length, remaining == 0,
                            ref destination);
                }
                if (source.WrittenLength == 0)
                    DeflateInput(stream, null, 0, output, outputBuffer.Length, true, ref destination);
            }
            finally
            {
                ZlibNative.DeflateEnd(stream);
            }
        }
    }

    static void DeflateInput(void* stream, byte* input, int inputLength, byte* output, int outputLength,
        bool finish, ref BufferWriter destination)
    {
        ZlibNative.SetInput(stream, input, inputLength);

        while (true)
        {
            ZlibNative.SetOutput(stream, output, outputLength);

            var resultCode = ZlibNative.Deflate(stream, finish ? ZlibNative.FlushFinish : 0);
            var written = outputLength - checked((int)ZlibNative.GetAvailableOutput(stream));
            if (written > 0)
                destination.Write(new ReadOnlySpan<byte>(output, written));

            if (resultCode == ZlibNative.ResultStreamEnd)
                return;
            if (resultCode != ZlibNative.ResultOk)
                throw new InvalidOperationException($"zlib deflate failed with code {resultCode}.");
            if (!finish && ZlibNative.GetAvailableInput(stream) == 0)
                return;
        }
    }
}

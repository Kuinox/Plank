using Plank.Writing;

namespace Plank.Tests.Writer;

internal sealed class BufferWriterTests
{
    [Test]
    public void TinyChunksDoNotReserveTheEntireSegmentTable()
    {
        var pool = DefaultParquetBufferPool.Shared;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var writer = new BufferWriter(pool, chunkSizeBytes: 1, initialBufferBytes: 64 * 1024);
        try
        {
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated > 64 * 1024)
                throw new InvalidOperationException($"Segment table reserved {allocated} bytes for a 64 KiB buffer.");

            var bytes = new byte[2048];
            for (var i = 0; i < bytes.Length; i++)
            {
                writer.GetSpan(1)[0] = (byte)i;
                writer.Advance(1);
            }
            writer.CopyTo(bytes);
            for (var i = 0; i < bytes.Length; i++)
                if (bytes[i] != (byte)i)
                    throw new InvalidOperationException($"Unexpected byte at offset {i}.");
        }
        finally
        {
            writer.Dispose();
        }
    }
}

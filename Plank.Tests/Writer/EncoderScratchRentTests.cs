using System.Runtime.InteropServices;
using Plank.Schema;
using Plank.Writing;
using Plank.Writing.Encoding;

namespace Plank.Tests.Writer;

internal sealed class EncoderScratchRentTests
{
    [Test]
    [Arguments("required bytes")]
    [Arguments("optional bytes")]
    [Arguments("memory")]
    [Arguments("float")]
    [Arguments("double")]
    public void FailedSecondRentReturnsTheFirstBuffer(string shape)
    {
        using var pool = new FailSecondRentPool();
        var factory = new BufferWriterFactory(pool, 4096, 4096, 4096, 4096);
        var writer = factory.CreatePageBufferWriter();
        // ALP keeps offsets on the stack through 256 vectors of 1024 values.
        const int count = 256 * 1024 + 1;
        var binary = new Column("value", ParquetPhysicalType.ByteArray);
        try
        {
            switch (shape)
            {
                case "required bytes":
                    DeltaByteArrayEncoding.WriteValues<byte[]>(binary, [[1]], factory, ref writer);
                    break;
                case "optional bytes":
                    DeltaByteArrayEncoding.WriteOptionalValues<byte[], OptionalByteArrayRow>(binary,
                        [[1], null!], factory, ref writer);
                    break;
                case "memory":
                    DeltaByteArrayEncoding.WriteValues<ReadOnlyMemory<byte>>(binary, [new byte[1]], factory, ref writer);
                    break;
                case "float":
                    AlpEncoding.WriteValues<float>(new Column("value", ParquetPhysicalType.Float),
                        new float[count], factory, ref writer);
                    break;
                case "double":
                    AlpEncoding.WriteValues<double>(new Column("value", ParquetPhysicalType.Double),
                        new double[count], factory, ref writer);
                    break;
            }
            throw new InvalidOperationException("Expected the second scratch rent to fail.");
        }
        catch (IOException)
        {
            if (pool.Returns != 1)
                throw new InvalidOperationException($"Expected one scratch return, got {pool.Returns}.");
        }
        finally
        {
            writer.Dispose();
        }
    }

    sealed class FailSecondRentPool : IParquetBufferPool, IDisposable
    {
        nint _allocation;
        public int Returns { get; private set; }

        public ParquetBuffer Rent(uint minimumByteLength)
        {
            if (_allocation != 0)
                throw new IOException("Injected scratch rent failure.");
            var length = checked((int)minimumByteLength);
            _allocation = Marshal.AllocHGlobal(length + 64);
            return ParquetBuffer.Create(_allocation, length + 64, 64, length, _ => Returns++);
        }

        public void Dispose() => Marshal.FreeHGlobal(_allocation);
    }
}

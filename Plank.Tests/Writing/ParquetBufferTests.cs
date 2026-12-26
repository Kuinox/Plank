using System.Runtime.InteropServices;

namespace Plank.Tests.Writing;

[NotInParallel]
internal sealed class ParquetBufferTests
{
    [Test]
    public void LargestRentFitsAtEveryCacheColor()
    {
        // Exercise the arithmetic without allocating 2 GiB or relying on the shared pool's next color.
        const int alignment = 64;
        for (var color = 0; color < 64; color++)
        {
            var required = checked(DefaultParquetBufferPool.MaximumRentByteLength + alignment * (1 + color));
            var expected = (required + 63L) & ~63L;
            if (DefaultParquetBufferPool.Align(required, alignment) != expected)
                throw new InvalidOperationException($"Incorrect allocation size for color {color}.");
        }
        Assert.Throws<OverflowException>(() => DefaultParquetBufferPool.Align(int.MaxValue, alignment));
    }

    [Test]
    public void LargeBuffersStaggerAlignedPayloadsAndReuseRetainedStorage()
    {
        using var pool = new DefaultParquetBufferPool(ParquetBufferRetentionPolicy.ZeroAllocation);
        var buffers = new ParquetBuffer[64];
        var offsets = new HashSet<nint>();
        var addresses = new HashSet<nint>();
        try
        {
            for (var i = 0; i < buffers.Length; i++)
            {
                buffers[i] = pool.Rent(256 * 1024);
                var address = buffers[i].DangerousGetAddress();
                var allocation = Marshal.ReadIntPtr(address - Marshal.SizeOf<ParquetBufferHeader>(),
                    Marshal.OffsetOf<ParquetBufferHeader>(nameof(ParquetBufferHeader.Allocation)).ToInt32());
                offsets.Add(address - allocation);
                addresses.Add(address);
                if (address % 64 != 0 || buffers[i].Length != 256 * 1024)
                    throw new InvalidOperationException("Coloring changed alignment or bucket capacity.");
                buffers[i].Span[0] = (byte)i;
            }
            if (offsets.Count != 64)
                throw new InvalidOperationException("Large allocations did not stagger their payload offsets.");
            var retained = buffers[0].RetainSlice(0, 1);
            try
            {
                for (var i = 0; i < buffers.Length; i++) buffers[i].Dispose();
                if (retained.Span[0] != 0)
                    throw new InvalidOperationException("A retained colored slice lost its storage.");
            }
            finally { retained.Dispose(); }
            var allocationCount = pool.NativeAllocationCount;
            var secondAddresses = CompleteDemandCycle(pool, 64, 256 * 1024);
            if (!addresses.SetEquals(secondAddresses) || pool.NativeAllocationCount != allocationCount)
                throw new InvalidOperationException("Colored storage was not reused after warmup.");
            pool.Trim();
            if (pool.RetainedBytes != 0)
                throw new InvalidOperationException("Trim did not release colored storage.");
        }
        finally
        {
            for (var i = 0; i < buffers.Length; i++) buffers[i].Dispose();
        }
    }

    [Test]
    public void GenericRentUsesBytePoolAndProjectsAsTypedSpan()
    {
        var pool = new TrackingBufferPool();
        using var buffer = pool.Rent<int>(17);
        var values = buffer.AsSpan<int>();
        values[16] = 42;

        if (pool.MinimumByteLength != 17U * sizeof(int))
            throw new InvalidOperationException($"Expected 68 requested bytes, got {pool.MinimumByteLength}.");
        if (values.Length < 17 || values[16] != 42)
            throw new InvalidOperationException("The rented buffer was not projected as an int span.");
    }

    [Test]
    public void GenericRentChecksByteLengthOverflow()
    {
        try
        {
            using var _ = DefaultParquetBufferPool.Shared.Rent<long>(uint.MaxValue);
        }
        catch (OverflowException)
        {
            return;
        }

        throw new InvalidOperationException("Expected typed byte-length calculation to overflow.");
    }

    [Test]
    public void RentReturnsAlignedPowerOfTwoStorage()
    {
        using var buffer = DefaultParquetBufferPool.Shared.Rent(17);

        if (buffer.Length != 32)
            throw new InvalidOperationException($"Expected a 32-byte bucket, got {buffer.Length} bytes.");
        if (buffer.DangerousGetAddress() % 64 != 0)
            throw new InvalidOperationException("Expected the payload to be aligned to 64 bytes.");
    }

    [Test]
    public void TypedSpanProjectsTheSameStorage()
    {
        using var buffer = DefaultParquetBufferPool.Shared.Rent(4 * sizeof(int));
        var values = buffer.AsSpan<int>();
        values[0] = 10;
        values[1] = 20;
        values[2] = 30;
        values[3] = 40;

        if (!values.SequenceEqual([10, 20, 30, 40]))
            throw new InvalidOperationException("Typed buffer projection did not preserve values.");
    }

    [Test]
    public void RetainedSliceSurvivesOriginalOwnerDisposal()
    {
        var buffer = DefaultParquetBufferPool.Shared.Rent(64);
        for (var i = 0; i < buffer.Length; i++)
            buffer.Span[i] = (byte)i;

        using var retained = buffer.RetainSlice(8, 16);
        buffer.Dispose();

        for (var i = 0; i < retained.Length; i++)
            if (retained.Span[i] != i + 8)
                throw new InvalidOperationException("Retained slice contents changed after disposing the original owner.");
    }

    [Test]
    public void DisposingTheSameVariableTwiceIsHarmless()
    {
        var buffer = DefaultParquetBufferPool.Shared.Rent(64);
        buffer.Dispose();
        buffer.Dispose();
    }

    [Test]
    public void ReturnedBlockIsReusedFromTheSameBucket()
    {
        var first = DefaultParquetBufferPool.Shared.Rent(64);
        var address = first.DangerousGetAddress();
        first.Dispose();

        using var second = DefaultParquetBufferPool.Shared.Rent(64);
        if (second.DangerousGetAddress() != address)
            throw new InvalidOperationException("Expected the most recently returned bucket block to be reused.");
    }

    [Test]
    public void ZeroAllocationPolicyRetainsTheObservedHighWaterMark()
    {
        using var pool = new DefaultParquetBufferPool(ParquetBufferRetentionPolicy.ZeroAllocation);
        var firstAddresses = CompleteDemandCycle(pool, 80, 1024);
        var allocationsAfterWarmup = pool.NativeAllocationCount;

        if (pool.RetainedBytes != 80 * 1088)
            throw new InvalidOperationException(
                $"Expected all 80 buffers to remain retained, retained {pool.RetainedBytes} bytes.");

        var secondAddresses = CompleteDemandCycle(pool, 80, 1024);
        if (!firstAddresses.SetEquals(secondAddresses))
            throw new InvalidOperationException("Expected the warmed pool to reuse every allocation.");
        if (pool.NativeAllocationCount != allocationsAfterWarmup)
            throw new InvalidOperationException("Expected no native allocations after warming the pool.");
    }

    [Test]
    public void AdaptivePolicyRetainsTheRollingP99Demand()
    {
        using var pool = new DefaultParquetBufferPool(ParquetBufferRetentionPolicy.Adaptive);
        _ = CompleteDemandCycle(pool, 10, 1024);
        var allocationBytes = pool.RetainedBytes / 10;

        for (var i = 0; i < 99; i++)
            _ = CompleteDemandCycle(pool, 1, 1024);

        if (pool.RetainedBytes != allocationBytes)
            throw new InvalidOperationException(
                $"Expected one p99 buffer ({allocationBytes} bytes), retained {pool.RetainedBytes} bytes.");
    }

    [Test]
    public void RetainedByteBudgetCapsEitherPolicy()
    {
        const int allocationBytesFor64ByteBuffer = 128;
        using var pool = new DefaultParquetBufferPool(ParquetBufferRetentionPolicy.ZeroAllocation,
            2 * allocationBytesFor64ByteBuffer);

        _ = CompleteDemandCycle(pool, 4, 64);

        if (pool.RetainedBytes != 2 * allocationBytesFor64ByteBuffer)
            throw new InvalidOperationException(
                $"Expected the byte budget to retain 256 bytes, retained {pool.RetainedBytes} bytes.");
    }

    [Test]
    public void MemoryPressureReleasesIdleBuffers()
    {
        using var pool = new DefaultParquetBufferPool(ParquetBufferRetentionPolicy.ZeroAllocation, long.MaxValue,
            static () => true, minimumRetainedBytesForPressureCheck: 0,
            memoryPressureCheckIntervalMilliseconds: 0);

        _ = CompleteDemandCycle(pool, 4, 1024);

        if (pool.RetainedBytes != 0)
            throw new InvalidOperationException(
                $"Expected memory pressure to trim every idle buffer, retained {pool.RetainedBytes} bytes.");
    }

    [Test]
    public void TrimReleasesIdleBuffersWithoutForgettingDemand()
    {
        using var pool = new DefaultParquetBufferPool(ParquetBufferRetentionPolicy.ZeroAllocation);
        _ = CompleteDemandCycle(pool, 4, 1024);

        pool.Trim();
        if (pool.RetainedBytes != 0)
            throw new InvalidOperationException("Expected Trim to release every idle buffer.");

        _ = CompleteDemandCycle(pool, 4, 1024);
        if (pool.RetainedBytes == 0)
            throw new InvalidOperationException("Expected the high-water mark to remain learned after Trim.");
    }

    [Test]
    public void RetainAndReleaseAreThreadSafe()
    {
        using var buffer = DefaultParquetBufferPool.Shared.Rent(64);
        var address = buffer.DangerousGetAddress();

        Parallel.For(0, 4096, _ =>
        {
            var retained = buffer.Retain();
            try
            {
                if (retained.DangerousGetAddress() != address)
                    throw new InvalidOperationException("Retain changed the payload address.");
            }
            finally
            {
                retained.Dispose();
            }
        });
    }

    [Test]
    public void RetainAndReleaseDoNotAllocateManagedMemory()
    {
        using var buffer = DefaultParquetBufferPool.Shared.Rent(64);
        for (var i = 0; i < 16; i++)
        {
            var warmup = buffer.Retain();
            warmup.Dispose();
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1024; i++)
        {
            var retained = buffer.Retain();
            retained.Dispose();
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        if (allocated != 0)
            throw new InvalidOperationException($"Expected retain/release to allocate zero bytes, saw {allocated}.");
    }

    static HashSet<nint> CompleteDemandCycle(DefaultParquetBufferPool pool, int count, uint byteLength)
    {
        var buffers = new ParquetBuffer[count];
        var addresses = new HashSet<nint>();
        for (var i = 0; i < buffers.Length; i++)
        {
            buffers[i] = pool.Rent(byteLength);
            addresses.Add(buffers[i].DangerousGetAddress());
        }

        for (var i = 0; i < buffers.Length; i++)
            buffers[i].Dispose();

        return addresses;
    }

    sealed class TrackingBufferPool : IParquetBufferPool
    {
        internal uint MinimumByteLength;

        public ParquetBuffer Rent(uint minimumByteLength)
        {
            MinimumByteLength = minimumByteLength;
            return DefaultParquetBufferPool.Shared.Rent(minimumByteLength);
        }
    }
}

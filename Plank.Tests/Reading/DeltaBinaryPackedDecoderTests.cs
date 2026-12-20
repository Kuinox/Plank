using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Reading.Logical.Internal;
using Plank.Writing;
using Plank.Writing.Encoding;

namespace Plank.Tests.Reading;

internal sealed class DeltaBinaryPackedDecoderTests
{
    internal static int ReadNullableInt32Batched(ReadOnlySpan<byte> payload, Span<int?> values,
        bool canonicalLayout)
    {
        var state = DeltaBinaryPackedDecoder.StartBatch(payload, values.Length, isInt64: false);
        while (state.Active)
        {
            var count = state.NextBatchCount(64);
            DeltaBinaryPackedDecoder.ReadNullableInt32Batch(payload, values.Slice(state.ValuesRead, count),
                ref state, canonicalLayout);
        }
        return state.Offset;
    }

    [Test]
    public void OversizedMiniBlockIsCorruptWhenPackedPayloadIsMissing()
    {
        // The reported page declares 2,527,943,296 values per block, four
        // mini-blocks, 5,000 values, and 20 bits for the first mini-block.
        byte[] payload = [0x80, 0xb5, 0xb5, 0xb5, 0x09, 4, 0x88, 0x27, 0,
            0, 20, 20, 20, 20];
        Assert.Throws<CorruptParquetException>(() =>
        {
            var batch = DeltaBinaryPackedDecoder.StartBatch(payload, 5000, isInt64: false);
            DeltaBinaryPackedDecoder.ReadInt32Batch(payload, new int[5000], ref batch);
        });
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.GetEncodedLength(payload, 5000));
    }

    [Test]
    public void LargeZeroWidthMiniBlockIsValid()
    {
        // A huge block may be legal when the used mini-block has no packed bytes.
        byte[] payload = [0x80, 0xff, 0xff, 0xff, 0x0f, 1, 2, 42, 0, 0];
        var state = DeltaBinaryPackedDecoder.StartBatch(payload, 2, isInt64: false);
        var values = new int[2];
        DeltaBinaryPackedDecoder.ReadInt32Batch(payload, values, ref state);
        var longs = new long[2];
        var nullable = new int?[2];
        var narrow = new byte[2];
        DeltaBinaryPackedDecoder.ReadInt64(payload, longs);
        ReadNullableInt32Batched(payload, nullable, true);
        DeltaBinaryPackedDecoder.ReadNarrowInt32<byte>(payload, narrow);
        if (!values.SequenceEqual(new[] { 21, 21 }) || !longs.SequenceEqual(new long[] { 21, 21 }) ||
            !nullable.SequenceEqual(new int?[] { 21, 21 }) || !narrow.SequenceEqual(new byte[] { 21, 21 }) ||
            state.Offset != payload.Length || DeltaBinaryPackedDecoder.GetEncodedLength(payload, 2) != payload.Length)
            throw new InvalidOperationException("Large zero-width mini-block did not decode.");
    }

    [Test]
    public void MiniBlockWidthsRespectPhysicalTypeAndPayloadBounds()
    {
        var width33 = CreateDeclaredWidthPayload(33, 2);
        var width65 = CreateDeclaredWidthPayload(65, 2);
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt32(width33, new int[2]));
        Assert.Throws<CorruptParquetException>(() => ReadNullableInt32Batched(width33, new int?[2], true));
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadNarrowInt32<byte>(width33, new byte[2]));
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.GetEncodedLength(width33, 2));
        var longs = new long[2];
        DeltaBinaryPackedDecoder.ReadInt64(width33, longs);
        if (!longs.SequenceEqual(new long[2]))
            throw new InvalidOperationException("INT64 width 33 did not decode.");
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt64(width65, new long[2]));

        // A partially filled mini-block still requires its full padded payload.
        var truncated = CreateDeclaredWidthPayload(8, 2)[..^1];
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt32(truncated, new int[2]));
        Assert.Throws<CorruptParquetException>(() => ReadNullableInt32Batched(truncated, new int?[2], true));
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadNarrowInt32<byte>(truncated, new byte[2]));
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt64(truncated, new long[2]));
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.GetEncodedLength(truncated, 2));
    }

    [Test]
    public void OversizedValueCountIsCorruptBeforeAllocation()
    {
        byte[] payload = [0x80, 1, 4, 0x80, 0x80, 0x80, 0x80, 8, 0];
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt32(payload));
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.StartBatch(payload, 0, isInt64: true));
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.StartBatch(payload, 0, isInt64: false));
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.GetEncodedLength(payload, 0));
    }

    [Test]
    public void ConstantInt64DeltasPreserveWrappingTailsAndBatchBoundaries()
    {
        foreach (var (blockSize, miniBlocks) in new[] { (128, 1), (128, 2), (128, 4), (256, 4), (256, 8), (512, 16) })
        foreach (var count in new[] { 1, 2, 4, 5, 31, 32, 33, 34, 128, 129, 130, 257, 513 })
        foreach (var delta in new[] { 0L, 37L, -37L, long.MinValue, long.MaxValue })
        {
            var payload = new List<byte>();
            WriteUnsignedVarIntReference((ulong)blockSize, payload);
            WriteUnsignedVarIntReference((ulong)miniBlocks, payload);
            WriteUnsignedVarIntReference((ulong)count, payload);
            const long firstValue = long.MaxValue - 3;
            WriteUnsignedVarIntReference(unchecked((ulong)((firstValue << 1) ^ (firstValue >> 63))), payload);
            var expected = new long[count];
            expected[0] = firstValue;
            for (var i = 1; i < count; i++) expected[i] = unchecked(expected[i - 1] + delta);
            for (var i = 1; i < count; i += blockSize)
            {
                WriteUnsignedVarIntReference(unchecked((ulong)((delta << 1) ^ (delta >> 63))), payload);
                payload.AddRange(new byte[miniBlocks]); // No residual bits: every value advances by minDelta.
            }
            var bytes = payload.ToArray();
            var decoded = new long[count + 2];
            decoded[0] = decoded[^1] = 123456789;
            var consumed = DeltaBinaryPackedDecoder.ReadInt64(bytes, decoded.AsSpan(1, count));
            if (consumed != bytes.Length || !decoded.AsSpan(1, count).SequenceEqual(expected)
                || decoded[0] != 123456789 || decoded[^1] != 123456789)
                throw new InvalidOperationException($"Constant delta {delta}, count {count} failed.");
            var batch = DeltaBinaryPackedDecoder.StartBatch(bytes, count, isInt64: true);
            var batched = new long[count];
            while (batch.Active)
            {
                var length = batch.NextBatchCount(64);
                DeltaBinaryPackedDecoder.ReadInt64Batch(bytes,
                    batched.AsSpan(batch.ValuesRead, length), ref batch);
            }
            if (!batched.SequenceEqual(expected) || batch.Offset != bytes.Length)
                throw new InvalidOperationException($"Batched constant delta {delta}, count {count} failed.");
        }
    }

    [Test]
    public void UnusedMiniBlockWidthsDoNotConsumeTheNextStream()
    {
        // Two values: 0, 1. Only the first of four mini-blocks has payload.
        // Its 32 one-bit residuals are padded; unused widths may be arbitrary.
        byte[] encoded = [0x80, 1, 4, 2, 0, 0, 1, 255, 64, 17, 1, 0, 0, 0];
        byte[] payload = [.. encoded, 0x80, 1, 4, 1, 0];
        var ints = new int[2];
        var longs = new long[2];
        var nullable = new int?[2];
        var narrow = new byte[2];
        if (DeltaBinaryPackedDecoder.GetEncodedLength(payload, 2) != encoded.Length ||
            DeltaBinaryPackedDecoder.ReadInt32(payload, ints) != encoded.Length ||
            DeltaBinaryPackedDecoder.ReadInt64(payload, longs) != encoded.Length ||
            ReadNullableInt32Batched(payload, nullable, canonicalLayout: true) != encoded.Length ||
            DeltaBinaryPackedDecoder.ReadNarrowInt32<byte>(payload, narrow) != encoded.Length ||
            !ints.SequenceEqual(new[] { 0, 1 }) || !longs.SequenceEqual(new long[] { 0, 1 }) ||
            !nullable.SequenceEqual(new int?[] { 0, 1 }) || !narrow.SequenceEqual(new byte[] { 0, 1 }))
            throw new InvalidOperationException("Unused mini-blocks consumed the next delta stream.");
        Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt32(encoded[..^1]));
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(5)]
    [Arguments(6)]
    [Arguments(7)]
    [Arguments(8)]
    [Arguments(9)]
    [Arguments(10)]
    [Arguments(11)]
    [Arguments(12)]
    [Arguments(13)]
    [Arguments(14)]
    [Arguments(15)]
    [Arguments(16)]
    public void ReadIntegerResidualsPreserveLanesTailsAndWrapping(int bitWidth)
    {
        foreach (var count in new[] { 32, 33, 34, 128, 129, 130, 257 })
        foreach (var minDelta in new[] { -17L, int.MaxValue, (long)int.MinValue, 4_294_967_285L, long.MaxValue - ushort.MaxValue })
        {
            var payload = new List<byte>();
            WriteUnsignedVarIntReference(128, payload);
            WriteUnsignedVarIntReference(4, payload);
            WriteUnsignedVarIntReference((ulong)count, payload);
            WriteUnsignedVarIntReference((ulong)int.MaxValue * 2, payload);
            var expected = new int[count];
            var expectedLongs = new long[count];
            expected[0] = int.MaxValue;
            expectedLongs[0] = int.MaxValue;
            var previous = (long)expected[0];
            var random = new Random(bitWidth * 1000 + count);
            for (var first = 1; first < count; first += 128)
            {
                var deltas = new long[128];
                for (var i = 0; i < deltas.Length; i++)
                {
                    var residual = (i % 32) switch
                    {
                        0 => 0,
                        31 => (1 << bitWidth) - 1,
                        _ => random.Next(1 << bitWidth)
                    };
                    deltas[i] = minDelta + residual;
                    if (first + i < count)
                    {
                        previous = unchecked(previous + deltas[i]);
                        expected[first + i] = unchecked((int)previous);
                        expectedLongs[first + i] = previous;
                    }
                }
                WriteDeltaBlockReference(deltas, minDelta, payload, Math.Min(128, count - first));
            }

            var bytes = payload.ToArray();
            var decoded = new int[count + 2];
            decoded[0] = decoded[^1] = 123456789;
            var consumed = DeltaBinaryPackedDecoder.ReadInt32(bytes, decoded.AsSpan(1, count));
            if (consumed != bytes.Length || !decoded.AsSpan(1, count).SequenceEqual(expected) ||
                decoded[0] != 123456789 || decoded[^1] != 123456789)
                throw new InvalidOperationException($"Int32 width {bitWidth}, count {count} failed.");
            var batchState = DeltaBinaryPackedDecoder.StartBatch(bytes, count, isInt64: false);
            var batched = new int[count];
            while (batchState.Active)
            {
                var length = batchState.NextBatchCount(64);
                DeltaBinaryPackedDecoder.ReadInt32Batch(bytes,
                    batched.AsSpan(batchState.ValuesRead, length), ref batchState);
            }
            if (!batched.SequenceEqual(expected) || batchState.Offset != bytes.Length)
                throw new InvalidOperationException($"Batched Int32 width {bitWidth}, count {count} failed.");
            var longs = new long[count + 2];
            longs[0] = longs[^1] = 123456789;
            consumed = DeltaBinaryPackedDecoder.ReadInt64(bytes, longs.AsSpan(1, count));
            if (consumed != bytes.Length || !longs.AsSpan(1, count).SequenceEqual(expectedLongs) ||
                longs[0] != 123456789 || longs[^1] != 123456789)
                throw new InvalidOperationException($"Int64 width {bitWidth}, count {count} failed.");
            batchState = DeltaBinaryPackedDecoder.StartBatch(bytes, count, isInt64: true);
            var batchedLongs = new long[count];
            while (batchState.Active)
            {
                var length = batchState.NextBatchCount(64);
                DeltaBinaryPackedDecoder.ReadInt64Batch(bytes,
                    batchedLongs.AsSpan(batchState.ValuesRead, length), ref batchState);
            }
            if (!batchedLongs.SequenceEqual(expectedLongs) || batchState.Offset != bytes.Length)
                throw new InvalidOperationException($"Batched Int64 width {bitWidth}, count {count} failed.");
            foreach (var canonicalLayout in new[] { false, true })
            {
                var nullable = new int?[count + 2];
                ReadNullableInt32Batched(bytes, nullable.AsSpan(1, count), canonicalLayout);
                if (!nullable.AsSpan(1, count).SequenceEqual(expected.Select(static value => (int?)value).ToArray()) ||
                    nullable[0] is not null || nullable[^1] is not null)
                    throw new InvalidOperationException($"Nullable Int32 width {bitWidth}, count {count} failed.");
            }
        }
    }

    [Test]
    public void Avx2MiniBlocksPreserveEveryWidthWrappingAndExactInputBounds()
    {
        if (!System.Runtime.Intrinsics.X86.Avx2.IsSupported) return;

        for (var width = 1; width <= 16; width++)
        for (var padding = 0; padding <= 7; padding++)
        foreach (var minDelta in new[] { 0L, -37L, long.MinValue, long.MaxValue })
        {
            var packed = new byte[width * 4 + padding];
            packed.AsSpan(width * 4).Fill(0xff);
            var random = new Random(width * 100 + padding);
            var expected = new long[32];
            var prior = long.MaxValue - 3;
            for (var i = 0; i < 32; i++)
            {
                var residual = i switch
                {
                    0 => 0,
                    31 => (1 << width) - 1,
                    _ => random.Next(1 << width)
                };
                for (var bit = 0; bit < width; bit++)
                    if ((residual & (1 << bit)) != 0)
                    {
                        var position = i * width + bit;
                        packed[position / 8] |= (byte)(1 << (position % 8));
                    }
                prior = unchecked(prior + minDelta + residual);
                expected[i] = prior;
            }

            var longs = new long[34];
            var ints = new int[34];
            var nullable = new int?[34];
            longs[0] = longs[^1] = 123456789;
            ints[0] = ints[^1] = 123456789;
            var previous = long.MaxValue - 3;
            DeltaBinaryPackedDecoder.DecodeInt64MiniBlockAvx2(packed, width, minDelta,
                ref previous, longs.AsSpan(1, 32));
            if (!longs.AsSpan(1, 32).SequenceEqual(expected) || previous != expected[^1] ||
                longs[0] != 123456789 || longs[^1] != 123456789)
                throw new InvalidOperationException($"Int64 AVX2 width {width}, padding {padding} failed.");

            var expectedInts = expected.Select(static v => unchecked((int)v)).ToArray();
            previous = long.MaxValue - 3;
            DeltaBinaryPackedDecoder.DecodeInt32MiniBlockAvx2(packed, width, minDelta,
                ref previous, ints.AsSpan(1, 32));
            if (!ints.AsSpan(1, 32).SequenceEqual(expectedInts) ||
                unchecked((int)previous) != expectedInts[^1] || ints[0] != 123456789 || ints[^1] != 123456789)
                throw new InvalidOperationException($"Int32 AVX2 width {width}, padding {padding} failed.");

            previous = long.MaxValue - 3;
            DeltaBinaryPackedDecoder.DecodeNullableInt32MiniBlockAvx2(packed, width, minDelta,
                ref previous, nullable.AsSpan(1, 32));
            if (!nullable.AsSpan(1, 32).SequenceEqual(expectedInts.Select(static v => (int?)v).ToArray()) ||
                unchecked((int)previous) != expectedInts[^1] || nullable[0] is not null || nullable[^1] is not null)
                throw new InvalidOperationException($"Nullable Int32 AVX2 width {width}, padding {padding} failed.");
        }
    }

    [Test]
    public void ReadInt32HandlesWrappingDeltas()
    {
        var values = new[] { int.MinValue, int.MaxValue, int.MinValue, 0 };
        var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 1024, 1024);
        try
        {
            DeltaBinaryPackedEncoding.WriteInt32(values, ref writer);

            var payload = new byte[writer.WrittenLength];
            writer.CopyTo(payload);

            var decoded = DeltaBinaryPackedDecoder.ReadInt32(payload);

            if (!decoded.SequenceEqual(values))
                throw new InvalidOperationException("Delta binary packed Int32 values did not round-trip.");
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Test]
    public void ReadInt32PortableMiniBlocksHandleEveryPackedWidth()
    {
        for (var width = 1; width <= 32; width++)
        foreach (var count in new[] { 2, 17, 33, 97 })
        {
            var residuals = new long[count == 97 ? 96 : 32];
            var mask = (1L << width) - 1;
            for (var i = 0; i < residuals.Length; i++)
                residuals[i] = ((1L << (width - 1)) + i) & mask;

            var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 256, 256);
            try
            {
                DeltaBinaryPackedEncoding.WritePackedUnsignedValues(
                    residuals.AsSpan(0, 32), width, ref writer);
                if (count == 97)
                {
                    DeltaBinaryPackedEncoding.WritePackedUnsignedValues(
                        residuals.AsSpan(32, 32), width, ref writer);
                    DeltaBinaryPackedEncoding.WritePackedUnsignedValues(
                        residuals.AsSpan(64, 32), width, ref writer);
                }
                var payload = new byte[10 + writer.WrittenLength];
                byte[] header = [0x80, 0x01, 0x04, (byte)count, 0, 0,
                    (byte)width, count == 97 ? (byte)width : (byte)0,
                    count == 97 ? (byte)width : (byte)0, 0];
                header.CopyTo(payload, 0);
                writer.CopyTo(payload.AsSpan(header.Length));

                var expected = new int[count];
                var expectedLong = new long[count];
                long running = 0;
                for (var i = 1; i < count; i++)
                {
                    running = unchecked(running + residuals[i - 1]);
                    expected[i] = unchecked((int)running);
                    expectedLong[i] = running;
                }

                var decoded = new int[count];
                var consumed = DeltaBinaryPackedDecoder.ReadInt32(payload, decoded);
                if (!decoded.SequenceEqual(expected) || consumed != payload.Length)
                    throw new InvalidOperationException(
                        $"Portable Int32 decode failed for width {width}, count {count}.");

                var nullable = new int?[count];
                foreach (var canonicalLayout in new[] { false, true })
                {
                    consumed = ReadNullableInt32Batched(
                        payload, nullable, canonicalLayout);
                    if (!nullable.SequenceEqual(expected.Select(static value => (int?)value)) ||
                        consumed != payload.Length)
                        throw new InvalidOperationException(
                            $"Portable nullable Int32 decode failed for width {width}, " +
                            $"count {count}, canonical {canonicalLayout}.");
                }

                var decodedLong = new long[count];
                consumed = DeltaBinaryPackedDecoder.ReadInt64(payload, decodedLong);
                if (!decodedLong.SequenceEqual(expectedLong) || consumed != payload.Length)
                    throw new InvalidOperationException(
                        $"Portable Int64 decode failed for width {width}, count {count}.");
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    [Test]
    public void ReadNullableInt32WritesDirectlyAcrossVectorWidthsAndScalarFallback()
    {
        var values = new int[257];
        values[0] = int.MinValue;
        values[1] = int.MaxValue;
        for (var i = 2; i < values.Length; i++)
            values[i] = i % 37 == 0
                ? unchecked(values[i - 1] + int.MaxValue)
                : unchecked(values[i - 1] + (i % 17) - 8);

        var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 1024, 1024);
        try
        {
            DeltaBinaryPackedEncoding.WriteInt32(values, ref writer);
            var payload = new byte[writer.WrittenLength];
            writer.CopyTo(payload);

            foreach (var canonicalLayout in new[] { false, true })
            {
                var decoded = new int?[values.Length];
                ReadNullableInt32Batched(payload, decoded, canonicalLayout);
                if (!decoded.SequenceEqual(values.Select(static value => (int?)value)))
                    throw new InvalidOperationException(
                        $"Direct nullable Int32 decode differs with canonicalLayout={canonicalLayout}.");
            }
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <remarks>
    /// The format fixes neither the block size nor the mini-block count: the
    /// block size is a multiple of 128 and the mini-block size a multiple of 32,
    /// and that is all. Arrow uses 128/4 for INT32 but 256/4 for INT64, so
    /// requiring 128/4 rejected every int64 delta column it has ever written —
    /// all of them, on every format version, whatever the values held.
    /// </remarks>
    [Test]
    public async Task ReadsInt64ValuesWrittenWithALargerBlockSize()
    {
        var random = new Random(20260820);
        var values = new long[500];
        values[0] = long.MinValue;
        values[1] = long.MaxValue;
        values[2] = 0;
        for (var i = 3; i < values.Length; i++)
            values[i] = random.NextInt64();

        using var stream = new MemoryStream();
        using (var properties = new ParquetSharp.WriterPropertiesBuilder()
            .Compression(ParquetSharp.Compression.Uncompressed)
            .DisableDictionary()
            .Encoding(ParquetSharp.Encoding.DeltaBinaryPacked)
            .Build())
        using (var writer = new ParquetSharp.ParquetFileWriter(stream,
            [new ParquetSharp.Column<long>("value")], null, properties, null, leaveOpen: true))
        {
            using (var rowGroup = writer.AppendRowGroup())
            using (var column = rowGroup.NextColumn())
                column.LogicalWriter<long>().WriteBatch(values);
            writer.Close();
        }

        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(stream.ToArray(), writable: false));
        var read = new List<long>();
        foreach (var buffer in reader.RowGroups[0].Column<long>(reader.Schema.LeafColumns[0]))
            read.AddRange(buffer.Values.ToArray());

        await Assert.That(read).IsEquivalentTo(values);
    }

    [Test]
    [Arguments(100u, 4u)]   // not a multiple of 128
    [Arguments(0u, 4u)]     // no values per block at all
    [Arguments(128u, 5u)]   // does not divide the block
    [Arguments(128u, 0u)]   // no mini-blocks
    [Arguments(128u, 128u)] // a one-value mini-block, not a multiple of 32
    public void RejectsABlockLayoutTheFormatDoesNotAllow(uint blockSize, uint miniBlockCount)
    {
        var payload = new List<byte>();
        WriteUnsignedVarIntReference(blockSize, payload);
        WriteUnsignedVarIntReference(miniBlockCount, payload);
        WriteUnsignedVarIntReference(1, payload);
        WriteUnsignedVarIntReference(0, payload);

        try
        {
            DeltaBinaryPackedDecoder.ReadInt32(payload.ToArray(), new int[1]);
            throw new InvalidOperationException(
                $"Expected block size {blockSize} with {miniBlockCount} mini-blocks to be rejected.");
        }
        catch (CorruptParquetException)
        {
        }
    }

    /// <remarks>
    /// The bit widths of a block are read into a stack buffer, so the count a
    /// page may declare has to stop somewhere. Writers use 4; this only checks
    /// that the limit is reported rather than overrunning.
    /// </remarks>
    [Test]
    public void RejectsMoreMiniBlocksPerBlockThanTheDecoderWillHold()
    {
        var payload = new List<byte>();
        WriteUnsignedVarIntReference(32 * 128, payload);
        WriteUnsignedVarIntReference(128, payload);
        WriteUnsignedVarIntReference(1, payload);
        WriteUnsignedVarIntReference(0, payload);

        try
        {
            DeltaBinaryPackedDecoder.ReadInt32(payload.ToArray(), new int[1]);
            throw new InvalidOperationException("Expected 128 mini-blocks per block to be rejected.");
        }
        catch (NotSupportedException)
        {
        }
    }

    [Test]
    public void ReadConsumedByteCountIncludesPaddedMiniBlockBytes()
    {
        var values = new[] { 4, 11, 3, 18, 2 };
        var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 1024, 1024);
        try
        {
            DeltaBinaryPackedEncoding.WriteInt32(values, ref writer);

            var payload = new byte[writer.WrittenLength + 3];
            writer.CopyTo(payload);
            payload[^3] = 0xAA;
            payload[^2] = 0xBB;
            payload[^1] = 0xCC;

            var decoded = DeltaBinaryPackedDecoder.ReadInt32(payload);
            var (_, consumed) = DeltaBinaryPackedDecoder.ReadUInt32WithConsumedBytes(payload);

            if (!decoded.SequenceEqual(values))
                throw new InvalidOperationException("Delta binary packed values did not round-trip.");
            if (consumed != writer.WrittenLength)
                throw new InvalidOperationException(
                    $"Expected consumed byte count {writer.WrittenLength}, got {consumed}.");
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Test]
    public void PackedMiniBlocksMatchReferenceAcrossBitWidths()
    {
        for (var width = 0; width <= 64; width++)
        {
            var values = CreatePackedValues(width);
            var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 1024, 1024);
            try
            {
                DeltaBinaryPackedEncoding.WritePackedUnsignedValues(values, width, ref writer);

                var actual = new byte[writer.WrittenLength];
                writer.CopyTo(actual);
                var expected = PackReference(values, width);
                if (!actual.SequenceEqual(expected))
                    throw new InvalidOperationException(
                        $"Packed bytes for bit width {width} do not match the reference implementation.");
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    [Test]
    public void Packed13BitMiniBlocksMatchReferenceForEveryValueInEveryLane()
    {
        const int bitWidth = 13;
        const long mask = (1L << bitWidth) - 1;
        var values = new long[32];
        var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 64, 64);
        try
        {
            // Across 16,384 cases, every lane sees every 13-bit value both with and without
            // irrelevant high bits. This also verifies the direct packer's masking semantics.
            for (var testCase = 0; testCase < 2 * (mask + 1); testCase++)
            {
                var highBits = testCase > mask ? ~mask : 0;
                var seed = testCase & (int)mask;
                for (var lane = 0; lane < values.Length; lane++)
                    values[lane] = ((seed + lane * 257) & mask) | highBits;

                writer.Reset();
                DeltaBinaryPackedEncoding.WritePackedUnsignedValues(values, bitWidth, ref writer);

                var expected = PackReference(values, bitWidth);
                if (!writer.TryGetSingleWrittenSpan(out var actual) || !actual.SequenceEqual(expected))
                    throw new InvalidOperationException(
                        $"Packed 13-bit bytes do not match the reference for case {testCase}.");
            }
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Test]
    public void WriteInt32MatchesReferenceAcrossBlockBoundaries()
    {
        int[] counts = [0, 1, 127, 128, 129];
        foreach (var count in counts)
        {
            var values = new int[count];
            for (var i = 0; i < values.Length; i++)
                values[i] = (i % 4) switch
                {
                    0 => int.MinValue,
                    1 => int.MaxValue,
                    2 => i * 17,
                    _ => -i * 31
                };

            AssertEncodedBytes(values, EncodeInt32Reference(values), chunkSize: 7,
                requireMultipleSegments: count == 129);
        }
    }

    [Test]
    public void CompactByteInputMatchesInt32WireBytesAcrossBlockBoundaries()
    {
        int[] counts = [0, 1, 31, 127, 128, 129, 257];
        foreach (var count in counts)
        {
            var values = new byte[count];
            for (var i = 0; i < values.Length; i++)
                values[i] = (byte)((i * 73 + (i >> 3) * 19) & 0xff);
            var expected = EncodeInt32Reference(Array.ConvertAll(values, static value => (int)value));
            var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 7, 7);
            try
            {
                DeltaBinaryPackedEncoding.WriteByteValuesAsInt32(values, ref writer);
                AssertEncodedBytes(ref writer, expected, requireMultipleSegments: count == 257);
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    [Test]
    public void WriteInt32PackingDispatchMatchesReferenceAcrossWidthsAndPartialBlocks()
    {
        int[] counts = [3, 31, 32, 33, 127, 128, 129, 257];
        for (var bitWidth = 0; bitWidth <= 33; bitWidth++)
        foreach (var count in counts)
        {
            var values = CreateValuesForBitWidth(bitWidth, count);
            AssertEncodedBytes(values, EncodeInt32Reference(values), chunkSize: 7);
        }
    }

    [Test]
    public void WriteInt32MatchesReferenceAcrossPortableVectorBoundaries()
    {
        int[] counts = [2, 3, 4, 5, 7, 8, 9, 126, 127, 128, 129, 130, 255, 256, 257];
        foreach (var count in counts)
        {
            var values = new int[count];
            for (var i = 0; i < values.Length; i++)
                values[i] = (i % 4) switch
                {
                    0 => int.MinValue,
                    1 => int.MaxValue,
                    2 => unchecked(i * 0x5A17C9E3),
                    _ => unchecked(-i * 0x27D4EB2D)
                };

            AssertEncodedBytes(values, EncodeInt32Reference(values), chunkSize: 7);
        }
    }

    [Test]
    public void WriteInt32PackingDispatchMatchesReferenceAcrossMixedMiniBlockWidths()
    {
        int[] counts = [33, 127, 128, 129, 257];
        int[][] widthPatterns =
        [
            [0, 1, 2, 4],
            [4, 3, 2, 1],
            [4, 5, 4, 4],
            [5, 6, 7, 8],
            [9, 10, 11, 12],
            [4, 9, 13, 10],
            [13, 4, 13, 5],
            [12, 13, 14, 13]
        ];
        foreach (var widths in widthPatterns)
        foreach (var count in counts)
        {
            var values = CreateInt32ValuesForMiniBlockWidths(count, widths);
            AssertEncodedBytes(values, EncodeInt32Reference(values), chunkSize: 7);
        }
    }

    [Test]
    public void WriteInt64MatchesReferenceForExtremeFirstValues()
    {
        long[][] cases =
        [
            [],
            [long.MinValue],
            [long.MaxValue],
            [long.MinValue, long.MaxValue],
            [long.MaxValue, long.MinValue]
        ];
        foreach (var values in cases)
            AssertEncodedBytes(values, EncodeInt64Reference(values), chunkSize: 1);
    }

    [Test]
    public void WriteInt64MatchesReferenceAcrossBlockBoundaries()
    {
        int[] counts = [0, 1, 2, 3, 4, 5, 7, 8, 9, 31, 32, 33, 126, 127, 128, 129, 130, 255, 256, 257];
        foreach (var count in counts)
        {
            var values = new long[count];
            for (var i = 0; i < values.Length; i++)
                values[i] = (i % 5) switch
                {
                    0 => long.MinValue,
                    1 => long.MaxValue,
                    2 => i * 17L,
                    3 => -i * 31L,
                    _ => unchecked((long)((ulong)i * 0x9E3779B97F4A7C15UL))
                };

            AssertEncodedBytes(values, EncodeInt64Reference(values), chunkSize: 7);
        }
    }

    [Test]
    public void WriteInt64PackingDispatchMatchesReferenceAcrossWidthsAndPartialBlocks()
    {
        int[] counts = [3, 31, 32, 33, 127, 128, 129, 257];
        for (var bitWidth = 0; bitWidth <= 64; bitWidth++)
        foreach (var count in counts)
        {
            var values = CreateInt64ValuesForBitWidth(bitWidth, count);
            AssertEncodedBytes(values, EncodeInt64Reference(values), chunkSize: 7);
        }
    }

    [Test]
    public void WriteInt64PackingDispatchMatchesReferenceAcrossMixedMiniBlockWidths()
    {
        int[] counts = [33, 127, 128, 129, 257];
        int[][] widthPatterns =
        [
            [0, 1, 2, 4],
            [4, 3, 2, 1],
            [4, 5, 4, 4],
            [5, 6, 7, 8],
            [9, 10, 11, 12],
            [4, 9, 13, 10],
            [13, 4, 13, 5],
            [12, 13, 14, 13],
            [64, 0, 1, 4]
        ];
        foreach (var widths in widthPatterns)
        foreach (var count in counts)
        {
            var values = CreateInt64ValuesForMiniBlockWidths(count, widths);
            AssertEncodedBytes(values, EncodeInt64Reference(values), chunkSize: 7);
        }
    }

    [Test]
    public void WriteInt32PreservesKnownPayload()
    {
        int[] values = [4, 11, 3, 18, 2];
        var expected = Convert.FromHexString(
            "80010405081F05000000177D000000000000000000000000000000000000");
        AssertEncodedBytes(values, expected, chunkSize: 7, requireMultipleSegments: true);
    }

    [Test]
    public void ReadInt32RoundTripsPartialBlocksAndSignedExtremes()
    {
        int[] counts = [0, 1, 2, 7, 8, 9, 31, 32, 33, 127, 128, 129, 257];
        foreach (var count in counts)
        {
            var values = new int[count];
            for (var i = 0; i < values.Length; i++)
                values[i] = (i % 4) switch
                {
                    0 => int.MinValue,
                    1 => int.MaxValue,
                    2 => i,
                    _ => -i
                };

            var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 4096, 4096);
            try
            {
                DeltaBinaryPackedEncoding.WriteInt32(values, ref writer);

                var payload = new byte[writer.WrittenLength];
                writer.CopyTo(payload);
                var decoded = DeltaBinaryPackedDecoder.ReadInt32(payload);
                if (!decoded.SequenceEqual(values))
                    throw new InvalidOperationException(
                        $"Delta binary packed values did not round-trip for count {count}.");
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    [Test]
    public void ReadInt32IntoSpanRoundTripsPackedWidthsAndPartialMiniBlocks()
    {
        int[] counts = [2, 31, 32, 33, 127, 128, 129, 257, 4097];
        foreach (var count in counts)
            for (var distribution = 0; distribution < 3; distribution++)
            {
                var values = CreateDecodeValues(count, distribution);
                var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 4096, 4096);
                try
                {
                    DeltaBinaryPackedEncoding.WriteInt32(values, ref writer);
                    var payload = new byte[writer.WrittenLength];
                    writer.CopyTo(payload);
                    var decoded = new int[values.Length];

                    var consumed = DeltaBinaryPackedDecoder.ReadInt32(payload, decoded);

                    if (!decoded.SequenceEqual(values))
                        throw new InvalidOperationException(
                            $"Span decode did not round-trip {count} values for distribution {distribution}.");
                    if (consumed != payload.Length)
                        throw new InvalidOperationException(
                            $"Span decode consumed {consumed} bytes instead of {payload.Length}.");
                }
                finally
                {
                    writer.Dispose();
                }
            }
    }

    [Test]
    public void ReadInt32IntoSpanRoundTripsEveryValidPackedWidth()
    {
        int[] counts = [5, 8, 9, 31, 32, 33, 129];
        for (var bitWidth = 0; bitWidth <= 33; bitWidth++)
        foreach (var count in counts)
        {
            var values = CreateValuesForBitWidth(bitWidth, count);
            var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 4096, 4096);
            try
            {
                DeltaBinaryPackedEncoding.WriteInt32(values, ref writer);
                var payload = new byte[writer.WrittenLength];
                writer.CopyTo(payload);
                if (!payload.AsSpan().SequenceEqual(EncodeInt32Reference(values)))
                    throw new InvalidOperationException(
                        $"Int32 writer bytes differ from the maximum-based reference for width {bitWidth} and count {count}.");
                var decoded = new int[values.Length];

                var consumed = DeltaBinaryPackedDecoder.ReadInt32(payload, decoded);

                if (!decoded.SequenceEqual(values))
                    throw new InvalidOperationException(
                        $"Span decode did not round-trip bit width {bitWidth} with {count} values.");
                if (consumed != payload.Length)
                    throw new InvalidOperationException(
                        $"Bit width {bitWidth} with {count} values consumed {consumed} bytes " +
                        $"instead of {payload.Length}.");
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    [Test]
    public void ReadInt64IntoSpanRoundTripsEveryValidPackedWidthAndPartialMiniBlock()
    {
        int[] counts = [2, 5, 31, 32, 33, 127, 128, 129, 257];
        for (var bitWidth = 0; bitWidth <= 64; bitWidth++)
        foreach (var count in counts)
        {
            var values = CreateInt64ValuesForBitWidth(bitWidth, count);
            var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 4096, 4096);
            try
            {
                DeltaBinaryPackedEncoding.WriteInt64(values, ref writer);
                var payload = new byte[writer.WrittenLength];
                writer.CopyTo(payload);
                if (!payload.AsSpan().SequenceEqual(EncodeInt64Reference(values)))
                    throw new InvalidOperationException(
                        $"Int64 writer bytes differ from the maximum-based reference for width {bitWidth} and count {count}.");
                var decoded = new long[values.Length];

                var consumed = DeltaBinaryPackedDecoder.ReadInt64(payload, decoded);

                if (!decoded.SequenceEqual(values))
                    throw new InvalidOperationException(
                        $"Int64 span decode did not round-trip bit width {bitWidth} with {count} values.");
                if (consumed != payload.Length)
                    throw new InvalidOperationException(
                        $"Int64 bit width {bitWidth} with {count} values consumed {consumed} bytes " +
                        $"instead of {payload.Length}.");
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    [Test]
    public void ReadInt64SpanRoundTripsMixedMiniBlockWidths()
    {
        int[][] widthPatterns =
        [
            [0, 1, 2, 4],
            [4, 3, 2, 1],
            [4, 5, 4, 4],
            [5, 6, 7, 8],
            [13, 4, 13, 5],
            [12, 13, 14, 13],
            [8, 9, 15, 16],
            [56, 57, 63, 64]
        ];
        foreach (var widths in widthPatterns)
        {
            var values = CreateInt64ValuesForMiniBlockWidths(257, widths);
            var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 4096, 4096);
            try
            {
                DeltaBinaryPackedEncoding.WriteInt64(values, ref writer);
                var payload = new byte[writer.WrittenLength];
                writer.CopyTo(payload);

                var decoded = new long[values.Length];
                DeltaBinaryPackedDecoder.ReadInt64(payload, decoded);

                if (!decoded.SequenceEqual(values))
                    throw new InvalidOperationException(
                        $"Int64 span decode did not round-trip widths {string.Join(", ", widths)}.");
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    [Test]
    public void ReadInt64RejectsTruncatedFullMiniBlocksOnFastUnpackWidths()
    {
        int[] bitWidths = [1, 3, 8, 9, 15, 16];
        foreach (var bitWidth in bitWidths)
        {
            var payload = CreateDeclaredWidthPayload(bitWidth, valueCount: 33);
            Array.Resize(ref payload, payload.Length - 1);

            try
            {
                DeltaBinaryPackedDecoder.ReadInt64(payload, new long[33]);
                throw new InvalidOperationException(
                    $"Expected truncated Int64 bit width {bitWidth} payload to be rejected.");
            }
            catch (CorruptParquetException)
            {
            }
        }
    }

    [Test]
    public void ReadInt64RejectsBitWidthAbove64BeforeReadingPackedData()
    {
        var payload = CreateDeclaredWidthPayload(bitWidth: 65, valueCount: 33);
        try
        {
            DeltaBinaryPackedDecoder.ReadInt64(payload, new long[33]);
            throw new InvalidOperationException("Expected Int64 bit width 65 to be rejected.");
        }
        catch (CorruptParquetException)
        {
        }
    }

    [Test]
    public void ReadInt32AcceptsDeclaredPackedWidthsZeroThrough32()
    {
        for (var bitWidth = 0; bitWidth <= 32; bitWidth++)
        {
            var payload = CreateDeclaredWidthPayload(bitWidth, valueCount: 33);
            var decoded = new int[33];

            var consumed = DeltaBinaryPackedDecoder.ReadInt32(payload, decoded);

            if (decoded.Any(static value => value != 0))
                throw new InvalidOperationException(
                    $"Declared bit width {bitWidth} did not decode its zero residuals.");
            if (consumed != payload.Length)
                throw new InvalidOperationException(
                    $"Declared bit width {bitWidth} consumed {consumed} bytes instead of {payload.Length}.");
        }
    }

    [Test]
    public void ReadInt32RejectsTruncatedFullMiniBlocksOnFastUnpackWidths()
    {
        int[] bitWidths = [1, 3, 8, 9, 15, 16];
        foreach (var bitWidth in bitWidths)
        {
            var payload = CreateDeclaredWidthPayload(bitWidth, valueCount: 33);
            Array.Resize(ref payload, payload.Length - 1);

            try
            {
                DeltaBinaryPackedDecoder.ReadInt32(payload, new int[33]);
                throw new InvalidOperationException(
                    $"Expected truncated bit width {bitWidth} payload to be rejected.");
            }
            catch (CorruptParquetException)
            {
            }
        }
    }

    [Test]
    public void ReadInt32RejectsBitWidthAbove64BeforeReadingPackedData()
    {
        var payload = CreateDeclaredWidthPayload(bitWidth: 65, valueCount: 33);
        try
        {
            DeltaBinaryPackedDecoder.ReadInt32(payload, new int[33]);
            throw new InvalidOperationException("Expected bit width 65 to be rejected.");
        }
        catch (CorruptParquetException)
        {
        }
    }

    /// <remarks>
    /// The format defines these additions as modular: "Subtractions in steps 1)
    /// and 3) may incur signed arithmetic overflow, and so will the
    /// corresponding additions when decoding. Based on the assumption of a 2's
    /// complement representation, this works OK." So a running sum leaving the
    /// Int32 range is not a corruption signal — it is how a delta from
    /// Int32.MaxValue to Int32.MinValue is spelled — and rejecting it made every
    /// Arrow-written INT32 delta column unreadable once its values spanned the
    /// type.
    /// </remarks>
    [Test]
    public async Task ReadInt32WrapsAnOverflowingSumInEveryVectorLaneAndTail()
    {
        int[] overflowIndexes = [0, 3, 4, 7, 8, 15, 16, 23, 24, 30, 31];
        foreach (var overflowIndex in overflowIndexes)
        {
            var payload = new List<byte>();
            WriteUnsignedVarIntReference(128, payload);
            WriteUnsignedVarIntReference(4, payload);
            WriteUnsignedVarIntReference(33, payload);
            WriteUnsignedVarIntReference(uint.MaxValue - 1, payload);

            var deltas = new long[128];
            deltas[overflowIndex] = 1;
            if (overflowIndex + 1 < 32)
                deltas[overflowIndex + 1] = -1;
            Array.Fill(deltas, -1, 32, deltas.Length - 32);
            WriteDeltaBlockReference(deltas, -1, payload);

            var destination = new int[33];
            DeltaBinaryPackedDecoder.ReadInt32(payload.ToArray(), destination);

            // The run sits at Int32.MaxValue, steps once past it — which wraps to
            // Int32.MinValue — and the matching -1  step brings it back.
            for (var i = 0; i < destination.Length; i++)
                await Assert.That(destination[i])
                    .IsEqualTo(i == overflowIndex + 1 ? int.MinValue : int.MaxValue);
        }
    }

    [Test]
    public async Task ReadInt32WrapsASumThatLeavesTheInt64Range()
    {
        var payload = new List<byte>();
        WriteUnsignedVarIntReference(128, payload);
        WriteUnsignedVarIntReference(4, payload);
        WriteUnsignedVarIntReference(5, payload);
        WriteUnsignedVarIntReference(0, payload);

        var deltas = new long[128];
        deltas[0] = long.MinValue;
        deltas[1] = long.MaxValue;
        deltas[2] = long.MinValue;
        deltas[3] = long.MaxValue;
        Array.Fill(deltas, long.MaxValue, 4, deltas.Length - 4);
        WriteDeltaBlockReference(deltas, long.MaxValue, payload);

        var destination = new int[5];
        DeltaBinaryPackedDecoder.ReadInt32(payload.ToArray(), destination);

        await Assert.That(destination).IsEquivalentTo(new[] { 0, 0, -1, -1, -2 });
    }

    [Test]
    public async Task ReadInt32WrapsAnOverflowingSumWithinAMiniBlock()
    {
        var payload = new List<byte>();
        WriteUnsignedVarIntReference(128, payload);
        WriteUnsignedVarIntReference(4, payload);
        WriteUnsignedVarIntReference(3, payload);
        WriteUnsignedVarIntReference(0, payload);

        var deltas = new long[128];
        deltas[0] = int.MinValue;
        deltas[1] = int.MinValue;
        Array.Fill(deltas, (long)int.MinValue, 2, deltas.Length - 2);
        WriteDeltaBlockReference(deltas, int.MinValue, payload);

        var destination = new int[3];
        DeltaBinaryPackedDecoder.ReadInt32(payload.ToArray(), destination);

        // 0 -> Int32.MinValue -> 0, which is what those two deltas mean under
        // two's complement and exactly what an encoder would emit for it.
        await Assert.That(destination).IsEquivalentTo(new[] { 0, int.MinValue, 0 });
    }

    /// <remarks>
    /// Arrow computes its deltas with wrapping 32-bit subtraction, so a column
    /// holding values from both ends of the type is ordinary output, not an edge
    /// case. Keep independent encoder coverage so a matching writer and reader
    /// mistake cannot hide an interoperability failure.
    /// </remarks>
    [Test]
    public async Task ReadsFullRangeInt32ValuesWrittenByAnotherImplementation()
    {
        var random = new Random(20260820);
        var values = new int[300];
        values[0] = int.MinValue;
        values[1] = int.MaxValue;
        values[2] = int.MinValue;
        for (var i = 3; i < values.Length; i++)
            values[i] = random.Next(int.MinValue, int.MaxValue);

        using var stream = new MemoryStream();
        using (var properties = new ParquetSharp.WriterPropertiesBuilder()
            .Compression(ParquetSharp.Compression.Uncompressed)
            .DisableDictionary()
            .Encoding(ParquetSharp.Encoding.DeltaBinaryPacked)
            .Build())
        using (var writer = new ParquetSharp.ParquetFileWriter(stream,
            [new ParquetSharp.Column<int>("value")], null, properties, null, leaveOpen: true))
        {
            using (var rowGroup = writer.AppendRowGroup())
            using (var column = rowGroup.NextColumn())
                column.LogicalWriter<int>().WriteBatch(values);
            writer.Close();
        }

        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(stream.ToArray(), writable: false));
        var read = new List<int>();
        foreach (var buffer in reader.RowGroups[0].Column<int>(reader.Schema.LeafColumns[0]))
            read.AddRange(buffer.Values.ToArray());

        await Assert.That(read).IsEquivalentTo(values);
    }

    static long[] CreatePackedValues(int bitWidth)
    {
        var values = new long[32];
        var mask = bitWidth switch
        {
            0 => 0UL,
            64 => ulong.MaxValue,
            _ => (1UL << bitWidth) - 1
        };
        for (var i = 0; i < values.Length; i++)
        {
            var mixed = unchecked((ulong)i * 0x9E3779B97F4A7C15UL);
            values[i] = unchecked((long)(mixed & mask));
        }

        return values;
    }

    static long[] CreateInt64ValuesForBitWidth(int bitWidth, int count)
    {
        var values = new long[count];
        for (var i = 1; i < values.Length; i++)
        {
            long delta;
            if (bitWidth == 0)
            {
                delta = 7;
            }
            else if (bitWidth == 64)
            {
                delta = (i & 1) != 0 ? long.MinValue : long.MaxValue;
            }
            else
            {
                const long minDelta = -8;
                var highResidual = 1UL << (bitWidth - 1);
                delta = (i & 1) != 0 ? minDelta : unchecked(minDelta + (long)highResidual);
            }

            values[i] = unchecked(values[i - 1] + delta);
        }

        return values;
    }

    static int[] CreateInt32ValuesForMiniBlockWidths(int count, ReadOnlySpan<int> widths)
    {
        var values = new int[count];
        for (var i = 1; i < values.Length; i++)
        {
            var miniBlock = ((i - 1) / 32) & 3;
            var width = widths[miniBlock];
            var miniBlockOffset = (i - 1) & 31;
            var residual = miniBlockOffset == 1 && width > 0 ? 1 << (width - 1) : 0;
            var delta = -9 + residual;
            values[i] = checked(values[i - 1] + delta);
        }

        return values;
    }

    static long[] CreateInt64ValuesForMiniBlockWidths(int count, ReadOnlySpan<int> widths)
    {
        var values = new long[count];
        for (var i = 1; i < values.Length; i++)
        {
            var miniBlock = ((i - 1) / 32) & 3;
            var width = widths[miniBlock];
            var miniBlockOffset = (i - 1) & 31;
            var residual = miniBlockOffset switch
            {
                0 => 0UL,
                1 when width == 64 => 1UL << 63,
                1 when width > 0 => 1UL << (width - 1),
                _ => 0UL
            };
            var delta = unchecked(-9L + (long)residual);
            values[i] = unchecked(values[i - 1] + delta);
        }

        return values;
    }

    static byte[] CreateDeclaredWidthPayload(int bitWidth, int valueCount)
    {
        var payload = new List<byte>();
        WriteUnsignedVarIntReference(128, payload);
        WriteUnsignedVarIntReference(4, payload);
        WriteUnsignedVarIntReference((ulong)valueCount, payload);
        WriteUnsignedVarIntReference(0, payload);
        WriteUnsignedVarIntReference(0, payload);
        payload.Add(checked((byte)bitWidth));
        payload.Add(0);
        payload.Add(0);
        payload.Add(0);
        payload.AddRange(new byte[checked(bitWidth * 4)]);
        return payload.ToArray();
    }

    static int[] CreateDecodeValues(int count, int distribution)
    {
        var values = new int[count];
        switch (distribution)
        {
            case 0:
                for (var i = 0; i < values.Length; i++)
                    values[i] = i * 3;
                break;
            case 1:
                for (var i = 1; i < values.Length; i++)
                    values[i] = values[i - 1] + (i % 7 == 0 ? -3 : 4);
                break;
            default:
                new Random(42 + count).NextBytes(
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()));
                break;
        }
        return values;
    }

    static int[] CreateValuesForBitWidth(int bitWidth, int count)
    {
        var values = new int[count];
        if (bitWidth == 0)
        {
            for (var i = 1; i < values.Length; i++)
                values[i] = values[i - 1] + 3;
            return values;
        }

        if (bitWidth <= 31)
        {
            var lowDelta = -(1L << (bitWidth - 1));
            var highDelta = (1L << (bitWidth - 1)) - 1;
            for (var i = 1; i < values.Length; i++)
                values[i] = checked((int)(values[i - 1] + (i % 2 == 0 ? highDelta : lowDelta)));
            return values;
        }

        if (bitWidth == 32)
        {
            values[0] = int.MaxValue;
            for (var i = 1; i < values.Length; i++)
                values[i] = checked((int)(values[i - 1] +
                    (i % 2 == 0 ? (long)int.MaxValue : int.MinValue)));
            return values;
        }

        for (var i = 0; i < values.Length; i++)
            values[i] = i % 2 == 0 ? int.MinValue : int.MaxValue;
        return values;
    }

    static void AssertEncodedBytes(ReadOnlySpan<int> values, byte[] expected, uint chunkSize,
        bool requireMultipleSegments = false)
    {
        var writer = new BufferWriter(DefaultParquetBufferPool.Shared, chunkSize, chunkSize);
        try
        {
            DeltaBinaryPackedEncoding.WriteInt32(values, ref writer);
            AssertEncodedBytes(ref writer, expected, requireMultipleSegments);
        }
        finally
        {
            writer.Dispose();
        }
    }

    static void AssertEncodedBytes(ReadOnlySpan<long> values, byte[] expected, uint chunkSize)
    {
        var writer = new BufferWriter(DefaultParquetBufferPool.Shared, chunkSize, chunkSize);
        try
        {
            DeltaBinaryPackedEncoding.WriteInt64(values, ref writer);
            AssertEncodedBytes(ref writer, expected, requireMultipleSegments: false);
        }
        finally
        {
            writer.Dispose();
        }
    }

    static void AssertEncodedBytes(ref BufferWriter writer, byte[] expected, bool requireMultipleSegments)
    {
        var actual = new byte[writer.WrittenLength];
        writer.CopyTo(actual);
        if (!actual.SequenceEqual(expected))
            throw new InvalidOperationException(
                $"Expected {Convert.ToHexString(expected)}, got {Convert.ToHexString(actual)}.");
        if (requireMultipleSegments && writer.TryGetSingleWrittenSpan(out _))
            throw new InvalidOperationException("Expected the encoded payload to span multiple writer segments.");
    }

    static byte[] EncodeInt32Reference(ReadOnlySpan<int> values)
    {
        var output = new List<byte>();
        WriteUnsignedVarIntReference(128, output);
        WriteUnsignedVarIntReference(4, output);
        WriteUnsignedVarIntReference((ulong)values.Length, output);

        if (values.Length == 0)
        {
            WriteUnsignedVarIntReference(0, output);
            return output.ToArray();
        }

        WriteUnsignedVarIntReference((uint)((values[0] << 1) ^ (values[0] >> 31)), output);
        if (values.Length == 1)
            return output.ToArray();

        var deltas = new long[128];
        var previous = values[0];
        var index = 1;
        while (index < values.Length)
        {
            var count = Math.Min(deltas.Length, values.Length - index);
            var minDelta = long.MaxValue;
            for (var i = 0; i < count; i++)
            {
                var current = values[index + i];
                var delta = unchecked(current - previous);
                previous = current;
                deltas[i] = delta;
                minDelta = Math.Min(minDelta, delta);
            }

            Array.Fill(deltas, minDelta, count, deltas.Length - count);
            WriteDeltaBlockReference(deltas, minDelta, output);
            index += count;
        }

        return output.ToArray();
    }

    static byte[] EncodeInt64Reference(ReadOnlySpan<long> values)
    {
        var output = new List<byte>();
        WriteUnsignedVarIntReference(128, output);
        WriteUnsignedVarIntReference(4, output);
        WriteUnsignedVarIntReference((ulong)values.Length, output);

        if (values.Length == 0)
        {
            WriteUnsignedVarIntReference(0, output);
            return output.ToArray();
        }

        WriteUnsignedVarIntReference((ulong)((values[0] << 1) ^ (values[0] >> 63)), output);
        if (values.Length == 1)
            return output.ToArray();

        var deltas = new long[128];
        var previous = values[0];
        var index = 1;
        while (index < values.Length)
        {
            var count = Math.Min(deltas.Length, values.Length - index);
            var minDelta = long.MaxValue;
            for (var i = 0; i < count; i++)
            {
                var current = values[index + i];
                var delta = current - previous;
                previous = current;
                deltas[i] = delta;
                minDelta = Math.Min(minDelta, delta);
            }

            Array.Fill(deltas, minDelta, count, deltas.Length - count);
            WriteDeltaBlockReference(deltas, minDelta, output);
            index += count;
        }

        return output.ToArray();
    }

    static void WriteDeltaBlockReference(long[] deltas, long minDelta, List<byte> output, int valueCount = 128)
    {
        WriteUnsignedVarIntReference((ulong)((minDelta << 1) ^ (minDelta >> 63)), output);

        var bitWidths = new byte[4];
        for (var block = 0; block < bitWidths.Length; block++)
        {
            var start = block * 32;
            ulong max = 0;
            for (var i = 0; i < 32; i++)
            {
                var normalized = (ulong)(deltas[start + i] - minDelta);
                deltas[start + i] = (long)normalized;
                max = Math.Max(max, normalized);
            }

            bitWidths[block] = (byte)(64 - System.Numerics.BitOperations.LeadingZeroCount(max));
            output.Add(bitWidths[block]);
        }

        // The final used mini-block is padded, but unused mini-blocks have no payload.
        for (var block = 0; block < (valueCount + 31) / 32; block++)
            output.AddRange(PackReference(deltas.AsSpan(block * 32, 32), bitWidths[block]));
    }

    static void WriteUnsignedVarIntReference(ulong value, List<byte> output)
    {
        while (value >= 0x80)
        {
            output.Add((byte)(value | 0x80));
            value >>= 7;
        }

        output.Add((byte)value);
    }

    static byte[] PackReference(ReadOnlySpan<long> values, int bitWidth)
    {
        var destination = new byte[checked((values.Length * bitWidth + 7) >> 3)];
        var mask = bitWidth switch
        {
            0 => 0UL,
            64 => ulong.MaxValue,
            _ => (1UL << bitWidth) - 1
        };
        var bitOffset = 0;
        for (var i = 0; i < values.Length; i++)
        {
            var value = unchecked((ulong)values[i]) & mask;
            for (var bit = 0; bit < bitWidth; bit++)
                if (((value >> bit) & 1) != 0)
                    destination[(bitOffset + bit) >> 3] |= (byte)(1 << ((bitOffset + bit) & 7));
            bitOffset += bitWidth;
        }

        return destination;
    }
}

using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using Plank.Schema;
using Plank.Writing;
using Plank.Writing.Encoding;

namespace Plank.Tests.Writer;

internal sealed class PlainEncodingTests
{
    delegate void WriteExpected<T>(Span<byte> destination, T[] values);

    [Test]
    public void BooleansMatchParquetBitOrderAcrossVectorAndTailBoundaries()
    {
        int[] lengths = [0, 1, 7, 8, 15, 16, 31, 32, 63, 64, 65, 127, 128, 129, 4_096, 4_101];
        foreach (var length in lengths)
        {
            var values = new bool[length];
            for (var i = 0; i < values.Length; i++)
                values[i] = ((i * 17 + 3) % 11) < 5;

            var actual = Encode(new Column("value", ParquetPhysicalType.Boolean), values);
            var expected = PackBooleans(values);
            if (!actual.SequenceEqual(expected))
                throw new InvalidOperationException($"Plain boolean bytes differ at length {length}.");
        }
    }

    [Test]
    public void FixedWidthNumericValuesUseLittleEndianParquetBytes()
    {
        AssertEncoding(ParquetPhysicalType.Int32,
            new[] { int.MinValue, -1, 0, 0x01234567, int.MaxValue },
            WriteInt32Values);
        AssertEncoding(ParquetPhysicalType.Int32,
            new[] { 0u, 1u, 0x89ABCDEFu, uint.MaxValue },
            WriteUInt32Values);
        AssertEncoding(ParquetPhysicalType.Int32,
            new byte[] { 0, 1, 127, 128, byte.MaxValue },
            WriteByteAsInt32Values);
        AssertEncoding(ParquetPhysicalType.Int32,
            new ushort[] { 0, 1, 255, 256, ushort.MaxValue },
            WriteUInt16AsInt32Values);
        AssertEncoding(ParquetPhysicalType.Int64,
            new[] { long.MinValue, -1, 0, 0x0123456789ABCDEFL, long.MaxValue },
            WriteInt64Values);
        AssertEncoding(ParquetPhysicalType.Int64,
            new[] { 0UL, 1UL, 0x89ABCDEF01234567UL, ulong.MaxValue },
            WriteUInt64Values);
        AssertEncoding(ParquetPhysicalType.Float,
            new[] { float.NegativeInfinity, -0.0f, 1.25f, float.PositiveInfinity,
                BitConverter.Int32BitsToSingle(unchecked((int)0x7FC01234)) },
            WriteFloatValues);
        AssertEncoding(ParquetPhysicalType.Double,
            new[] { double.NegativeInfinity, -0.0, 1.25, double.PositiveInfinity,
                BitConverter.Int64BitsToDouble(unchecked((long)0x7FF8000000001234)) },
            WriteDoubleValues);
    }

    [Test]
    public void WidenedInt32ValuesMatchReferenceAcrossVectorBoundaries()
    {
        int[] lengths = [0, 1, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 129, 4_096];
        foreach (var length in lengths)
        {
            var byteValues = new byte[length];
            var ushortValues = new ushort[length];
            for (var i = 0; i < length; i++)
            {
                byteValues[i] = unchecked((byte)(i * 197 + 31));
                ushortValues[i] = unchecked((ushort)(i * 51_379 + 9_973));
            }

            AssertEncoding(ParquetPhysicalType.Int32, byteValues, WriteByteAsInt32Values);
            AssertEncoding(ParquetPhysicalType.Int32, ushortValues, WriteUInt16AsInt32Values);
        }
    }

    [Test]
    public void WidenedUInt16ValuesPreserveDestinationBoundsAcrossEveryVectorAlignment()
    {
        int[] lengths = [.. Enumerable.Range(0, 34), 63, 64, 65, 127, 128, 129, 4_095, 4_096, 4_097];
        var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 32 * 1024, 32 * 1024);
        try
        {
            foreach (var length in lengths)
            {
                var ushortOffsets = length <= 33 ? Vector128<ushort>.Count : 4;
                for (var sourceOffset = 0; sourceOffset < ushortOffsets; sourceOffset++)
                {
                    var source = new ushort[sourceOffset + length + 3];
                    for (var i = 0; i < source.Length; i++)
                        source[i] = unchecked((ushort)(i * 51_379 + 9_973));
                    AssertWidenedUInt16EncodingPreservesBounds(source.AsSpan(sourceOffset, length), ref writer);
                }
            }
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Test]
    public void AllPresentNullableInt32ValuesPreservePayloadStatisticsAndCanariesAcrossVectorBoundaries()
    {
        int[] lengths = [0, 1, 2, 3, 4, 5, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 129,
            255, 256, 257];
        foreach (var sourceOffset in Enumerable.Range(0, 8))
        foreach (var destinationOffset in Enumerable.Range(0, 16))
        foreach (var length in lengths)
        {
            var storage = new int?[sourceOffset + length + 8];
            for (var i = 0; i < storage.Length; i++)
                storage[i] = i switch
                {
                    0 => int.MinValue,
                    1 => int.MaxValue,
                    2 => -1,
                    3 => 1,
                    _ => unchecked(i * 7919 + int.MinValue)
                };
            var values = storage.AsSpan(sourceOffset, length);

            const byte canary = 0xA5;
            var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 4_096, 4_096);
            try
            {
                var writable = writer.GetSpan(4_096);
                writable.Fill(canary);
                writer.Advance(destinationOffset);

                var statistics = PlainEncoding.WriteAllPresentOptionalInt32PageWithStatistics(values, ref writer);
                var expectedLength = checked(destinationOffset + length * sizeof(int));
                if (writer.WrittenLength != expectedLength)
                    throw new InvalidOperationException(
                        $"Nullable Int32 writer length differs at source offset {sourceOffset}, destination offset "
                        + $"{destinationOffset}, length {length}: expected {expectedLength}, got {writer.WrittenLength}.");

                for (var i = 0; i < destinationOffset; i++)
                    if (writable[i] != canary)
                        throw new InvalidOperationException("Nullable Int32 writer changed the prefix canary.");
                for (var i = 0; i < length; i++)
                {
                    var actual = BinaryPrimitives.ReadInt32LittleEndian(
                        writable.Slice(destinationOffset + i * sizeof(int), sizeof(int)));
                    if (actual != values[i])
                        throw new InvalidOperationException(
                            $"Nullable Int32 payload differs at row {i}, source offset {sourceOffset}, "
                            + $"destination offset {destinationOffset}, length {length}.");
                }
                for (var i = expectedLength; i < expectedLength + 32; i++)
                    if (writable[i] != canary)
                        throw new InvalidOperationException("Nullable Int32 writer changed the suffix canary.");

                if (!statistics.HasStatistics || statistics.NullCount != 0)
                    throw new InvalidOperationException("Nullable Int32 writer returned invalid statistics metadata.");
                if (length > 0)
                {
                    var expectedMin = values[0]!.Value;
                    var expectedMax = expectedMin;
                    for (var i = 1; i < values.Length; i++)
                    {
                        expectedMin = Math.Min(expectedMin, values[i]!.Value);
                        expectedMax = Math.Max(expectedMax, values[i]!.Value);
                    }
                    if (statistics.ValueKind != ColumnStatistics.ColumnStatisticsValueKind.Int32
                        || statistics.MinBits != expectedMin || statistics.MaxBits != expectedMax)
                        throw new InvalidOperationException(
                            $"Nullable Int32 statistics differ at source offset {sourceOffset}, destination offset "
                            + $"{destinationOffset}, length {length}.");
                }
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    [Test]
    public void AllPresentNullableDoubleValuesPreserveBitsAndStatisticsAcrossVectorBoundaries()
    {
        int[] lengths = [1, 2, 3, 4, 7, 8, 31, 32, 33, 63, 64, 65, 127];
        foreach (var sourceOffset in Enumerable.Range(0, 4))
        foreach (var destinationOffset in Enumerable.Range(0, 4))
        foreach (var length in lengths)
        {
            var storage = new double?[sourceOffset + length + 4];
            for (var i = 0; i < storage.Length; i++)
                storage[i] = i switch
                {
                    0 => double.MinValue,
                    1 => -0.0d,
                    2 => 1.25d,
                    _ => unchecked((i * 7919 - 31) / 17d)
                };
            var values = storage.AsSpan(sourceOffset, length);

            const byte canary = 0xA5;
            var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 4_096, 4_096);
            try
            {
                var writable = writer.GetSpan(4_096);
                writable.Fill(canary);
                writer.Advance(destinationOffset);

                var statistics = PlainEncoding.WriteAllPresentOptionalDoublePageWithStatistics(values, ref writer);
                var expectedLength = checked(destinationOffset + length * sizeof(double));
                if (writer.WrittenLength != expectedLength)
                    throw new InvalidOperationException("Nullable Double writer produced an unexpected length.");

                for (var i = 0; i < length; i++)
                {
                    var actual = BinaryPrimitives.ReadInt64LittleEndian(
                        writable.Slice(destinationOffset + i * sizeof(double), sizeof(double)));
                    if (actual != BitConverter.DoubleToInt64Bits(values[i]!.Value))
                        throw new InvalidOperationException($"Nullable Double payload differs at row {i}.");
                }

                for (var i = expectedLength; i < expectedLength + 32; i++)
                    if (writable[i] != canary)
                        throw new InvalidOperationException("Nullable Double writer changed the suffix canary.");

                var expectedMin = values[0]!.Value;
                var expectedMax = expectedMin;
                for (var i = 1; i < values.Length; i++)
                {
                    if (values[i]!.Value < expectedMin)
                        expectedMin = values[i]!.Value;
                    if (values[i]!.Value > expectedMax)
                        expectedMax = values[i]!.Value;
                }
                if (expectedMin == 0)
                    expectedMin = -0.0d;
                if (expectedMax == 0)
                    expectedMax = +0.0d;
                if (!statistics.HasStatistics || statistics.NullCount != 0
                    || statistics.ValueKind != ColumnStatistics.ColumnStatisticsValueKind.Double
                    || statistics.MinBits != BitConverter.DoubleToInt64Bits(expectedMin)
                    || statistics.MaxBits != BitConverter.DoubleToInt64Bits(expectedMax))
                    throw new InvalidOperationException("Nullable Double writer returned invalid statistics metadata.");
            }
            finally
            {
                writer.Dispose();
            }
        }
    }

    [Test]
    public void BinaryAndOptionalBinaryValuesMatchLengthPrefixedParquetBytes()
    {
        byte[][] required = [[], [0x11], [0x22, 0x33, 0x44], Enumerable.Range(0, 129).Select(static i => (byte)i).ToArray()];
        byte[][] optional = [null!, required[0], required[1], null!, required[2], required[3]];
        ReadOnlyMemory<byte>[] requiredMemory = required.Select(static value => (ReadOnlyMemory<byte>)value).ToArray();
        ReadOnlyMemory<byte>?[] optionalMemory = optional
            .Select(static value => value is null ? (ReadOnlyMemory<byte>?)null : value)
            .ToArray();

        var column = new Column("value", ParquetPhysicalType.ByteArray);
        AssertEqual(EncodeLengthPrefixed(required), Encode(column, required));
        AssertEqual(EncodeLengthPrefixed(required), Encode(column, requiredMemory));
        var expectedOptional = EncodeLengthPrefixed(optional.Where(static value => value is not null)!);
        AssertEqual(expectedOptional, EncodeOptionalByteArrays(column, optional));
        AssertEqual(expectedOptional, EncodeOptionalByteArrays(column, optional, expectedOptional.Length));
        AssertEqual(EncodeLengthPrefixed(optional.Where(static value => value is not null)!),
            EncodeOptionalMemory(column, optionalMemory));
    }

    [Test]
    public void OptionalSingleByteArrayFastPathMatchesLengthPrefixedParquetBytes()
    {
        byte[][] values = [null!, [0x11], null!, [0x22], [0x33], null!, [0x44]];
        var expected = EncodeLengthPrefixed(values.Where(static value => value is not null)!);
        var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 128 * 1024, 128 * 1024);
        try
        {
            PlainEncoding.WriteOptionalSingleByteArrayPayloads(values, 4, ref writer);
            AssertEqual(expected, CopyWritten(ref writer));
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Test]
    public void OptionalSingleByteMemoryFastPathMatchesLengthPrefixedParquetBytes()
    {
        byte[][] source = [null!, [0x11], null!, [0x22], [0x33], null!, [0x44]];
        ReadOnlyMemory<byte>?[] values = source
            .Select(static value => value is null ? (ReadOnlyMemory<byte>?)null : value)
            .ToArray();
        var expected = EncodeLengthPrefixed(source.Where(static value => value is not null)!);
        var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 128 * 1024, 128 * 1024);
        try
        {
            PlainEncoding.WriteOptionalSingleByteMemoryPayloads(values, 4, ref writer);
            AssertEqual(expected, CopyWritten(ref writer));
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Test]
    public void FixedLengthInt96AndGuidValuesMatchCanonicalParquetBytes()
    {
        var first = Enumerable.Range(0, 16).Select(static i => (byte)i).ToArray();
        var second = Enumerable.Range(16, 16).Select(static i => (byte)i).ToArray();
        byte[][] fixedValues = [first, second];
        byte[][] optionalFixedValues = [null!, first, null!, second];
        var fixedColumn = new Column("value", ParquetPhysicalType.FixedLenByteArray,
            new ColumnOptions(typeLength: 16));

        AssertEqual(first.Concat(second), Encode(fixedColumn, fixedValues));
        AssertEqual(first.Concat(second), EncodeOptionalByteArrays(fixedColumn, optionalFixedValues));
        AssertEqual(first.Concat(second), EncodeOptionalByteArrays(fixedColumn, optionalFixedValues, 32));

        var int96First = first[..12];
        var int96Second = second[..12];
        var int96Column = new Column("value", ParquetPhysicalType.Int96);
        AssertEqual(int96First.Concat(int96Second), Encode(int96Column, new[] { int96First, int96Second }));
        AssertEqual(int96First.Concat(int96Second),
            EncodeOptionalByteArrays(int96Column, new byte[][] { null!, int96First, int96Second, null! }));

        AssertEqual(int96First.Concat(int96Second),
            EncodeOptionalByteArrays(int96Column, new byte[][] { null!, int96First, int96Second, null! }, 24));

        Guid[] guids =
        [
            Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"),
            Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100")
        ];
        var expectedGuids = Convert.FromHexString(
            "00112233445566778899AABBCCDDEEFF" +
            "FFEEDDCCBBAA99887766554433221100");
        AssertEqual(expectedGuids, Encode(fixedColumn, guids));
    }

    [Test]
    public void EmptyValuesDoNotRequireAnInitializedWriter()
    {
        var writer = default(BufferWriter);
        PlainEncoding.WriteValues(new Column("value", ParquetPhysicalType.Boolean), ReadOnlySpan<bool>.Empty,
            ref writer);
        PlainEncoding.WriteValues(new Column("value", ParquetPhysicalType.Int32), ReadOnlySpan<int>.Empty,
            ref writer);
        PlainEncoding.WriteValues(new Column("value", ParquetPhysicalType.ByteArray), ReadOnlySpan<byte[]>.Empty,
            ref writer);
        PlainEncoding.WriteValues(new Column("value", ParquetPhysicalType.FixedLenByteArray,
            new ColumnOptions(typeLength: 16)), ReadOnlySpan<byte[]>.Empty, ref writer);

        if (writer.WrittenLength != 0)
            throw new InvalidOperationException("Empty plain values unexpectedly wrote output.");
    }

    static byte[] Encode<T>(Column column, ReadOnlySpan<T> values)
        where T : notnull
    {
        var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 128 * 1024, 128 * 1024);
        try
        {
            PlainEncoding.WriteValues(column, values, ref writer);
            return CopyWritten(ref writer);
        }
        finally
        {
            writer.Dispose();
        }
    }

    static byte[] EncodeOptionalByteArrays(Column column, ReadOnlySpan<byte[]> values, int knownPayloadBytes = -1)
    {
        var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 128 * 1024, 128 * 1024);
        try
        {
            PlainEncoding.WriteOptionalValues<byte[], OptionalByteArrayRow>(column, values, knownPayloadBytes,
                ref writer);
            return CopyWritten(ref writer);
        }
        finally
        {
            writer.Dispose();
        }
    }

    static byte[] EncodeOptionalMemory(Column column, ReadOnlySpan<ReadOnlyMemory<byte>?> values)
    {
        var writer = new BufferWriter(DefaultParquetBufferPool.Shared, 128 * 1024, 128 * 1024);
        try
        {
            PlainEncoding.WriteOptionalValues<ReadOnlyMemory<byte>?, OptionalMemoryRow>(column, values, -1, ref writer);
            return CopyWritten(ref writer);
        }
        finally
        {
            writer.Dispose();
        }
    }

    static byte[] CopyWritten(ref BufferWriter writer)
    {
        var result = new byte[writer.WrittenLength];
        writer.CopyTo(result);
        return result;
    }

    static void AssertWidenedUInt16EncodingPreservesBounds(ReadOnlySpan<ushort> values, ref BufferWriter writer)
    {
        const int prefixLength = 13;
        const int suffixLength = 64;
        const byte unwrittenSentinel = 0xCD;
        var byteCount = checked(values.Length * sizeof(int));

        writer.Reset();
        writer.GetSpan(prefixLength + byteCount + suffixLength)
            [..(prefixLength + byteCount + suffixLength)].Fill(unwrittenSentinel);
        writer.Write(Enumerable.Repeat((byte)0xA5, prefixLength).ToArray());
        PlainEncoding.WriteValues(new Column("value", ParquetPhysicalType.Int32), values, ref writer);

        if (writer.WrittenLength != prefixLength + byteCount)
            throw new InvalidOperationException(
                $"Widened UInt16 length {values.Length} wrote {writer.WrittenLength - prefixLength} bytes, "
                + $"expected {byteCount}.");

        var actual = new byte[writer.WrittenLength];
        writer.CopyTo(actual);
        if (!actual.AsSpan(0, prefixLength).SequenceEqual(Enumerable.Repeat((byte)0xA5, prefixLength).ToArray()))
            throw new InvalidOperationException(
                $"Widened UInt16 length {values.Length} overwrote the destination prefix.");

        var expected = new byte[byteCount];
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(i * sizeof(int)), values[i]);
        if (!actual.AsSpan(prefixLength).SequenceEqual(expected))
            throw new InvalidOperationException(
                $"Widened UInt16 bytes differ at length {values.Length}.");

        if (!writer.GetSpan(suffixLength)[..suffixLength].SequenceEqual(
                Enumerable.Repeat(unwrittenSentinel, suffixLength).ToArray()))
            throw new InvalidOperationException(
                $"Widened UInt16 length {values.Length} overwrote the destination suffix.");
    }

    static byte[] PackBooleans(ReadOnlySpan<bool> values)
    {
        var result = new byte[(values.Length + 7) / 8];
        for (var i = 0; i < values.Length; i++)
            if (values[i])
                result[i >> 3] |= (byte)(1 << (i & 7));
        return result;
    }

    static byte[] EncodeLengthPrefixed(IEnumerable<byte[]> values)
    {
        using var stream = new MemoryStream();
        Span<byte> lengthBytes = stackalloc byte[sizeof(int)];
        foreach (var value in values)
        {
            BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, value.Length);
            stream.Write(lengthBytes);
            stream.Write(value);
        }
        return stream.ToArray();
    }

    static void AssertEncoding<T>(ParquetPhysicalType physicalType, T[] values,
        WriteExpected<T> writeExpected)
        where T : notnull
    {
        var actual = Encode(new Column("value", physicalType), values);
        var expected = new byte[actual.Length];
        writeExpected(expected, values);
        AssertEqual(expected, actual);
    }

    static void WriteInt32Values(Span<byte> destination, int[] values)
    {
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(destination[(i * sizeof(int))..], values[i]);
    }

    static void WriteUInt32Values(Span<byte> destination, uint[] values)
    {
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(destination[(i * sizeof(uint))..], values[i]);
    }

    static void WriteByteAsInt32Values(Span<byte> destination, byte[] values)
    {
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(destination[(i * sizeof(int))..], values[i]);
    }

    static void WriteUInt16AsInt32Values(Span<byte> destination, ushort[] values)
    {
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(destination[(i * sizeof(int))..], values[i]);
    }

    static void WriteInt64Values(Span<byte> destination, long[] values)
    {
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt64LittleEndian(destination[(i * sizeof(long))..], values[i]);
    }

    static void WriteUInt64Values(Span<byte> destination, ulong[] values)
    {
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(destination[(i * sizeof(ulong))..], values[i]);
    }

    static void WriteFloatValues(Span<byte> destination, float[] values)
    {
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(destination[(i * sizeof(float))..],
                BitConverter.SingleToInt32Bits(values[i]));
    }

    static void WriteDoubleValues(Span<byte> destination, double[] values)
    {
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt64LittleEndian(destination[(i * sizeof(double))..],
                BitConverter.DoubleToInt64Bits(values[i]));
    }

    static void AssertEqual(IEnumerable<byte> expected, byte[] actual)
    {
        var expectedArray = expected as byte[] ?? expected.ToArray();
        if (!actual.SequenceEqual(expectedArray))
            throw new InvalidOperationException(
                $"Expected {Convert.ToHexString(expectedArray)}, got {Convert.ToHexString(actual)}.");
    }
}

using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Reading.Logical.Internal;

namespace Plank.Tests.Reading;

internal sealed class DeltaInt32FirstValueTests
{
    // Required INT32, five rows, DataPage V1. The first value is a six-byte zigzag VLQ.
    const string Sample = "UEFSMRUAFZwCFZwCLBUKFQoVBhUGHBgE////fxgE/////xYAKAT///9/GAT/////EREAAACAAQQF9f7///8PIAAAAAEAAID+//9/AAAAAEHiAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAGRECGRgE/////xkYBP///38VABkWAAAZHBYIFf4CFgAAABUCGSxIBnNjaGVtYRUCABUCJQAYAWMAFgoZHBkcJgAcFQIZFQoZGAFjFQAWChb+Ahb+AiYIPBgE////fxgE/////xYAKAT///9/GAT/////EREAABa0AxUWFoYDFS4AFv4CFgomCBb+AgA5HBwAAABwAAAAUEFSMQ==";

    static readonly int[] _expectedSampleValues = [69, 85, 101, 117, 133];

    [Test]
    public async Task DecodesEmbeddedSixByteFirstValueSample()
    {
        var values = Read(Convert.FromBase64String(Sample), 0);
        await Assert.That(values).IsEquivalentTo(_expectedSampleValues);
    }

    [Test]
    public void FirstValueWraps64BitZigZagThroughPublicReaders()
    {
        foreach (var kind in Enumerable.Range(0, 3))
        foreach (var first in new[] { int.MinValue, int.MaxValue })
        {
            var file = MakeFile(kind, first);
            var values = Read(file, kind);
            if (!values.SequenceEqual(Enumerable.Repeat(first, 5)))
                throw new InvalidOperationException($"Incorrect extreme values for reader {kind}: {first}.");

            // Both extremes have a five-byte first value. Replace it in place, leaving
            // page sizes and metadata unchanged. The following minimum delta is zero.
            byte[] marker = first == int.MinValue ? [0xff, 0xff, 0xff, 0xff, 0x0f] : [0xfe, 0xff, 0xff, 0xff, 0x0f];
            var offset = file.AsSpan().IndexOf(marker);
            if (offset < 0 || file[offset + 5] != 0)
                throw new InvalidOperationException("Expected delta payload not found.");

            var widened = (byte[])file.Clone();
            widened[offset + 4] = 0x10; // five bytes, encoded unsigned value > uint.MaxValue (33 bits)
            var raw = (0x10UL << 28) | (first == int.MinValue ? 0x0fff_ffffUL : 0x0fff_fffeUL);
            var expectedWrapped = unchecked((int)((long)(raw >> 1) ^ -((long)raw & 1L)));
            var wrappedValues = Read(widened, kind);
            if (!wrappedValues.SequenceEqual(Enumerable.Repeat(expectedWrapped, 5)))
                throw new InvalidOperationException($"Incorrect wrapped first value for reader {kind}: {first}.");

            var sixBytes = (byte[])file.Clone();
            sixBytes[offset + 4] = 0x8f; // consumes the zero minimum delta as byte six, truncating the block
            Assert.Throws<CorruptParquetException>(() => Read(sixBytes, kind));
        }
    }

    [Test]
    public void AllInt32DecoderPathsWrap64BitFirstValueAndRejectOver64Bits()
    {
        foreach (var (first, expectedRaw) in new (byte[], ulong)[]
        {
            ([0x80, 0x80, 0x80, 0x80, 0x10], 1UL << 32),
            ([0x80, 0xf8, 0x82, 0xad, 0x16], 6_000_000_000UL),
            ([0x80, 0x80, 0x80, 0x80, 0x80, 0], 0UL),
            ([0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x01], ulong.MaxValue)
        })
        {
            var expected = unchecked((int)((long)(expectedRaw >> 1) ^ -((long)expectedRaw & 1L)));
            byte[] payload = [0x80, 1, 4, 1, .. first];

            var array = DeltaBinaryPackedDecoder.ReadInt32(payload);
            var span = new int[1];
            DeltaBinaryPackedDecoder.ReadInt32(payload, span);
            var nullable = new int?[1];
            DeltaBinaryPackedDecoderTests.ReadNullableInt32Batched(payload, nullable, true);
            var narrow = new byte[1];
            DeltaBinaryPackedDecoder.ReadNarrowInt32(payload, narrow);
            var batch = DeltaBinaryPackedDecoder.StartBatch(payload, 1, isInt64: false);
            var batchValues = new int[1];
            DeltaBinaryPackedDecoder.ReadInt32Batch(payload, batchValues, ref batch);
            var encodedLength = DeltaBinaryPackedDecoder.GetEncodedLength(payload, 1);

            if (array.Length != 1 || array[0] != expected ||
                span[0] != expected ||
                nullable[0] != expected ||
                narrow[0] != unchecked((byte)expected) ||
                batchValues[0] != expected ||
                encodedLength != payload.Length)
                throw new InvalidOperationException("Incorrect 64-bit zigzag INT32 first-value decoding.");

            payload[3] = 0; // zero-value streams still consume the first-value field
            if (DeltaBinaryPackedDecoder.ReadInt32(payload).Length != 0 ||
                DeltaBinaryPackedDecoder.ReadInt32(payload, Span<int>.Empty) != payload.Length ||
                DeltaBinaryPackedDecoder.ReadNarrowInt32<byte>(payload, Span<byte>.Empty) != payload.Length ||
                DeltaBinaryPackedDecoder.StartBatch(payload, 0, isInt64: false).Offset != payload.Length ||
                DeltaBinaryPackedDecoder.GetEncodedLength(payload, 0) != payload.Length)
                throw new InvalidOperationException("Incorrect zero-value INT32 first-value decoding.");
            DeltaBinaryPackedDecoderTests.ReadNullableInt32Batched(payload, Span<int?>.Empty, true);
        }

        foreach (byte[] invalidFirst in new byte[][]
        {
            [],
            [0x80],
            [0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x02],
            [0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0]
        })
        {
            byte[] payload = [0x80, 1, 4, 1, .. invalidFirst];
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt32(payload));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt32(payload, new int[1]));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoderTests.ReadNullableInt32Batched(payload, new int?[1], true));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadNarrowInt32<byte>(payload, new byte[1]));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.StartBatch(payload, 1, isInt64: false));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.GetEncodedLength(payload, 1));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt64(payload, new long[1]));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.StartBatch(payload, 1, isInt64: true));

            payload[3] = 0; // zero-value streams still validate the first-value field
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt32(payload));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadInt32(payload, Span<int>.Empty));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoderTests.ReadNullableInt32Batched(payload, Span<int?>.Empty, true));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.ReadNarrowInt32<byte>(payload, Span<byte>.Empty));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.StartBatch(payload, 0, isInt64: false));
            Assert.Throws<CorruptParquetException>(() => DeltaBinaryPackedDecoder.GetEncodedLength(payload, 0));
        }
    }

    static byte[] MakeFile(int kind, int value)
    {
        using var stream = new MemoryStream();
        using var builder = new ParquetSharp.WriterPropertiesBuilder();
        using var properties = builder
            .Compression(ParquetSharp.Compression.Uncompressed).DisableDictionary()
            .Encoding(ParquetSharp.Encoding.DeltaBinaryPacked).Build();
        ParquetSharp.Column column = kind switch
        {
            0 => new ParquetSharp.Column<int>("value"),
            1 => new ParquetSharp.Column<int?>("value"),
            _ => new ParquetSharp.Column<int[]>("value")
        };
        using (var writer = new ParquetSharp.ParquetFileWriter(stream, [column], null, properties, null, true))
        {
            using (var group = writer.AppendRowGroup())
            using (var physical = group.NextColumn())
            {
                if (kind == 0) physical.LogicalWriter<int>().WriteBatch(Enumerable.Repeat(value, 5).ToArray());
                else if (kind == 1) physical.LogicalWriter<int?>().WriteBatch(Enumerable.Repeat<int?>(value, 5).ToArray());
                else physical.LogicalWriter<int[]>().WriteBatch(Enumerable.Range(0, 5).Select(_ => new[] { value }).ToArray());
            }
            writer.Close();
        }
        return stream.ToArray();
    }

    static int[] Read(byte[] file, int kind)
    {
        using var stream = new MemoryStream(file);
        using var reader = new ParquetReader();
        reader.Reset(stream);
        var values = new List<int>();
        if (kind == 0)
            foreach (var buffer in reader.RowGroups[0].Column<int>(0)) values.AddRange(buffer.Values.ToArray());
        else if (kind == 1)
            foreach (var buffer in reader.RowGroups[0].Column<int?>(0))
                foreach (var value in buffer.Values) values.Add(value!.Value);
        else
            foreach (var buffer in reader.RowGroups[0].NestedColumn<int>(0)) values.AddRange(buffer.Values.Values.ToArray());
        return values.ToArray();
    }
}

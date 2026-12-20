using Parquet;
using Parquet.Schema;
using Plank.Reading.Logical.Internal;
using Plank.Schema;
using PlankReader = Plank.Reading.Logical.ParquetReader;

namespace Plank.Tests.E2E;

[ParquetSchema]
internal sealed partial class ParquetNetUInt32DeltaRow
{
    [ParquetColumn("value")]
    public uint Value { get; set; }
}

internal sealed class ParquetNetUInt32DeltaTests
{
    static readonly uint[] _expectedDecreasing = [12u, 1u];
    static readonly uint[] _expectedWrapMinDelta = [0u, uint.MaxValue];
    static readonly uint[] _expectedLargeFirst = [3_000_000_000u, 1u];

    [Test]
    public async Task ReadsParquetNetDeltaBinaryPackedUInt32Columns()
    {
        uint[][] cases =
        [
            _expectedDecreasing,
            _expectedWrapMinDelta,
            _expectedLargeFirst,
            [1u, 12u],
            [1u, 5u, 3u],
            Enumerable.Range(1, 2000).Select(static i => (uint)(2001 - i)).ToArray()
        ];

        foreach (var expected in cases)
        {
            var fileBytes = await WriteUInt32ColumnWithParquetNetAsync(expected).ConfigureAwait(false);

            using (var columnStream = new MemoryStream(fileBytes))
            using (var reader = new PlankReader())
            {
                reader.Reset(columnStream);
                var leaf = reader.Schema.LeafColumns[0];
                var encodings = reader.RowGroups[0].GetColumnMetadata(0).Encodings.ToArray();
                await Assert.That(encodings.Any(static e => e.ToString() == "DeltaBinaryPacked")).IsTrue();

                var readAsInt = new List<uint>(expected.Length);
                foreach (var batch in reader.RowGroups[0].Column<int>(leaf))
                    for (var i = 0; i < batch.Count; i++)
                        readAsInt.Add(unchecked((uint)batch.Values[i]));
                await Assert.That(readAsInt).IsEquivalentTo(expected);

                var readAsUInt = new List<uint>(expected.Length);
                foreach (var batch in reader.RowGroups[0].Column<uint>(leaf))
                    readAsUInt.AddRange(batch.Values.ToArray());
                await Assert.That(readAsUInt).IsEquivalentTo(expected);
            }

            using var rowStream = new MemoryStream(fileBytes);
            using var rowReader = ParquetNetUInt32DeltaRow.CreateRowReader(rowStream);
            var readRows = new List<uint>(expected.Length);
            foreach (var row in rowReader)
                readRows.Add(row.Value);
            await Assert.That(readRows).IsEquivalentTo(expected);
        }
    }

    [Test]
    public async Task DecodesExactParquetNet561WirePayloads()
    {
        // Exact DELTA_BINARY_PACKED payloads emitted by Parquet.Net 5.6.1 for uint columns:
        // block_size=1024 (80 08), mini_blocks=32 (20), value_count=2 (02), followed by
        // 33-bit zigzag first value or minimum delta and 32 zero bit-width bytes.
        var zeroBitWidths = new byte[32];

        // uint { 12, 1 }: first_value = zigzag(12) = 0x18, min_delta = zigzag(4294967285) = EA FF FF FF 1F
        byte[] decreasing = [0x80, 0x08, 0x20, 0x02, 0x18, 0xea, 0xff, 0xff, 0xff, 0x1f, .. zeroBitWidths];
        var decreasingValues = DeltaBinaryPackedDecoder.ReadInt32(decreasing);
        await Assert.That(decreasingValues.Select(static v => unchecked((uint)v)))
            .IsEquivalentTo(_expectedDecreasing);

        // uint { 0, 4294967295 }: first_value = 0, min_delta = zigzag(4294967295) = FE FF FF FF 1F
        byte[] wrapMinDelta = [0x80, 0x08, 0x20, 0x02, 0x00, 0xfe, 0xff, 0xff, 0xff, 0x1f, .. zeroBitWidths];
        var wrapMinDeltaValues = DeltaBinaryPackedDecoder.ReadInt32(wrapMinDelta);
        await Assert.That(wrapMinDeltaValues.Select(static v => unchecked((uint)v)))
            .IsEquivalentTo(_expectedWrapMinDelta);

        // uint { 3000000000, 1 }: first_value = zigzag(3000000000) = 80 F8 82 AD 16, min_delta = zigzag(1294967297) = 82 88 FD D2 09
        byte[] largeFirst = [0x80, 0x08, 0x20, 0x02, 0x80, 0xf8, 0x82, 0xad, 0x16, 0x82, 0x88, 0xfd, 0xd2, 0x09, .. zeroBitWidths];
        var largeFirstValues = DeltaBinaryPackedDecoder.ReadInt32(largeFirst);
        await Assert.That(largeFirstValues.Select(static v => unchecked((uint)v)))
            .IsEquivalentTo(_expectedLargeFirst);
    }

    static async Task<byte[]> WriteUInt32ColumnWithParquetNetAsync(uint[] values)
    {
        var field = new DataField<uint>("value");
        var schema = new Parquet.Schema.ParquetSchema(field);
        var options = new ParquetOptions
        {
            CompressionMethod = CompressionMethod.None,
            DictionaryEncodingThreshold = 0,
            ColumnEncodingHints = { ["value"] = EncodingHint.DeltaBinaryPacked }
        };
        using var stream = new MemoryStream();
        var writer = await ParquetWriter.CreateAsync(schema, stream, options, false).ConfigureAwait(false);
        await using (writer.ConfigureAwait(false))
        using (var rowGroup = writer.CreateRowGroup())
        {
            await rowGroup.WriteAsync<uint>(field, values.AsMemory(), null, null, default).ConfigureAwait(false);
        }
        return stream.ToArray();
    }
}

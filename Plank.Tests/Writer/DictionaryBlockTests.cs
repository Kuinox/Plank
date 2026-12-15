using System.Buffers.Binary;
using Plank.Reading.Physical;
using Plank.Schema;
using Plank.Writing;
using Plank.Writing.PageStrategy;

namespace Plank.Tests.Writer;

internal sealed class DictionaryBlockTests
{
    [Test]
    [Arguments(CompressionKind.None, false)]
    [Arguments(CompressionKind.None, true)]
    [Arguments(CompressionKind.Gzip, false)]
    [Arguments(CompressionKind.Brotli, false)]
    public void OneDictionarySpansBlocksWithoutPageSizedRent(CompressionKind codec, bool fixedWidth)
    {
        const int length = 4093;
        var schema = new ParquetSchema([ColumnDefinition.RequiredLeaf("value",
            fixedWidth ? ParquetPhysicalType.FixedLenByteArray : ParquetPhysicalType.ByteArray,
            new ColumnOptions(typeLength: fixedWidth ? (uint)length : 0,
                encodings: [EncodingKind.Plain, EncodingKind.RleDictionary]),
            pageStrategy: ForceDictionaryPageStrategy.Shared)]);
        var random = new Random(42);
        var values = new byte[131][];
        using var expected = new MemoryStream();
        Span<byte> prefix = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, length);
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i] = new byte[length];
            random.NextBytes(value);
            if (!fixedWidth)
                expected.Write(prefix);
            expected.Write(value);
        }

        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream, new ParquetWriterOptions
        {
            Compression = codec, BufferChunkSizeBytes = 4096, BufferPool = new LimitedPool(), WritePageCrc = true
        }))
        {
            var column = writer.CreateSerializedColumn<byte[]>(schema.LeafColumns[0]);
            column.Serialize(values);
            writer.StartRowGroup().Write(column);
            writer.CloseFile();
        }

        foreach (var verify in new[] { false, true })
        {
            using var reader = new ParquetFileReader(new ParquetFileReaderOptions { VerifyPageCrc = verify });
            reader.Reset(new MemoryStream(stream.ToArray()));
            using var pages = reader.OpenPages(0, 0);
            var offset = 0;
            while (offset < expected.Length)
            {
                if (!pages.MoveNextBlock() || pages.CurrentBlockOffset != offset ||
                    pages.CurrentHeader.Type != Plank.Reading.PageHeaderType.DictionaryPage ||
                    pages.CurrentPayload.Length is 0 or > 262144 ||
                    !pages.CurrentPayload.SequenceEqual(expected.GetBuffer().AsSpan(offset, pages.CurrentPayload.Length)))
                    throw new InvalidOperationException($"Incorrect dictionary block at {offset}.");
                offset += pages.CurrentPayload.Length;
            }
            if (offset != expected.Length || !pages.MoveNextBlock() || pages.CurrentBlockOffset != 0 ||
                pages.CurrentHeader.Type == Plank.Reading.PageHeaderType.DictionaryPage || pages.MoveNextBlock())
                throw new InvalidOperationException("Expected exactly one dictionary and one data page.");
        }
    }

    [Test]
    [Arguments(false, CompressionKind.None)]
    [Arguments(true, CompressionKind.None)]
    [Arguments(true, CompressionKind.Gzip)]
    [Arguments(true, CompressionKind.Brotli)]
    public void PlainFallbackAlsoSpansBlocks(bool optional, CompressionKind codec)
    {
        var schema = new ParquetSchema([ColumnDefinition.Leaf("value", ParquetPhysicalType.ByteArray,
            new ColumnOptions(optional ? ParquetRepetition.Optional : ParquetRepetition.Required,
                [EncodingKind.Plain, EncodingKind.RleDictionary]))]);
        var first = new byte[81917];
        // Keep the exact min/max statistics small: the cap here exercises payload storage.
        first[0] = 2;
        first[^1] = 17;
        byte[] other = [3, 5, 7];
        byte[] min = [1];
        byte[][] values = [first, other, min, optional ? null! : first, other, first, other, min, first];
        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream, new ParquetWriterOptions
        {
            Compression = codec, BufferChunkSizeBytes = 4096, BufferPool = new LimitedPool(), WritePageCrc = true
        }))
        {
            writer.GetPageStrategyContext(0).DictionaryPageByteLimit = 1024;
            var column = writer.CreateSerializedColumn<byte[]>(schema.LeafColumns[0]);
            column.Serialize(values);
            writer.StartRowGroup().Write(column);
            writer.CloseFile();
        }
        using var reader = new ParquetFileReader(new ParquetFileReaderOptions { VerifyPageCrc = true });
        reader.Reset(new MemoryStream(stream.ToArray()));
        using var pages = reader.OpenPages(0, 0);
        if (!pages.MoveNext() || pages.CurrentHeader.Encoding != EncodingKind.Plain ||
            pages.CurrentHeader.Type != Plank.Reading.PageHeaderType.DataPageV2)
            throw new InvalidOperationException("Expected PLAIN data without a dictionary.");
        var payload = pages.CurrentPayload[(int)pages.CurrentHeader.DefinitionLevelsByteLength..];
        foreach (var value in values)
        {
            if (value is null)
                continue;
            if (BinaryPrimitives.ReadInt32LittleEndian(payload) != value.Length ||
                !payload.Slice(sizeof(int), value.Length).SequenceEqual(value))
                throw new InvalidOperationException("Incorrect PLAIN value across block boundary.");
            payload = payload[(sizeof(int) + value.Length)..];
        }
        if (!payload.IsEmpty || pages.MoveNext())
            throw new InvalidOperationException("Unexpected trailing payload.");
    }

    sealed class LimitedPool : IParquetBufferPool
    {
        public ParquetBuffer Rent(uint minimumByteLength)
            => minimumByteLength <= 64 * 1024 ? DefaultParquetBufferPool.Shared.Rent(minimumByteLength)
                : throw new InvalidOperationException($"Unexpected rent of {minimumByteLength} bytes.");
    }
}

using Plank.Schema;
using Plank.Writing;
using Plank.Writing.PageStrategy;

namespace Plank.Tests.Writer;

internal sealed class DictionaryPageBudgetTests
{
    [Test]
    [Arguments(CompressionKind.Snappy)]
    [Arguments(CompressionKind.Lz4)]
    [Arguments(CompressionKind.Zstd)]
    public void OneShotDictionaryBudgetLeavesRoomForCodecOutput(CompressionKind codec)
    {
        var context = new PageStrategyContext(ForceDictionaryPageStrategy.Shared, codec);
        var size = context.DictionaryPageByteLimit;
        var bound = codec switch
        {
            CompressionKind.Snappy => Snappier.Snappy.GetMaxCompressedLength(size),
            CompressionKind.Lz4 => Plank.K4os.LZ4.LZ4Codec.MaximumOutputSize(size),
            _ => checked((int)ZstdSharp.Unsafe.Methods.ZSTD_compressBound((nuint)size))
        };
        if (bound < size || bound > DefaultParquetBufferPool.MaximumRentByteLength)
            throw new InvalidOperationException($"Invalid {codec} output bound {bound} for {size} bytes.");
    }

    [Test]
    public void ForcedDictionaryReportsTheLimitInsteadOfFallingBack()
    {
        var schema = new ParquetSchema([ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.FixedLenByteArray,
            new ColumnOptions(typeLength: 5, encodings: [EncodingKind.Plain, EncodingKind.RleDictionary]),
            pageStrategy: ForceDictionaryPageStrategy.Shared)]);
        using var stream = new MemoryStream();
        using var writer = schema.CreateWriter(stream);
        writer.GetPageStrategyContext(0).DictionaryPageByteLimit = 9;
        var column = writer.CreateSerializedColumn<byte[]>(schema.LeafColumns[0]);
        Assert.Throws<NotSupportedException>(() => column.Serialize(["first"u8.ToArray(), "other"u8.ToArray()]));
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public void DictionaryBudgetIncludesLengthPrefixes(bool optional, bool strings)
    {
        var schema = new ParquetSchema([ColumnDefinition.Leaf("value", ParquetPhysicalType.ByteArray,
            new ColumnOptions(optional ? ParquetRepetition.Optional : ParquetRepetition.Required,
                [EncodingKind.Plain, EncodingKind.RleDictionary]))]);
        // Two distinct five-byte values plus two int32 lengths fit in exactly 18 bytes.
        Check(18, true);
        Check(17, false);

        void Check(int budget, bool expectDictionary)
        {
            using var stream = new MemoryStream();
            using var writer = schema.CreateWriter(stream);
            writer.GetPageStrategyContext(0).DictionaryPageByteLimit = budget;
            string[] values = ["first", "other", "first", "other", "first", "other"];
            if (optional)
                values[2] = null!;
            if (strings)
                Serialize(writer, values, expectDictionary);
            else
                Serialize(writer, Array.ConvertAll(values, s => s is null ? null! : System.Text.Encoding.UTF8.GetBytes(s)),
                    expectDictionary);
        }

        void Serialize<T>(ParquetWriter writer, T[] values, bool expectDictionary)
        {
            var column = writer.CreateSerializedColumn<T>(schema.LeafColumns[0]);
            column.Serialize(values);
            if ((column.Pages[0].Kind == PageKind.Dictionary) != expectDictionary)
                throw new InvalidOperationException("Dictionary page did not respect the byte budget.");
            if (!expectDictionary && column.Pages[0].Encoding != EncodingKind.Plain)
                throw new InvalidOperationException("Expected PLAIN fallback.");
            writer.StartRowGroup().Write(column);
            writer.CloseFile();
        }
    }
}

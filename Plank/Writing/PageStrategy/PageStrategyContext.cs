using Plank.Schema;

namespace Plank.Writing.PageStrategy;

sealed class PageStrategyContext
{
    internal PageStrategyContext(IPageStrategy strategy, CompressionKind compression = CompressionKind.None)
    {
        Strategy = strategy;
        // A dictionary is one Parquet page, not necessarily one allocation. One-shot codecs
        // still need contiguous input and room for their worst-case output (including framing).
        const int max = DefaultParquetBufferPool.MaximumRentByteLength;
        DictionaryPageByteLimit = compression switch
        {
            // Snappier reserves up to five extra bytes for the uncompressed length varint.
            CompressionKind.Snappy => (int)((max - 32L - 5) * 6 / 7),
            CompressionKind.Lz4 => 0x7E000000, // LZ4_MAX_INPUT_SIZE
            CompressionKind.Zstd => (int)((long)max * 256 / 257),
            _ => int.MaxValue
        };
        CanStreamDictionary = compression is CompressionKind.None or CompressionKind.Gzip or CompressionKind.Brotli;
    }

    internal readonly IPageStrategy Strategy;
    internal readonly bool CanStreamDictionary;
    internal int DictionaryPageByteLimit;
    internal int DictionarySortOrder = (int)global::Plank.Writing.DictionarySortOrder.Unknown;
}

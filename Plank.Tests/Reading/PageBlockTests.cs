using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Reading.Logical.Internal;
using Plank.Reading.Physical;

namespace Plank.Tests.Reading;

internal sealed class PageBlockTests
{
    [Test]
    public void WholePageApiReportsUnsupportedInsteadOfLeakingPoolLimit()
    {
        using var source = new LargePageSource();
        using var reader = new ParquetFileReader();
        reader.Reset(source);
        using var cursor = reader.OpenPages(0, 0);
        Assert.Throws<NotSupportedException>(() => { cursor.MoveNext(); });
    }

    [Test]
    public async Task PhysicalCursorReadsBlocksAndCanSkipTheRestOfThePage()
    {
        using var source = new LargePageSource();
        using var reader = new ParquetFileReader();
        reader.Reset(source);
        using var cursor = reader.OpenPages(0, 0);
        const int size = ColumnChunkReader.DecodeBatchSizeBytes;
        for (var i = 0; i < 2; i++)
        {
            await Assert.That(cursor.MoveNextBlock()).IsTrue();
            await Assert.That(cursor.CurrentBlockOffset).IsEqualTo(i * size);
            await Assert.That(cursor.Current.Payload.Length).IsEqualTo(size);
            await Assert.That(source.LastOffset).IsEqualTo(33UL + (ulong)(i * size));
        }
        await Assert.That(cursor.MoveNext()).IsFalse();
    }

    [Test]
    public async Task ReadsOnlyRequestedBatchesFromPageLargerThanPoolLimit()
    {
        if (!BitConverter.IsLittleEndian)
            return;
        using var source = new LargePageSource();
        using var reader = new ParquetReader();
        reader.Reset(source);
        using var batches = reader.RowGroups[0].Column<long>(0).GetEnumerator();
        const int size = ColumnChunkReader.DecodeBatchSizeBytes;
        for (var i = 0; i < 2; i++)
        {
            await Assert.That(batches.MoveNext()).IsTrue();
            await Assert.That(batches.Current.Count).IsEqualTo(size / sizeof(long));
            await Assert.That(source.LastOffset).IsEqualTo(33UL + (ulong)(i * size));
            await Assert.That(source.LastLength).IsEqualTo(size);
        }
    }

    [Test]
    public async Task ReadsFinalPartialBatchAndStopsBeforeFooter()
    {
        if (!BitConverter.IsLittleEndian)
            return;
        using var source = new LargePageSource();
        using var reader = new ParquetReader();
        reader.Reset(source);
        var count = 0;
        var lastSize = 0;
        foreach (var batch in reader.RowGroups[0].Column<long>(0))
        {
            if (batch.Values[0] != count)
                throw new InvalidOperationException("Batch starts at the wrong value.");
            count += batch.Count;
            lastSize = batch.Count;
        }
        await Assert.That(count).IsEqualTo(268435455);
        await Assert.That(lastSize).IsEqualTo(ColumnChunkReader.DecodeBatchSizeBytes / sizeof(long) - 1);
    }

    // A single PLAIN page containing 268435455 INT64s. Store only its header and footer.
    sealed class LargePageSource : IParquetReadSource
    {
        readonly byte[] _prefix = Convert.FromBase64String("UEFSMRUAFfD///8PFfD///8PLBX+////ARUAFQYVBgAA");
        readonly byte[] _footer = Convert.FromBase64String("FQIZLEgGc2NoZW1hFQIAFQQlABgBYQAW/v///wEZHBkcJggcFQQZJQAGGRgBYRUAFv7///8BFqqAgIAQFqqAgIAQJggAABaqgICAEBb+////AQAAVAAAAFBBUjE=");
        const ulong FooterOffset = 33UL + 268435455UL * sizeof(long);
        public ulong Length => FooterOffset + (ulong)_footer.Length;

        public ulong LastOffset { get; private set; }
        public int LastLength { get; private set; }

        public void ReadExactly(ulong offset, Span<byte> destination)
        {
            if (destination.Length > ColumnChunkReader.DecodeBatchSizeBytes)
                throw new InvalidOperationException("Unexpected page-sized read.");
            LastOffset = offset;
            LastLength = destination.Length;
            if (offset > Length || (ulong)destination.Length > Length - offset)
                throw new EndOfStreamException();
            destination.Clear();
            // Mark the first value of every block, including partial reads by the header probe.
            const ulong size = ColumnChunkReader.DecodeBatchSizeBytes;
            var marker = 33 + (offset > 33 ? (offset - 33) / size * size : 0);
            for (; marker < FooterOffset && marker < offset + (ulong)destination.Length; marker += size)
            {
                var value = (marker - 33) / sizeof(long);
                for (var i = 0; i < sizeof(long); i++)
                {
                    var pos = marker + (ulong)i;
                    if (pos >= offset && pos - offset < (ulong)destination.Length)
                        destination[(int)(pos - offset)] = (byte)(value >> (8 * i));
                }
            }
            if (offset < (ulong)_prefix.Length)
                _prefix.AsSpan((int)offset, Math.Min(_prefix.Length - (int)offset, destination.Length)).CopyTo(destination);
            var start = Math.Max(offset, FooterOffset);
            if (start < offset + (ulong)destination.Length)
            {
                var target = destination[(int)(start - offset)..];
                _footer.AsSpan((int)(start - FooterOffset), target.Length).CopyTo(target);
            }
        }

        public void Dispose() { }
    }
}

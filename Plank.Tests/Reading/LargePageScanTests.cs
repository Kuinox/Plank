using Plank.Reading;
using Plank.Reading.Logical;

namespace Plank.Tests.Reading;

internal sealed class LargePageScanTests
{
    // REQUIRED INT64, PLAIN, no offset index. A one-value page precedes the large pages.
    // Only the headers and footer are stored; the source supplies zero-filled payloads.
    [Test]
    public void ScansPastFourGiBOfIndexPages()
        => CheckScan("FQIV3v///wcV3v///wc8AAA=", 1U << 30, 4, false,
            "FQIZLEgGc2NoZW1hFQIAFQQlABgBYQAWBBkcGRwmCBwVBBklAAYZGAFhFQAWBBbkgICAIBbkgICAICYIAAAW5ICAgCAWBAAASAAAAFBBUjE=");

    [Test]
    public void ScansPastIndexPageWithIntMaxPayload()
        => CheckScan("FQIV/v///w8V/v///w88AAA=", 2147483664U, 1, false,
            "FQIZLEgGc2NoZW1hFQIAFQQlABgBYQAWBBkcGRwmCBwVBBklAAYZGAFhFQAWBBaEgYCAEBaEgYCAECYIAAAWhIGAgBAWBAAASAAAAFBBUjE=");

    [Test]
    public void IncludesHeaderInDataPageSizeAboveIntMax()
        => CheckScan("FQAV8P///w8V8P///w8sFf7///8BFQAVBhUGAAA=", 2147483669U, 1, true,
            "FQIZLEgGc2NoZW1hFQIAFQQlABgBYQAWgICAgAIZHBkcJggcFQQZJQAGGRgBYRUAFoCAgIACFtyAgIAQFtyAgIAQJggAABbcgICAEBaAgICAAgAAVAAAAFBBUjE=");

    static void CheckScan(string header, uint size, int count, bool data, string footer)
    {
        using var source = new SparseSource();
        source.Add("UEFSMRUAFRAVECwVAhUAFQYVBgAAAQAAAAAAAAA=");
        for (var i = 0; i < count; i++)
            source.Add(header, size);
        if (!data)
            source.Add("FQAVEBUQLBUCFQAVBhUGAAABAAAAAAAAAA==");
        source.Add(footer);

        using var reader = new ParquetReader();
        reader.Reset(source);
        using var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();
        var secondOffset = data ? 29UL : 29UL + (ulong)count * size;
        if (pages.Count != 2 || pages[1].Offset != secondOffset || pages[1].CompressedSize != (data ? size : 25U))
            throw new InvalidOperationException("Incorrect data page locations.");
    }

    sealed class SparseSource : IParquetReadSource
    {
        readonly List<(ulong Offset, byte[] Bytes)> _segments = [];
        public ulong Length { get; private set; }

        public void Add(string base64, uint? length = null)
        {
            var bytes = Convert.FromBase64String(base64);
            _segments.Add((Length, bytes));
            Length += length ?? (uint)bytes.Length;
        }

        public void ReadExactly(ulong offset, Span<byte> destination)
        {
            if (offset > Length || (ulong)destination.Length > Length - offset)
                throw new EndOfStreamException();
            destination.Clear();
            foreach (var (start, bytes) in _segments)
            {
                var from = Math.Max(offset, start);
                var to = Math.Min(offset + (ulong)destination.Length, start + (ulong)bytes.Length);
                if (from < to)
                    bytes.AsSpan((int)(from - start), (int)(to - from)).CopyTo(destination[(int)(from - offset)..]);
            }
        }

        public void Dispose() { }
    }
}

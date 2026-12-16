using Plank.Reading;
using Plank.Reading.Physical;

namespace Plank.Tests.Reading;

internal sealed class PagePayloadLimitTests
{
    [Test]
    public void ReportsPayloadAboveDefaultPoolLimitAsUnsupported()
    {
        using var source = new LargePageSource();
        using var reader = new ParquetFileReader();
        reader.Reset(source);
        using var cursor = reader.OpenPages(0, 0);
        Assert.Throws<NotSupportedException>(() => { cursor.MoveNext(); });
    }

    // A single PLAIN page containing 268435455 zero INT64s. Store only its header and footer.
    sealed class LargePageSource : IParquetReadSource
    {
        readonly byte[] _prefix = Convert.FromBase64String("UEFSMRUAFfD///8PFfD///8PLBX+////ARUAFQYVBgAA");
        readonly byte[] _footer = Convert.FromBase64String("FQIZLEgGc2NoZW1hFQIAFQQlABgBYQAW/v///wEZHBkcJggcFQQZJQAGGRgBYRUAFv7///8BFqqAgIAQFqqAgIAQJggAABaqgICAEBb+////AQAAVAAAAFBBUjE=");
        const ulong FooterOffset = 33UL + 268435455UL * sizeof(long);
        public ulong Length => FooterOffset + (ulong)_footer.Length;

        public void ReadExactly(ulong offset, Span<byte> destination)
        {
            if (offset > Length || (ulong)destination.Length > Length - offset)
                throw new EndOfStreamException();
            destination.Clear();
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

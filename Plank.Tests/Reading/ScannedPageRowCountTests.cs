using Plank.Reading;
using Plank.Reading.Logical;

namespace Plank.Tests.Reading;

internal sealed class ScannedPageRowCountTests
{
    // REQUIRED INT32, one value per 21-byte page. Groups [1, 2] and [3], no offset index.
    const string TwoGroups = "UEFSMRUAFQgVCCwVAhUAFQYVBgAAAQAAABUAFQgVCCwVAhUAFQYVBgAAAgAAABUAFQgVCCwVAhUAFQYVBgAAAwAAABUCGSxIBnNjaGVtYRUCABUCJQAYAWEAFgYZLBkcJggcFQIZJQAGGRgBYRUAFgQWVBZUJggAABZUFgQAGRwmXBwVAhklAAYZGAFhFQAWAhYqFiomXAAAFioWAgAAXAAAAFBBUjE=";

    [Test]
    [Arguments(21)]
    [Arguments(63)]
    public void RejectsIncompleteOrOverlongScan(int size)
    {
        var bytes = Convert.FromBase64String(TwoGroups);
        // Rewrite the first chunk's total_compressed_size, a one-byte zigzag integer.
        bytes[116] = checked((byte)(size * 2));
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(bytes), static (in ParquetDataPageMetadata _) => false);
        var group = reader.RowGroups[0];
        Assert.Throws<CorruptParquetException>(() =>
        {
            using var pages = group.GetColumnMetadata(0).OpenPages();
        });
        Assert.Throws<CorruptParquetException>(() =>
        {
            foreach (var _ in group.Column<int>(0)) { }
        });
    }
}

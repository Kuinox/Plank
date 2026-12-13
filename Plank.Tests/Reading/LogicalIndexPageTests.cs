using Plank.Reading.Logical;

namespace Plank.Tests.Reading;

internal sealed class LogicalIndexPageTests
{
    // REQUIRED INT64: [1, 2, 3], INDEX_PAGE, [4, 5]. No offset index.
    const string FileWithIndexPage = "UEFSMRUAFTAVMCwVBhUAFQYVBgAAAQAAAAAAAAACAAAAAAAAAAMAAAAAAAAAFQIVDhUOPAAAAAAAAAAAABUAFSAVICwVBBUAFQYVBgAABAAAAAAAAAAFAAAAAAAAABUCGSxIBnNjaGVtYRUCABUEJQAYAWEAFgoZHBkcJggcFQQZJQAGGRgBYRUAFgoWtAEWtAEmCAAAFrQBFgoAAD8AAABQQVIx";

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void SkipsIndexPageBetweenDataPages(bool nested)
    {
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(Convert.FromBase64String(FileWithIndexPage)));
        var group = reader.RowGroups[0];
        var values = new List<long>();
        if (nested)
        {
            foreach (var buffer in group.NestedColumn<long>(0))
                values.AddRange(buffer.Values.Values);
        }
        else
        {
            foreach (var buffer in group.Column<long>(0))
                values.AddRange(buffer.Values);
        }
        if (!values.SequenceEqual([1L, 2, 3, 4, 5]))
            throw new InvalidOperationException("Expected all five values in order.");
    }
}

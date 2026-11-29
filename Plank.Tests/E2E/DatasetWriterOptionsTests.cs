using Plank.Dataset;

namespace Plank.Tests.E2E;

internal sealed class DatasetWriterOptionsTests
{
    [Test]
    public void PendingRowCapacityAboveTheMaximumArrayLengthIsRejectedUpFront()
    {
        // Every pending-row table is an array indexed by row, so a larger capacity could only fail later with
        // an OutOfMemoryException on the first queued row.
        new DatasetWriterOptions { PendingRowCapacity = (uint)Array.MaxLength }.Validate();

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => new DatasetWriterOptions
        {
            PendingRowCapacity = (uint)Array.MaxLength + 1
        }.Validate());
        if (exception.ParamName != nameof(DatasetWriterOptions.PendingRowCapacity))
            throw new InvalidOperationException($"Unexpected parameter '{exception.ParamName}'.");
        Assert.Throws<ArgumentOutOfRangeException>(() => new DatasetWriterOptions
        {
            PendingRowCapacity = int.MaxValue
        }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new DatasetWriterOptions
        {
            PendingRowCapacity = uint.MaxValue
        }.Validate());
    }
}

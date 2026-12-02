using Plank.Schema;
using Plank.Writing;

namespace Plank.Tests.E2E;

internal sealed class GeneratedUnsetColumnReuseTests
{
    // Row slots are reused once a row group is written. A column that a later row never assigns must be written
    // with its default, not with the value an earlier row left in the reused slot.
    [Test]
    [Arguments(1, 1)]
    [Arguments(1, 3)]
    [Arguments(4, 1)]
    [Arguments(4, 3)]
    public async Task UnassignedColumnsAreWrittenAsDefaultAfterSlotReuse(int maxParallelism, int initialRowCapacity)
    {
        const int rowCount = 30;
        using var stream = new MemoryStream();
        using (var writer = UnsetColumnReuseRow.CreateRowWriter(stream, new ParquetWriterOptions
        {
            TargetRowGroupSizeBytes = 1,
            RowApiInitialRowCapacity = initialRowCapacity,
            RowApiMaxParallelism = (uint)maxParallelism
        }))
        {
            for (var i = 0; i < rowCount; i++)
            {
                var row = writer.GetRow();
                row.Sequence = i;
                if (i % 3 != 2)
                {
                    row.Id = 1000 + i;
                    row.Maybe = 2000 + i;
                    row.Measure = 0.5 + i;
                    row.Text = "text";
                }
            }
            writer.Complete();
        }

        using var reader = UnsetColumnReuseRow.CreateRowReader(new MemoryStream(stream.ToArray(), writable: false));
        var actual = new List<(int Sequence, int Id, long? Maybe, double Measure, string? Text)>();
        while (reader.MoveNext())
        {
            var row = reader.Current;
            actual.Add((row.Sequence, row.Id, row.Maybe, row.Measure, row.Text));
        }

        var expected = Enumerable.Range(0, rowCount)
            .Select(i => i % 3 != 2
                ? (i, 1000 + i, (long?)(2000 + i), 0.5 + i, (string?)"text")
                : (i, 0, null, 0, null))
            .ToArray();
        await Assert.That(actual).IsEquivalentTo(expected);
    }
}

[ParquetSchema(AllowAllocatingValues = true)]
internal sealed partial class UnsetColumnReuseRow
{
    public int Sequence { get; set; }
    public int Id { get; set; }
    public long? Maybe { get; set; }
    public double Measure { get; set; }
    public string? Text { get; set; }
}

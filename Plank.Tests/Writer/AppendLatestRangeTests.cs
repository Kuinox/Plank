using Plank.Schema;
using Plank.Writing;

namespace Plank.Tests.Writer;

internal sealed class AppendLatestRangeTests
{
    [Test]
    [Arguments(TimeUnit.Millis, -1L)]
    [Arguments(TimeUnit.Millis, 86_400_000L)]
    [Arguments(TimeUnit.Micros, -5L)]
    [Arguments(TimeUnit.Nanos, -1L)]
    [Arguments(TimeUnit.Nanos, 86_400_000_000_000L)]
    public void InvalidTime(TimeUnit unit, long value)
    {
        var time = new LogicalType.Time(unit, false);
        if (unit == TimeUnit.Millis)
            Reject<TimeOnly, int>(time, (int)value);
        else
            Reject<TimeOnly, long>(time, value);
    }

    [Test]
    public void InvalidDate() => Reject<DateOnly, int>(new LogicalType.Date(), int.MaxValue);

    [Test]
    public void InvalidTimestampMillis()
        => Reject<DateTime, long>(new LogicalType.Timestamp(TimeUnit.Millis, true), long.MaxValue);

    [Test]
    public void InvalidTimestampMicros()
        => Reject<DateTimeOffset, long>(new LogicalType.Timestamp(TimeUnit.Micros, true), long.MinValue);

    [Test]
    public void InvalidByte() => Reject<byte, int>(new LogicalType.Int(8, false), 300);

    [Test]
    public void InvalidUInt16() => Reject<ushort, int>(new LogicalType.Int(16, false), 70_000);

    static void Reject<T, TRaw>(LogicalType logical, TRaw raw)
    {
        var physical = typeof(TRaw) == typeof(int) ? ParquetPhysicalType.Int32 : ParquetPhysicalType.Int64;
        var schema = new ParquetSchema([ColumnDefinition.RequiredLeaf("v", physical, logicalType: logical)]);
        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream))
        {
            var group = writer.StartRowGroup();
            var column = writer.CreateSerializedColumn<TRaw>(schema.LeafColumns[0]);
            column.Serialize([raw]);
            group.Write(column);
            writer.CloseFile();
        }

        using var destination = new MemoryStream();
        destination.Write(stream.ToArray());
        destination.Position = 0;
        Assert.Throws<CorruptParquetException>(() =>
        {
            using var appender = schema.CreateAppender(destination, new ParquetAppendOptions { AppendToLatestRowGroup = true });
            appender.StartRowGroup();
            appender.CreateSerializedColumn<T>(schema.LeafColumns[0]);
        });
    }
}

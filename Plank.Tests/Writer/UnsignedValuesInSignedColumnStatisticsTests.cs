using System.Collections.Immutable;
using Plank.Schema;
using Plank.Writing;
using ColumnDefinition = Plank.Schema.ColumnDefinition;
using PlankParquetSchema = Plank.Schema.ParquetSchema;

namespace Plank.Tests.Writer;

/// <summary>
/// A uint or ulong written to an INT32/INT64 column without an unsigned INT annotation is stored as
/// the same bits, and the column's sort order is signed. The statistics have to follow that order,
/// not the order of the CLR type, or min lands above max and readers prune chunks that match.
/// </summary>
internal sealed class UnsignedValuesInSignedColumnStatisticsTests
{
    static readonly uint[] UInt32Values = [0, 1, 65536, 1_000_000, uint.MaxValue];
    static readonly ulong[] UInt64Values = [0, 1, 65536, 1_000_000, ulong.MaxValue];

    [Test]
    [Arguments(EncodingKind.Plain, false)]
    [Arguments(EncodingKind.Plain, true)]
    [Arguments(EncodingKind.RleDictionary, false)]
    [Arguments(EncodingKind.RleDictionary, true)]
    [Arguments(EncodingKind.DeltaBinaryPacked, false)]
    [Arguments(EncodingKind.DeltaBinaryPacked, true)]
    public void UInt32InSignedInt32ColumnUsesSignedOrder(EncodingKind encoding, bool smallPages)
    {
        var column = CreateColumn<uint>(ParquetPhysicalType.Int32, ParquetRepetition.Required, encoding, smallPages);

        column.Serialize(UInt32Values);

        AssertSigned(column, min: -1, max: 1_000_000);
    }

    [Test]
    [Arguments(EncodingKind.Plain, false)]
    [Arguments(EncodingKind.Plain, true)]
    [Arguments(EncodingKind.RleDictionary, false)]
    [Arguments(EncodingKind.RleDictionary, true)]
    [Arguments(EncodingKind.DeltaBinaryPacked, false)]
    [Arguments(EncodingKind.DeltaBinaryPacked, true)]
    public void NullableUInt32InSignedInt32ColumnUsesSignedOrder(EncodingKind encoding, bool smallPages)
    {
        var column = CreateColumn<uint?>(ParquetPhysicalType.Int32, ParquetRepetition.Optional, encoding, smallPages);

        column.Serialize([0, 1, null, 65536, 1_000_000, uint.MaxValue]);

        AssertSigned(column, min: -1, max: 1_000_000);
    }

    [Test]
    [Arguments(EncodingKind.Plain, false)]
    [Arguments(EncodingKind.Plain, true)]
    [Arguments(EncodingKind.RleDictionary, false)]
    [Arguments(EncodingKind.RleDictionary, true)]
    [Arguments(EncodingKind.DeltaBinaryPacked, false)]
    [Arguments(EncodingKind.DeltaBinaryPacked, true)]
    public void UInt64InSignedInt64ColumnUsesSignedOrder(EncodingKind encoding, bool smallPages)
    {
        var column = CreateColumn<ulong>(ParquetPhysicalType.Int64, ParquetRepetition.Required, encoding, smallPages);

        column.Serialize(UInt64Values);

        AssertSigned(column, min: -1, max: 1_000_000);
    }

    [Test]
    [Arguments(EncodingKind.Plain, false)]
    [Arguments(EncodingKind.Plain, true)]
    [Arguments(EncodingKind.RleDictionary, false)]
    [Arguments(EncodingKind.RleDictionary, true)]
    [Arguments(EncodingKind.DeltaBinaryPacked, false)]
    [Arguments(EncodingKind.DeltaBinaryPacked, true)]
    public void NullableUInt64InSignedInt64ColumnUsesSignedOrder(EncodingKind encoding, bool smallPages)
    {
        var column = CreateColumn<ulong?>(ParquetPhysicalType.Int64, ParquetRepetition.Optional, encoding, smallPages);

        column.Serialize([0, 1, null, 65536, 1_000_000, ulong.MaxValue]);

        AssertSigned(column, min: -1, max: 1_000_000);
    }

    [Test]
    public void UnsignedAnnotatedColumnsKeepUnsignedOrder()
    {
        var schema = new PlankParquetSchema([
            ColumnDefinition.RequiredLeaf("u32", ParquetPhysicalType.Int32, logicalType: new LogicalType.Int(32, isSigned: false)),
            ColumnDefinition.OptionalLeaf("u64", ParquetPhysicalType.Int64, logicalType: new LogicalType.Int(64, isSigned: false))
        ]);
        var writer = schema.CreateWriter(new MemoryStream(), new ParquetWriterOptions());
        var u32 = writer.CreateSerializedColumn<uint>(schema.LeafColumns[0]);
        var u64 = writer.CreateSerializedColumn<ulong?>(schema.LeafColumns[1]);

        u32.Serialize(UInt32Values);
        u64.Serialize([0, null, ulong.MaxValue, 7]);

        if ((uint)u32.Statistics.MinBits != 0 || (uint)u32.Statistics.MaxBits != uint.MaxValue)
            throw new InvalidOperationException("uint32 statistics lost the unsigned order.");
        if ((ulong)u64.Statistics.MinBits != 0 || (ulong)u64.Statistics.MaxBits != ulong.MaxValue)
            throw new InvalidOperationException("uint64 statistics lost the unsigned order.");
    }

    static SerializedColumn<T> CreateColumn<T>(ParquetPhysicalType physicalType, ParquetRepetition repetition,
        EncodingKind encoding, bool smallPages)
        where T : notnull
    {
        var options = new ColumnOptions(repetition, ImmutableArray.Create(encoding));
        var schema = new PlankParquetSchema([ColumnDefinition.Leaf("value", physicalType, options)]);
        var writer = schema.CreateWriter(new MemoryStream(), new ParquetWriterOptions
        {
            // Two or three values a page, so the column's answer has to merge pages.
            TargetDataPageSizeBytes = smallPages ? 16u : 1024u * 1024
        });
        return writer.CreateSerializedColumn<T>(schema.LeafColumns[0]);
    }

    static void AssertSigned<T>(SerializedColumn<T> column, long min, long max)
        where T : notnull
    {
        AssertRange(column.Statistics, min, max, "column");
        var dataPages = 0;
        for (var i = 0; i < column.Pages.Count; i++)
        {
            ref var page = ref column.Pages[i];
            if (page.Kind == PageKind.Dictionary || !page.Statistics.HasStatistics)
                continue;
            dataPages++;
            if (page.Statistics.ValueKind == ColumnStatistics.ColumnStatisticsValueKind.None)
                continue;
            if (page.Statistics.MinBits > page.Statistics.MaxBits)
                throw new InvalidOperationException(
                    $"Page {i} statistics have min {page.Statistics.MinBits} above max {page.Statistics.MaxBits}.");
        }

        if (dataPages == 0)
            throw new InvalidOperationException("No data page was written.");
    }

    static void AssertRange(ColumnStatistics statistics, long min, long max, string what)
    {
        if (statistics.ValueKind is not (ColumnStatistics.ColumnStatisticsValueKind.Int32
            or ColumnStatistics.ColumnStatisticsValueKind.Int64))
            throw new InvalidOperationException($"The {what} statistics are {statistics.ValueKind}, not signed.");
        if (statistics.MinBits != min || statistics.MaxBits != max)
            throw new InvalidOperationException(
                $"The {what} statistics are [{statistics.MinBits}, {statistics.MaxBits}], expected [{min}, {max}].");
    }
}

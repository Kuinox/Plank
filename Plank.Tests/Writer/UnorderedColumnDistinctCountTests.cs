using Plank.Schema;
using Plank.Writing;

namespace Plank.Tests.Writer;

/// <summary>
/// INT96, INTERVAL, GEOMETRY and GEOGRAPHY have no defined sort order, so the chunk carries no min/max. It
/// must not claim <c>distinct_count = 0</c> either: the chunk holds values.
/// </summary>
internal sealed class UnorderedColumnDistinctCountTests
{
    [Test]
    public void Int96ChunkDoesNotClaimZeroDistinctValues()
        => AssertDistinctCountNotZero(ParquetPhysicalType.Int96, null, 0);

    [Test]
    public void IntervalChunkDoesNotClaimZeroDistinctValues()
        => AssertDistinctCountNotZero(ParquetPhysicalType.FixedLenByteArray, new LogicalType.Interval(), 12);

    [Test]
    public void GeometryChunkDoesNotClaimZeroDistinctValues()
        => AssertDistinctCountNotZero(ParquetPhysicalType.ByteArray, new LogicalType.Geometry(), 0);

    [Test]
    public void GeographyChunkDoesNotClaimZeroDistinctValues()
        => AssertDistinctCountNotZero(ParquetPhysicalType.ByteArray, new LogicalType.Geography(), 0);

    [Test]
    public void GuidPagesDoNotClaimZeroDistinctValues()
    {
        AssertGuidPages(ParquetRepetition.Required, new Guid[] { Guid.NewGuid(), Guid.NewGuid() });
        AssertGuidPages(ParquetRepetition.Optional, new Guid?[] { Guid.NewGuid(), null, Guid.NewGuid() });

        static void AssertGuidPages<T>(ParquetRepetition repetition, T[] values)
        {
            var schema = new ParquetSchema([
                ColumnDefinition.Leaf("value", ParquetPhysicalType.FixedLenByteArray,
                    new ColumnOptions(repetition, typeLength: 16), new LogicalType.Uuid())
            ]);
            using var stream = new MemoryStream();
            using var writer = schema.CreateWriter(stream);
            var column = writer.CreateSerializedColumn<T>(schema.LeafColumns[0]);
            column.Serialize(values);
            writer.StartRowGroup().Write(column);
            writer.CloseFile();

            using var reader = schema.CreateReader(new MemoryStream(stream.ToArray(), writable: false));
            using var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();
            var statistics = pages[0].Statistics;
            if (statistics.DistinctCount is 0)
                throw new InvalidOperationException("The page has values but reported distinct_count = 0.");
            if (statistics.NullCount != values.Count(static value => value is null))
                throw new InvalidOperationException($"Unexpected null count {statistics.NullCount}.");
        }
    }

    [Test]
    public void OrderedBinaryChunkStillReportsItsDistinctCount()
    {
        if (WriteAndReadDistinctCount(ParquetPhysicalType.ByteArray, null, 0, [[1], [1]]) != 1)
            throw new InvalidOperationException("An ordered chunk with one distinct value must report 1.");
    }

    static void AssertDistinctCountNotZero(ParquetPhysicalType physicalType, LogicalType? logicalType, uint typeLength)
    {
        byte[][] values = typeLength == 12 || physicalType == ParquetPhysicalType.Int96
            ? [new byte[12], [1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], [2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]]
            : [[1], [2, 2], [3, 3, 3]];
        var distinct = WriteAndReadDistinctCount(physicalType, logicalType, typeLength, values);
        if (distinct is 0)
            throw new InvalidOperationException("The chunk has values but reported distinct_count = 0.");
    }

    static long? WriteAndReadDistinctCount(ParquetPhysicalType physicalType, LogicalType? logicalType,
        uint typeLength, byte[][] values)
    {
        var schema = new ParquetSchema([
            ColumnDefinition.RequiredLeaf("value", physicalType, new ColumnOptions(typeLength: typeLength),
                logicalType: logicalType)
        ]);
        using var stream = new MemoryStream();
        var writer = schema.CreateWriter(stream, new ParquetWriterOptions { Compression = CompressionKind.None });
        var column = writer.CreateSerializedColumn<byte[]>(schema.LeafColumns[0]);
        column.Serialize(values);
        writer.StartRowGroup().Write(column);
        writer.CloseFile();

        using var reader = schema.CreateReader(new MemoryStream(stream.ToArray(), writable: false));
        return reader.RowGroups[0].GetColumnMetadata(0).Statistics.DistinctCount;
    }
}

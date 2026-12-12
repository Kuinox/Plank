using Plank.Schema;
using Plank.Writing;

namespace Plank.Tests.Writer;

/// <summary>
/// Binary min/max are shortened above 4096 bytes and flagged
/// inexact, instead of repeating a huge value in every page header, the footer and the column index.
/// </summary>
internal sealed class BinaryStatisticsTruncationTests
{
    const int Limit = 4096; // ColumnStatistics.MaxBinaryBoundLength

    [Test]
    public void LongBoundsAreShortenedAndStayValidBounds()
    {
        var low = Repeat((byte)'a', 10_000);
        var high = Repeat((byte)'b', 10_000);

        var file = Write([high, low]);

        using var reader = CreateReader(file);
        var statistics = reader.RowGroups[0].GetColumnMetadata(0).Statistics;
        AssertBounded(statistics, low, high);
        if (statistics.Minimum.Length != Limit || statistics.IsMinimumExact)
            throw new InvalidOperationException("The minimum must be a prefix flagged inexact.");
        if (statistics.Maximum.Length != Limit || statistics.IsMaximumExact)
            throw new InvalidOperationException("The maximum must be shortened and flagged inexact.");
        // Untruncated, the two 10 KB bounds would be written again in the page header, the footer and the column
        // index (about 60 KB on top of the 20 KB of data).
        if (file.Length > 60_000)
            throw new InvalidOperationException($"The file is {file.Length} bytes: the bounds were not shortened.");
    }

    [Test]
    public void FixedLengthBoundsKeepTheirDeclaredWidth()
    {
        const int width = 5000;
        var schema = new ParquetSchema([ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.FixedLenByteArray,
            new ColumnOptions(typeLength: width))]);
        var low = Repeat(1, width);
        var high = Repeat(2, width);
        using var reader = schema.CreateReader(new MemoryStream(Write([high, low], schema)));
        var metadata = reader.RowGroups[0].GetColumnMetadata(0);
        if (!metadata.Statistics.IsMinimumExact || !metadata.Statistics.IsMaximumExact)
            throw new InvalidOperationException("Fixed-length statistics must be marked exact.");
        AssertBounds(metadata.Statistics);
        using var pages = metadata.OpenPages();
        AssertBounds(pages[0].Statistics);

        void AssertBounds(Plank.Reading.Logical.ParquetStatistics statistics)
        {
            if (!statistics.Minimum.SequenceEqual(low) || !statistics.Maximum.SequenceEqual(high))
                throw new InvalidOperationException("Fixed-length bounds must have their declared width.");
        }
    }

    [Test]
    public void ShortBoundsStayExact()
    {
        var file = Write(["abc"u8.ToArray(), "xyz"u8.ToArray()]);

        using var reader = CreateReader(file);
        var statistics = reader.RowGroups[0].GetColumnMetadata(0).Statistics;
        if (!statistics.Minimum.SequenceEqual("abc"u8) || !statistics.Maximum.SequenceEqual("xyz"u8)
            || !statistics.IsMinimumExact || !statistics.IsMaximumExact)
            throw new InvalidOperationException("Bounds within the limit must be written whole and exact.");
    }

    [Test]
    public void BoundsOfExactlyTheLimitStayExact()
    {
        var value = Repeat((byte)'k', Limit);

        using var reader = CreateReader(Write([value]));
        var statistics = reader.RowGroups[0].GetColumnMetadata(0).Statistics;
        if (!statistics.Maximum.SequenceEqual(value) || !statistics.IsMaximumExact || !statistics.IsMinimumExact)
            throw new InvalidOperationException("A bound of exactly the limit must not be shortened.");
    }

    [Test]
    public void AMaximumThatCannotBeIncrementedIsKeptWhole()
    {
        var value = Repeat(0xFF, Limit + 10);

        using var reader = CreateReader(Write([value]));
        var statistics = reader.RowGroups[0].GetColumnMetadata(0).Statistics;
        if (!statistics.Maximum.SequenceEqual(value) || !statistics.IsMaximumExact)
            throw new InvalidOperationException("An all-0xFF maximum has no shorter upper bound and stays whole.");
        if (statistics.Minimum.Length != Limit || statistics.IsMinimumExact)
            throw new InvalidOperationException("The minimum of the same value is still a prefix.");
    }

    [Test]
    public void TrailingMaxBytesAtTheLimitAreDroppedBeforeIncrementing()
    {
        var value = Repeat((byte)'m', Limit + 5);
        value.AsSpan(Limit - 2, 3).Fill(0xFF); // ... 'm' 0xFF 0xFF 0xFF 'm' ...

        using var reader = CreateReader(Write([value]));
        var statistics = reader.RowGroups[0].GetColumnMetadata(0).Statistics;
        AssertBounded(statistics, value, value);
        if (statistics.Maximum.Length != Limit - 2 || statistics.Maximum[^1] != (byte)'n' || statistics.IsMaximumExact)
            throw new InvalidOperationException("Expected the prefix before the 0xFF run with its last byte incremented.");
    }

    static void AssertBounded(Plank.Reading.Logical.ParquetStatistics statistics, byte[] trueMin, byte[] trueMax)
    {
        if (statistics.Minimum.SequenceCompareTo(trueMin) > 0)
            throw new InvalidOperationException("The minimum bound is above the real minimum.");
        if (statistics.Maximum.SequenceCompareTo(trueMax) < 0)
            throw new InvalidOperationException("The maximum bound is below the real maximum.");
    }

    static byte[] Repeat(byte value, int count)
    {
        var bytes = new byte[count];
        Array.Fill(bytes, value);
        return bytes;
    }

    static Plank.Reading.Logical.ParquetReader CreateReader(byte[] file)
        => Schema().CreateReader(new MemoryStream(file, writable: false));

    static ParquetSchema Schema()
        => new([ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.ByteArray)]);

    static byte[] Write(byte[][] values, ParquetSchema? schema = null)
    {
        schema ??= Schema();
        using var stream = new MemoryStream();
        var writer = schema.CreateWriter(stream, new ParquetWriterOptions { Compression = CompressionKind.None });
        var column = writer.CreateSerializedColumn<byte[]>(schema.LeafColumns[0]);
        column.Serialize(values);
        writer.StartRowGroup().Write(column);
        writer.CloseFile();
        return stream.ToArray();
    }
}

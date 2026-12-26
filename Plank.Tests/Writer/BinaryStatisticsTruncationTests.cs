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
    [Arguments(4095, "€", "", "b")]
    [Arguments(4093, "€", "€", "₭")]
    [Arguments(4093, "\uD7FF", "\uD7FF", "\uE000")]
    [Arguments(4095, "\u007F", "\u007F", "b")]
    [Arguments(4092, "\U0010FFFF", "\U0010FFFF", "b")]
    public void StringBoundsUseCompleteUtf8Scalars(int padding, string scalar, string minTail, string maxTail)
    {
        var schema = new ParquetSchema([ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.ByteArray,
            logicalType: new LogicalType.String())]);
        var prefix = new string('a', padding);
        var value = prefix + scalar + "tail";
        using var stream = new MemoryStream();
        using var writer = schema.CreateWriter(stream);
        var column = writer.CreateSerializedColumn<string>(schema.LeafColumns[0]);
        column.Serialize([value]);
        writer.StartRowGroup().Write(column);
        writer.CloseFile();

        using var reader = schema.CreateReader(new MemoryStream(stream.ToArray()));
        var metadata = reader.RowGroups[0].GetColumnMetadata(0);
        if (metadata.Statistics.IsMinimumExact || metadata.Statistics.IsMaximumExact)
            throw new InvalidOperationException("Shortened string statistics must be marked inexact.");
        AssertStringBounds(metadata.Statistics);
        using var pages = metadata.OpenPages();
        AssertStringBounds(pages[0].Statistics);

        void AssertStringBounds(Plank.Reading.Logical.ParquetStatistics statistics)
        {
            var utf8 = new System.Text.UTF8Encoding(false, true);
            var expectedMax = (maxTail == "b" ? prefix[..^1] : prefix) + maxTail;
            if (utf8.GetString(statistics.Minimum) != prefix + minTail || utf8.GetString(statistics.Maximum) != expectedMax)
                throw new InvalidOperationException("Incorrect UTF-8 bounds.");
        }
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

    [Test]
    [Arguments(false, 9_000_000, true)]
    [Arguments(false, 8_000_000, false)]
    [Arguments(true, 4_500_000, true)]
    [Arguments(true, 4_000_000, false)]
    public void PageHeadersLeaveOutBoundsTooLargeForArrow(bool fixedLength, int length, bool omitted)
    {
        // Neither maximum can be shortened: all 0xFF, and a FIXED_LEN_BYTE_ARRAY bound must keep its width.
        var value = Repeat(0xFF, length);
        var schema = new ParquetSchema([fixedLength
            ? ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.FixedLenByteArray, new ColumnOptions(typeLength: (uint)length))
            : ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.ByteArray)]);
        var file = Write([value], schema);

        using var reader = schema.CreateReader(new MemoryStream(file, writable: false));
        var metadata = reader.RowGroups[0].GetColumnMetadata(0);
        if (!metadata.Statistics.Maximum.SequenceEqual(value))
            throw new InvalidOperationException("The footer must keep the maximum.");
        var header = Plank.Reading.PageHeaderReader.Read(file.AsSpan(4));
        if (header.Statistics.HasMaximum == omitted || header.Statistics.HasMinimum == omitted)
            throw new InvalidOperationException(
                $"The page header takes {header.HeaderLength} bytes; bounds omitted: {!header.Statistics.HasMaximum}.");
        if (!header.Statistics.HasNullCount)
            throw new InvalidOperationException("The page header must keep the null count.");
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

using System.Collections.Immutable;
using System.Text;
using Plank.Reading;
using Plank.Reading.Physical;
using Plank.Schema;
using Plank.Tests.Reading.ParquetTesting;
using Plank.Writing;

namespace Plank.Tests.Writer;

internal sealed class AppendFileTests
{
    [Test]
    public void AppendingPreservesRetainedInt96TimestampOrder()
    {
        var input = ParquetTestingCorpus.ReadAllBytes("data/int96_timestamp_order.parquet");
        var schema = new ParquetSchema([ColumnDefinition.RequiredLeaf("ts", ParquetPhysicalType.Int96)]);
        using var stream = new MemoryStream();
        stream.Write(input);
        stream.Position = 0;
        using (var writer = schema.CreateAppender(stream, new ParquetAppendOptions
        {
            WriterOptions = new ParquetWriterOptions { WritePageIndexes = true }
        }))
        {
            var column = writer.CreateSerializedColumn<byte[]>(schema.LeafColumns[0]);
            column.Serialize([
                Convert.FromHexString("7B00000000000000403B2500"),
                Convert.FromHexString("00000000000000008D3D2500")
            ]);
            writer.StartRowGroup().Write(column);
            writer.CloseFile();
        }

        using var reader = new ParquetFileReader();
        using var source = new MemoryReadSource(stream.ToArray());
        reader.Reset(source);
        var footer = new CompactProtocolReader(reader.Metadata.FooterBytes);
        footer.BeginRootStruct();
        var order = 0;
        while (footer.TryReadFieldHeader(out var id, out var type, out var inlineBool))
        {
            if (id == 7)
            {
                var (_, elementType) = footer.ReadListHeader(type);
                footer.BeginStruct(elementType);
                _ = footer.TryReadFieldHeader(out order, out _, out _);
                break;
            }
            footer.Skip(type, inlineBool);
        }
        if (order != 3 || reader.Metadata.ColumnChunk(0, 0).ColumnIndexLength == 0)
            throw new InvalidOperationException("Expected the retained INT96_TIMESTAMP_ORDER and its ColumnIndex.");
        var appended = reader.Metadata.ColumnChunk(1, 0);
        if (appended.Statistics.HasMinimum || appended.Statistics.HasMaximum || appended.ColumnIndexLength != 0)
            throw new InvalidOperationException("New INT96 pages must not publish byte-ordered bounds as chronological.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void AppendingDropsRetainedBoundsWithoutColumnOrders(bool ordered)
    {
        // Written by parquet-rs with min_value/max_value and a ColumnIndex, but no column_orders.
        var input = ParquetTestingCorpus.ReadAllBytes("data/data_index_bloom_encoding_with_length.parquet");
        using var discovery = new Plank.Reading.Logical.ParquetReader();
        discovery.Reset(new MemoryStream(input));
        var schema = discovery.Schema;
        if (ordered)
        {
            using var written = new MemoryStream();
            using var writer = schema.CreateWriter(written);
            Append(writer);
            input = written.ToArray();
        }

        using var stream = new MemoryStream();
        stream.Write(input);
        stream.Position = 0;
        using (var appender = schema.CreateAppender(stream))
            Append(appender);

        using var sourceReader = new ParquetFileReader();
        sourceReader.Reset(new MemoryStream(input));
        using var reader = new ParquetFileReader();
        reader.Reset(new MemoryStream(stream.ToArray()));
        var original = sourceReader.Metadata.ColumnChunk(0, 0);
        var retained = reader.Metadata.ColumnChunk(0, 0);
        var appended = reader.Metadata.ColumnChunk(1, 0);
        if (retained.Statistics.HasMinimum != ordered || retained.Statistics.HasMaximum != ordered ||
            retained.ColumnIndexLength != 0 != ordered)
            throw new InvalidOperationException("Only bounds with a declared order may be kept under TYPE_ORDER.");
        if (retained.OffsetIndexOffset != original.OffsetIndexOffset || retained.ValueCount != original.ValueCount ||
            retained.BloomFilterOffset != original.BloomFilterOffset ||
            retained.TotalCompressedSize != original.TotalCompressedSize)
            throw new InvalidOperationException("The retained row group lost metadata unrelated to its bounds.");
        if (!appended.Statistics.HasMinimum || appended.ColumnIndexLength == 0)
            throw new InvalidOperationException("The appended row group should have its own bounds.");

        void Append(ParquetWriter writer)
        {
            var column = writer.CreateSerializedColumn<byte[]>(schema.LeafColumns[0]);
            column.Serialize(["a"u8.ToArray(), "b"u8.ToArray()]);
            writer.StartRowGroup().Write(column);
            writer.CloseFile();
        }
    }

    [Test]
    [Arguments(false, 0)]
    [Arguments(true, 0)]
    [Arguments(false, 1)]
    [Arguments(true, 1)]
    [Arguments(false, 2)]
    [Arguments(true, 2)]
    [Arguments(false, 3)]
    [Arguments(true, 3)]
    public async Task AppendingToLatestChecksIncomingOrderAndBoundary(bool descending, int scenario)
    {
        var path = NewPath();
        try
        {
            var schema = CreateSchema(ParquetPhysicalType.Int32);
            var sorting = new ParquetSortingColumn(0, descending: descending);
            var options = new ParquetWriterOptions { SortingColumns = [sorting] };
            int[] first = descending ? [4, 2] : [1, 3];
            int[] appended = scenario switch
            {
                0 => descending ? [3, 1] : [2, 4], // Sorted input, wrong boundary.
                1 => descending ? [1, 2] : [4, 3], // Correct boundary, unsorted input.
                2 => descending ? [2, 1] : [3, 4], // Equal boundary, sorted input.
                _ => []
            };
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var writer = schema.CreateWriter(stream, options);
                WriteRowGroup(writer, schema, first);
                WriteRowGroup(writer, schema, first);
                writer.CloseFile();
            }
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var writer = schema.CreateAppender(stream, new ParquetAppendOptions
                {
                    AppendToLatestRowGroup = true,
                    WriterOptions = options
                });
                WriteRowGroup(writer, schema, appended);
                WriteRowGroup(writer, schema, first);
                writer.CloseFile();
            }
            await Assert.That(ReadValues(path, schema))
                .IsEquivalentTo(first.Concat(first).Concat(appended).Concat(first).ToArray());
            using var reader = new ParquetFileReader();
            using var readStream = File.OpenRead(path);
            reader.Reset(readStream);
            await Assert.That(reader.Metadata.RowGroupCount).IsEqualTo(3);
            await Assert.That(reader.Metadata.RowGroupSortingColumns(0).ToArray())
                .IsEquivalentTo(new[] { sorting });
            await Assert.That(reader.Metadata.RowGroupSortingColumns(1).Length).IsEqualTo(scenario >= 2 ? 1 : 0);
            await Assert.That(reader.Metadata.RowGroupSortingColumns(2).ToArray())
                .IsEquivalentTo(new[] { sorting });
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task AppendingChecksLexicographicKeysInDeclaredOrder(int scenario)
    {
        var path = NewPath();
        try
        {
            var schema = new ParquetSchema([
                ColumnDefinition.RequiredLeaf("Sequence", ParquetPhysicalType.Int32),
                ColumnDefinition.RequiredLeaf("Id", ParquetPhysicalType.Int32)
            ]);
            var sorting = new[] { new ParquetSortingColumn(1), new ParquetSortingColumn(0, descending: true) };
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var writer = schema.CreateWriter(stream, new ParquetWriterOptions { SortingColumns = [.. sorting] });
                WriteTwoColumns(writer, schema, [20, 10], [1, 1]);
                writer.CloseFile();
            }
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var writer = schema.CreateAppender(stream, new ParquetAppendOptions { AppendToLatestRowGroup = true });
                int[] sequence = scenario switch { 0 => [5, 100, 90], 1 => [15, 100, 90], _ => [5, 90, 100] };
                WriteTwoColumns(writer, schema, sequence, [1, 2, 2]);
                writer.CloseFile();
            }
            using var reader = new ParquetFileReader();
            using var readStream = File.OpenRead(path);
            reader.Reset(readStream);
            await Assert.That(reader.Metadata.RowGroupCount).IsEqualTo(1);
            await Assert.That(reader.Metadata.RowGroups[0].RowCount).IsEqualTo(5UL);
            await Assert.That(reader.Metadata.RowGroupSortingColumns(0).ToArray())
                .IsEquivalentTo(scenario == 0 ? sorting : []);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    static void WriteTwoColumns(ParquetWriter writer, ParquetSchema schema, int[] sequence, int[] ids)
    {
        var first = writer.CreateSerializedColumn<int>(schema.LeafColumns[0]);
        var second = writer.CreateSerializedColumn<int>(schema.LeafColumns[1]);
        first.Serialize(sequence);
        second.Serialize(ids);
        var group = writer.StartRowGroup();
        group.Write(first);
        group.Write(second);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task AppendingHonorsNullPlacementIndependentlyOfDirection(bool descending, bool nullsFirst)
    {
        var schema = new ParquetSchema([ColumnDefinition.OptionalLeaf("Value", ParquetPhysicalType.Int32)]);
        var sorting = new ParquetSortingColumn(0, descending, nullsFirst);
        int?[] numbers = descending ? [3, 2] : [2, 3];
        int?[] nulls = [null, null];
        await CheckAppendedSorting(schema, sorting, nullsFirst ? nulls : numbers,
            nullsFirst ? numbers : nulls, true).ConfigureAwait(false);
        await CheckAppendedSorting(schema, sorting, nullsFirst ? numbers : nulls,
            nullsFirst ? nulls : numbers, false).ConfigureAwait(false);
    }

    [Test]
    public async Task AppendingUsesUnsignedIntegerOrder()
    {
        var schema = new ParquetSchema([ColumnDefinition.RequiredLeaf("Value", ParquetPhysicalType.Int32,
            logicalType: new LogicalType.Int(32, isSigned: false))]);
        await CheckAppendedSorting<int>(schema, new ParquetSortingColumn(0), [int.MaxValue], [int.MinValue], true).ConfigureAwait(false);
        await CheckAppendedSorting<int>(schema, new ParquetSortingColumn(0), [int.MinValue], [int.MaxValue], false).ConfigureAwait(false);
    }

    [Test]
    public async Task AppendingUsesUtf8StringOrder()
    {
        var schema = new ParquetSchema([ColumnDefinition.RequiredLeaf("Value", ParquetPhysicalType.ByteArray,
            logicalType: new LogicalType.String())]);
        // UTF-16 ordinal comparison puts the surrogate pair before U+E000; UTF-8 does not.
        await CheckAppendedSorting<string>(schema, new ParquetSortingColumn(0), ["\uE000"], ["\U00010000"], true).ConfigureAwait(false);
        await CheckAppendedSorting<string>(schema, new ParquetSortingColumn(0), ["\U00010000"], ["\uE000"], false).ConfigureAwait(false);
    }

    [Test]
    public async Task AppendingDropsAmbiguousFloatingOrder()
    {
        var schema = CreateSchema(ParquetPhysicalType.Double);
        await CheckAppendedSorting<double>(schema, new ParquetSortingColumn(0), [1], [2, 3], true).ConfigureAwait(false);
        await CheckAppendedSorting<double>(schema, new ParquetSortingColumn(0), [1], [double.NaN], false).ConfigureAwait(false);
        await CheckAppendedSorting<float>(CreateSchema(ParquetPhysicalType.Float),
            new ParquetSortingColumn(0, descending: true), [3, 2], [1, 0], true).ConfigureAwait(false);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AppendingAcrossSignedZeroPreservesSorting(bool singlePrecision)
    {
        if (singlePrecision)
            await CheckAppendedSorting<float>(CreateSchema(ParquetPhysicalType.Float),
                new ParquetSortingColumn(0, descending: true), [+0.0f], [-0.0f], true).ConfigureAwait(false);
        else
            await CheckAppendedSorting<double>(CreateSchema(ParquetPhysicalType.Double),
                new ParquetSortingColumn(0), [-0.0d], [+0.0d], true).ConfigureAwait(false);
    }

    [Test]
    public async Task AppendingAcrossSignedZeroDropsIncorrectSorting()
    {
        await CheckAppendedSorting<double>(CreateSchema(ParquetPhysicalType.Double),
            new ParquetSortingColumn(0), [+0.0d], [-0.0d], false).ConfigureAwait(false);
    }

    [Test]
    [Arguments(EncodingKind.Plain)]
    [Arguments(EncodingKind.RleDictionary)]
    [Arguments(EncodingKind.ByteStreamSplit)]
    [Arguments(EncodingKind.Alp)]
    public async Task FloatingAppendPreservesFiniteMonotonicOrder(EncodingKind encoding)
    {
        double[][] cases = [
            [-5.5, -1.25, 0.5, 2.75, 8.125],
            [1, 1, 1, 1, 1],
            [-float.MaxValue, -float.Epsilon, 0, float.Epsilon, float.MaxValue],
            [-1, -0.0d, +0.0d, 1, 2],
            Enumerable.Range(0, 2050).Select(i => i / 8.0 - 128).ToArray()
        ];
        foreach (var physicalType in new[] { ParquetPhysicalType.Float, ParquetPhysicalType.Double })
        foreach (var descending in new[] { false, true })
        foreach (var optional in new[] { false, true })
        foreach (var sample in cases)
        {
            var values = descending ? sample.Reverse().ToArray() : sample;
            var schema = new ParquetSchema([
                ColumnDefinition.Leaf("Value", physicalType,
                    new ColumnOptions(repetition: optional ? ParquetRepetition.Optional : ParquetRepetition.Required,
                        encodings: [encoding]))
            ]);
            var sorting = new ParquetSortingColumn(0, descending, nullsFirst: true);
            var options = new ParquetWriterOptions
            {
                SortingColumns = [sorting], Compression = CompressionKind.None,
                TargetDataPageSizeBytes = 256
            };
            var split = values.Length / 2;
            if (physicalType == ParquetPhysicalType.Float)
            {
                var typed = values.Select(v => (float)v).ToArray();
                if (optional)
                    await CheckAppendedSorting<float?>(schema, sorting,
                        new float?[] { null }.Concat(typed[..split].Select(v => (float?)v)).ToArray(),
                        typed[split..].Select(v => (float?)v).ToArray(), true, options, options).ConfigureAwait(false);
                else
                    await CheckAppendedSorting(schema, sorting, typed[..split], typed[split..],
                        true, options, options).ConfigureAwait(false);
            }
            else if (optional)
                await CheckAppendedSorting<double?>(schema, sorting,
                    new double?[] { null }.Concat(values[..split].Select(v => (double?)v)).ToArray(),
                    values[split..].Select(v => (double?)v).ToArray(), true, options, options).ConfigureAwait(false);
            else
                await CheckAppendedSorting(schema, sorting, values[..split], values[split..],
                    true, options, options).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task AppendingDoesNotInventAnOrderForRetainedRows()
    {
        var schema = CreateSchema(ParquetPhysicalType.Int32);
        var ascending = new ParquetSortingColumn(0);
        await CheckAppendedSorting<int>(schema, ascending, [3, 1], [4, 5], false,
            sourceOptions: new ParquetWriterOptions(),
            appendWriterOptions: new ParquetWriterOptions { SortingColumns = [ascending] }).ConfigureAwait(false);
        await CheckAppendedSorting<int>(schema, ascending, [1, 3], [2, 1], false,
            appendWriterOptions: new ParquetWriterOptions { SortingColumns = [new ParquetSortingColumn(0, descending: true)] }).ConfigureAwait(false);
    }

    static async Task CheckAppendedSorting<T>(ParquetSchema schema, ParquetSortingColumn sorting,
        T[] retained, T[] incoming, bool expectedSorting,
        ParquetWriterOptions? sourceOptions = null, ParquetWriterOptions? appendWriterOptions = null)
    {
        var path = NewPath();
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var writer = schema.CreateWriter(stream, sourceOptions ?? new ParquetWriterOptions { SortingColumns = [sorting] });
                var column = writer.CreateSerializedColumn<T>(schema.LeafColumns[0]);
                column.Serialize(retained);
                writer.StartRowGroup().Write(column);
                writer.CloseFile();
            }
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var writer = schema.CreateAppender(stream, new ParquetAppendOptions
                {
                    AppendToLatestRowGroup = true,
                    WriterOptions = appendWriterOptions ?? ParquetWriterOptions.Default
                });
                var column = writer.CreateSerializedColumn<T>(schema.LeafColumns[0]);
                column.Serialize(incoming);
                writer.StartRowGroup().Write(column);
                writer.CloseFile();
            }
            using var reader = new ParquetFileReader();
            using var readStream = File.OpenRead(path);
            reader.Reset(readStream);
            await Assert.That(reader.Metadata.RowGroupCount).IsEqualTo(1);
            await Assert.That(reader.Metadata.RowGroups[0].RowCount).IsEqualTo((ulong)(retained.Length + incoming.Length));
            await Assert.That(reader.Metadata.RowGroupSortingColumns(0).Length).IsEqualTo(expectedSorting ? 1 : 0);
            if (typeof(T) != typeof(string))
            {
                using var logicalReader = schema.CreateReader(new MemoryStream(File.ReadAllBytes(path)));
                var actual = new List<T>();
                foreach (var buffer in logicalReader.RowGroups[0].Column<T>(0))
                    actual.AddRange(buffer.Values);
                await Assert.That(actual.ToArray()).IsEquivalentTo(retained.Concat(incoming).ToArray());
            }
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Test]
    public async Task ClosingWithoutAppendingPreservesSortingDeclaration()
    {
        var path = NewPath();
        try
        {
            var schema = CreateSchema(ParquetPhysicalType.Int32);
            var sorting = new ParquetSortingColumn(0);
            WriteNewFile(path, schema, [1, 3], new ParquetWriterOptions { SortingColumns = [sorting] });
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var writer = schema.CreateAppender(stream, new ParquetAppendOptions
                {
                    AppendToLatestRowGroup = true
                });
                writer.CloseFile();
            }
            using var reader = new ParquetFileReader();
            using var readStream = File.OpenRead(path);
            reader.Reset(readStream);
            await Assert.That(reader.Metadata.RowGroupSortingColumns(0).ToArray())
                .IsEquivalentTo(new[] { sorting });
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Test]
    public async Task AppendsValuesToLatestRowGroup()
    {
        var path = NewPath();
        try
        {
            var schema = CreateSchema(ParquetPhysicalType.Int32);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var writer = schema.CreateWriter(stream);
                WriteRowGroup(writer, schema, [1, 2]);
                WriteRowGroup(writer, schema, [3, 4]);
                writer.CloseFile();
            }

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var writer = schema.CreateAppender(stream, new ParquetAppendOptions
                {
                    AppendToLatestRowGroup = true
                });
                WriteRowGroup(writer, schema, [5, 6]);
                writer.CloseFile();
            }

            await Assert.That(ReadValues(path, schema)).IsEquivalentTo([1, 2, 3, 4, 5, 6]);
            using var reader = new ParquetFileReader();
            using var readStream = File.OpenRead(path);
            reader.Reset(readStream);
            await Assert.That(reader.Metadata.RowGroupCount).IsEqualTo(2);
            await Assert.That(reader.Metadata.RowGroups[0].RowCount).IsEqualTo(2UL);
            await Assert.That(reader.Metadata.RowGroups[1].RowCount).IsEqualTo(4UL);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Test]
    public async Task ClosingWithoutWritingPreservesLatestRowGroup()
    {
        var path = NewPath();
        try
        {
            var schema = CreateSchema(ParquetPhysicalType.Int32);
            WriteNewFile(path, schema, [1, 2, 3], ParquetWriterOptions.Default);

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var writer = schema.CreateAppender(stream, new ParquetAppendOptions
                {
                    AppendToLatestRowGroup = true
                });
                writer.CloseFile();
            }

            await Assert.That(ReadValues(path, schema)).IsEquivalentTo([1, 2, 3]);
            using var reader = new ParquetFileReader();
            using var readStream = File.OpenRead(path);
            reader.Reset(readStream);
            await Assert.That(reader.Metadata.RowGroupCount).IsEqualTo(1);
            await Assert.That(reader.Metadata.RowGroups[0].RowCount).IsEqualTo(3UL);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Test]
    public async Task AppendingTypedTimesPreservesRetainedNanoseconds()
    {
        var schema = new ParquetSchema([
            ColumnDefinition.RequiredLeaf("Timestamp", ParquetPhysicalType.Int64,
                logicalType: new LogicalType.Timestamp(TimeUnit.Nanos, IsAdjustedToUtc: true)),
            ColumnDefinition.OptionalLeaf("Time", ParquetPhysicalType.Int64,
                logicalType: new LogicalType.Time(TimeUnit.Nanos, IsAdjustedToUtc: false))
        ]);
        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream))
        {
            var timestamp = writer.CreateSerializedColumn<long>(schema.LeafColumns[0]);
            var time = writer.CreateSerializedColumn<long?>(schema.LeafColumns[1]);
            timestamp.Serialize([-150L, 1L]);
            time.Serialize([null, 149L]);
            var group = writer.StartRowGroup();
            group.Write(timestamp);
            group.Write(time);
            writer.CloseFile();
        }

        using var appendStream = new MemoryStream();
        appendStream.Write(stream.ToArray());
        appendStream.Position = 0;
        using (var writer = schema.CreateAppender(appendStream, new ParquetAppendOptions { AppendToLatestRowGroup = true }))
        {
            var timestamp = writer.CreateSerializedColumn<DateTime>(schema.LeafColumns[0]);
            var time = writer.CreateSerializedColumn<TimeOnly?>(schema.LeafColumns[1]);
            timestamp.Serialize([DateTime.UnixEpoch.AddTicks(2)]);
            time.Serialize([new TimeOnly(2)]);
            var group = writer.StartRowGroup();
            group.Write(timestamp);
            group.Write(time);
            writer.CloseFile();
        }

        using var readStream = new MemoryStream(appendStream.ToArray());
        using var reader = schema.CreateReader(readStream);
        await Assert.That(reader.RowGroups.Count).IsEqualTo(1);
        var timestamps = new List<long>();
        foreach (var buffer in reader.RowGroups[0].Column<long>(0))
            timestamps.AddRange(buffer.Values.ToArray());
        var times = new List<long?>();
        foreach (var buffer in reader.RowGroups[0].Column<long?>(1))
            times.AddRange(buffer.Values.ToArray());
        await Assert.That(timestamps.ToArray()).IsEquivalentTo([-150L, 1L, 200L]);
        await Assert.That(times.ToArray()).IsEquivalentTo(new long?[] { null, 149L, 200L });
    }

    [Test]
    public async Task AppendedNullableTimestampsKeepOffsetsNullsAndSubtickValues()
    {
        var timestamp = new LogicalType.Timestamp(TimeUnit.Nanos, IsAdjustedToUtc: true);
        var schema = new ParquetSchema([
            ColumnDefinition.OptionalLeaf("Utc", ParquetPhysicalType.Int64, logicalType: timestamp),
            ColumnDefinition.OptionalLeaf("Offset", ParquetPhysicalType.Int64, logicalType: timestamp)
        ]);
        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream))
        {
            var group = writer.StartRowGroup();
            foreach (var leaf in schema.LeafColumns)
            {
                var values = writer.CreateSerializedColumn<long?>(leaf);
                values.Serialize([-1, null]);
                group.Write(values);
            }
            writer.CloseFile();
        }

        using var appended = new MemoryStream();
        appended.Write(stream.ToArray());
        appended.Position = 0;
        using (var writer = schema.CreateAppender(appended, new ParquetAppendOptions { AppendToLatestRowGroup = true }))
        {
            var utc = writer.CreateSerializedColumn<DateTime?>(schema.LeafColumns[0]);
            var offset = writer.CreateSerializedColumn<DateTimeOffset?>(schema.LeafColumns[1]);
            utc.Serialize([null, DateTime.UnixEpoch.AddTicks(2)]);
            offset.Serialize([null, DateTimeOffset.UnixEpoch.AddTicks(2).ToOffset(TimeSpan.FromHours(3))]);
            var group = writer.StartRowGroup();
            group.Write(utc);
            group.Write(offset);
            writer.CloseFile();
        }

        using var reader = schema.CreateReader(new MemoryStream(appended.ToArray()));
        for (var i = 0; i < 2; i++)
        {
            var values = new List<long?>();
            foreach (var buffer in reader.RowGroups[0].Column<long?>(i))
                values.AddRange(buffer.Values.ToArray());
            await Assert.That(values.ToArray()).IsEquivalentTo(new long?[] { -1, null, null, 200 });
        }
    }

    [Test]
    public async Task AppendsDecodedOptionalStringsToLatestRowGroup()
    {
        var path = NewPath();
        var schema = new ParquetSchema([
            ColumnDefinition.OptionalLeaf("Value", ParquetPhysicalType.ByteArray,
                logicalType: new LogicalType.String())
        ]);
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var writer = schema.CreateWriter(stream);
                WriteStringRowGroup(writer, schema, ["alpha", null]);
                writer.CloseFile();
            }

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var writer = schema.CreateAppender(stream, new ParquetAppendOptions
                {
                    AppendToLatestRowGroup = true
                });
                WriteStringRowGroup(writer, schema, ["omega"]);
                writer.CloseFile();
            }

            var values = new List<string?>();
            using var readStream = File.OpenRead(path);
            using var reader = schema.CreateReader(readStream);
            foreach (var rowGroup in reader.RowGroups)
                foreach (var buffer in rowGroup.Column<byte>(0))
                    for (var i = 0; i < buffer.Count; i++)
                        values.Add(buffer.IsNull(i) ? null : Encoding.UTF8.GetString(buffer.GetValue(i)));

            await Assert.That(values).IsEquivalentTo(["alpha", null, "omega"]);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Test]
    public async Task ReopensFileAndAppendsRowGroups()
    {
        var path = NewPath();
        try
        {
            var schema = CreateSchema(ParquetPhysicalType.Int32);
            WriteNewFile(path, schema, [1, 2], new ParquetWriterOptions
            {
                CreatedBy = "initial-writer",
                KeyValueMetadata = [new ParquetKeyValueMetadata("initial", "yes")]
            });

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var writer = schema.CreateAppender(stream, new ParquetAppendOptions
                {
                    WriterOptions = new ParquetWriterOptions
                    {
                        KeyValueMetadata = [new ParquetKeyValueMetadata("appended", "yes")]
                    }
                });
                WriteRowGroup(writer, schema, [3, 4, 5]);
                writer.CloseFile();
            }

            await Assert.That(ReadValues(path, schema)).IsEquivalentTo([1, 2, 3, 4, 5]);
            using var physicalReader = new ParquetFileReader();
            using var readStream = File.OpenRead(path);
            physicalReader.Reset(readStream);
            var metadata = physicalReader.Metadata;
            await Assert.That(metadata.RowGroupCount).IsEqualTo(2);
            await Assert.That(Encoding.UTF8.GetString(metadata.CreatedByUtf8)).IsEqualTo("initial-writer");
            await Assert.That(metadata.KeyValueMetadataCount).IsEqualTo(2);
            await Assert.That(Encoding.UTF8.GetString(metadata.KeyValueMetadataKeyUtf8(1))).IsEqualTo("appended");

            using var parquetSharpReader = new ParquetSharp.ParquetFileReader(path);
            await Assert.That(parquetSharpReader.FileMetaData.NumRowGroups).IsEqualTo(2);
            await Assert.That(parquetSharpReader.FileMetaData.NumRows).IsEqualTo(5L);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Test]
    public async Task SchemaMismatchDoesNotModifyFile()
    {
        var path = NewPath();
        try
        {
            var schema = CreateSchema(ParquetPhysicalType.Int32);
            WriteNewFile(path, schema, [1, 2], ParquetWriterOptions.Default);
            var before = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            var mismatchedSchema = CreateSchema(ParquetPhysicalType.Int64);

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await Task.Run(() => mismatchedSchema.CreateAppender(stream)).ConfigureAwait(false));

            var after = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            await Assert.That(after).IsEquivalentTo(before);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Test]
    public async Task ExistingMetadataCanBeReplaced()
    {
        var path = NewPath();
        try
        {
            var schema = CreateSchema(ParquetPhysicalType.Int32);
            WriteNewFile(path, schema, [1], new ParquetWriterOptions
            {
                CreatedBy = "old",
                KeyValueMetadata = [new ParquetKeyValueMetadata("old", "value")]
            });

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var writer = schema.CreateAppender(stream, new ParquetAppendOptions
                {
                    PreserveExistingMetadata = false,
                    WriterOptions = new ParquetWriterOptions
                    {
                        CreatedBy = "new",
                        KeyValueMetadata = [new ParquetKeyValueMetadata("new", "value")]
                    }
                });
                writer.CloseFile();
            }

            using var reader = new ParquetFileReader();
            using var readStream = File.OpenRead(path);
            reader.Reset(readStream);
            await Assert.That(Encoding.UTF8.GetString(reader.Metadata.CreatedByUtf8)).IsEqualTo("new");
            await Assert.That(reader.Metadata.KeyValueMetadataCount).IsEqualTo(1);
            await Assert.That(Encoding.UTF8.GetString(reader.Metadata.KeyValueMetadataKeyUtf8(0))).IsEqualTo("new");
            await Assert.That(ReadValues(path, schema)).IsEquivalentTo([1]);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    static void WriteNewFile(string path, ParquetSchema schema, int[] values, ParquetWriterOptions options)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var writer = schema.CreateWriter(stream, options);
        WriteRowGroup(writer, schema, values);
        writer.CloseFile();
    }

    static void WriteRowGroup(ParquetWriter writer, ParquetSchema schema, int[] values)
    {
        var column = writer.CreateSerializedColumn<int>(schema.LeafColumns[0]);
        column.Serialize(values);
        writer.StartRowGroup().Write(column);
    }

    static void WriteStringRowGroup(ParquetWriter writer, ParquetSchema schema, string?[] values)
    {
        var column = writer.CreateSerializedColumn<string>(schema.LeafColumns[0]);
        column.Serialize(values!);
        writer.StartRowGroup().Write(column);
    }

    static int[] ReadValues(string path, ParquetSchema schema)
    {
        using var stream = File.OpenRead(path);
        using var reader = schema.CreateReader(stream);
        var values = new List<int>();
        foreach (var rowGroup in reader.RowGroups)
            foreach (var buffer in rowGroup.Column<int>(0))
                values.AddRange(buffer.Values);
        return values.ToArray();
    }

    static ParquetSchema CreateSchema(ParquetPhysicalType physicalType)
        => new([
            ColumnDefinition.Leaf("Value", physicalType,
                new ColumnOptions(encodings: ImmutableArray.Create(EncodingKind.Plain)))
        ]);

    static string NewPath()
        => Path.Combine(Path.GetTempPath(), $"plank-append-{Guid.NewGuid():N}.parquet");
}

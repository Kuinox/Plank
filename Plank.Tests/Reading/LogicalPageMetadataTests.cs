using System.Buffers.Binary;
using System.Collections.Immutable;
using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Reading.Logical.Internal;
using Plank.Reading.Physical;
using Plank.Schema;
using Plank.Writing;
using Plank.Writing.PageStrategy;

namespace Plank.Tests.Reading;

internal sealed class LogicalPageMetadataTests
{
    static readonly ParquetPagePruner _containsFour =
        static (in ParquetDataPageMetadata page) => ContainsInt32(in page, 4);

    static readonly ParquetPagePruner _rejectAll =
        static (in ParquetDataPageMetadata _) => false;

    static readonly ParquetPagePruner _throw =
        static (in ParquetDataPageMetadata _) => throw new InvalidOperationException("pruner failed");

    [Test]
    public void UnknownNullCountPreservesPageBoundsAndNeighborCounts()
    {
        var (schema, bytes) = CreateFile();
        using var physical = new ParquetFileReader();
        physical.Reset(new MemoryReadSource(bytes));
        var chunk = physical.Metadata.ColumnChunk(0, 0);
        var index = bytes.AsSpan(checked((int)chunk.ColumnIndexOffset), checked((int)chunk.ColumnIndexLength));
        var compact = new CompactProtocolReader(index);
        compact.BeginRootStruct();
        while (compact.TryReadFieldHeader(out var field, out var type, out var inlineBool))
        {
            if (field == 5)
            {
                var (count, elementType) = compact.ReadListHeader(type);
                var offset = compact.Offset;
                if (count != 3 || compact.ReadI64(elementType) != 0)
                    throw new InvalidOperationException("Expected three pages with zero null counts.");
                index[offset] = 1; // ZigZag-encoded -1.
                break;
            }
            compact.Skip(type, inlineBool);
        }

        using var reader = schema.CreateReader(new MemoryStream(bytes));
        using var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();
        var first = pages[0].Statistics;
        if (first.NullCount is not null || pages[1].Statistics.NullCount != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(first.Minimum) != 1 ||
            BinaryPrimitives.ReadInt32LittleEndian(first.Maximum) != 2)
            throw new InvalidOperationException("A missing null count affected independent page statistics.");
    }

    /// <remarks>
    /// parquet-mr writes -1 ("unknown") into the column index null_counts when statistics are disabled, as in the
    /// parquet-testing checksum files. Rejecting the whole index made every pruned scan of such a file fail.
    /// </remarks>
    [Test]
    public async Task UnknownColumnIndexNullCountsAreExposedAsUnknown()
    {
        if (!ParquetTesting.ParquetTestingCorpus.IsAvailable)
            throw new InvalidOperationException(ParquetTesting.ParquetTestingCorpus.MissingMessage);
        var bytes = ParquetTesting.ParquetTestingCorpus.ReadAllBytes("data/datapage_v1-uncompressed-checksum.parquet");
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(bytes, writable: false), static (in ParquetDataPageMetadata _) => true);

        var pages = 0;
        using (var metadata = reader.RowGroups[0].GetColumnMetadata(0).OpenPages())
            foreach (var page in metadata)
            {
                if (page.Statistics.NullCount is not null)
                    throw new InvalidOperationException("A -1 null count must be reported as unknown.");
                pages++;
            }
        var values = 0;
        foreach (var buffer in reader.RowGroups[0].Column<int>(0))
            values += buffer.Values.Length;

        await Assert.That(pages).IsGreaterThan(0);
        await Assert.That(values).IsEqualTo(5120);
    }

    [Test]
    public void ExposesColumnAndPageStatistics()
    {
        var (schema, bytes) = CreateFile();
        using var reader = schema.CreateReader(new MemoryStream(bytes));
        var column = reader.RowGroups[0].Column<int>(schema.LeafColumns[0]);
        var metadata = column.Metadata;
        var statistics = metadata.Statistics;

        if (metadata.ValueCount != 6 ||
            !metadata.HasColumnIndex ||
            !metadata.HasOffsetIndex ||
            BinaryPrimitives.ReadInt32LittleEndian(statistics.Minimum) != 1 ||
            BinaryPrimitives.ReadInt32LittleEndian(statistics.Maximum) != 6 ||
            statistics.NullCount != 0)
            throw new InvalidOperationException("Column metadata did not match the written statistics.");

        using var pages = metadata.OpenPages();
        if (pages.Count != 3 ||
            pages[0].FirstRowIndex != 0 ||
            pages[0].RowCount != 2 ||
            BinaryPrimitives.ReadInt32LittleEndian(pages[1].Statistics.Minimum) != 3 ||
            BinaryPrimitives.ReadInt32LittleEndian(pages[1].Statistics.Maximum) != 4)
            throw new InvalidOperationException("Page metadata did not match the written indexes.");

        var enumerated = 0;
        foreach (var page in pages)
        {
            if (page.PageOrdinal != enumerated)
                throw new InvalidOperationException("Page metadata enumeration returned an unexpected ordinal.");
            enumerated++;
        }
        if (enumerated != 3)
            throw new InvalidOperationException("Page metadata enumeration returned an unexpected count.");
    }

    /// <remarks>
    /// Plank's writer emits no page-header statistics, so every fixture and every
    /// fuzz seed in this repository had headers without them and the probe that
    /// reads a header back was never given one. Arrow writes them whenever
    /// statistics are on, and reaches the probe whenever the page index is off —
    /// with an offset index in the file the reader takes each page's bounds from
    /// it and never parses a header speculatively.
    /// </remarks>
    [Test]
    [Arguments(WriterKind.Int32)]
    [Arguments(WriterKind.String)]
    [Arguments(WriterKind.Double)]
    public async Task OpensPageHeadersCarryingStatisticsFromAnotherWriter(WriterKind kind)
    {
        var bytes = CreateArrowFileWithHeaderStatistics(kind);
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(bytes, writable: false));

        using var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();

        await Assert.That(pages.Count).IsEqualTo(1);
        await Assert.That(pages[0].Statistics.Minimum.Length).IsGreaterThan(0);
        await Assert.That(pages[0].Statistics.Maximum.Length).IsGreaterThan(0);
    }

    /// <remarks>
    /// The metadata API is not the only way in. A pruner makes an ordinary read
    /// take the same path, because the enumerator has to know each page's bounds
    /// before it can decide to skip one.
    /// </remarks>
    [Test]
    public async Task PrunedReadOfAnotherWriterHeaderStatisticsReturnsEveryValue()
    {
        var bytes = CreateArrowFileWithHeaderStatistics(WriterKind.Int32);
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(bytes, writable: false),
            static (in ParquetDataPageMetadata _) => true);

        var values = new List<int>();
        foreach (var buffer in reader.RowGroups[0].Column<int>(reader.Schema.LeafColumns[0]))
            values.AddRange(buffer.Values.ToArray());

        await Assert.That(values).IsEquivalentTo(new[] { 1, 2, 3, 4, 5, 6, 7, 8 });
    }

    /// <remarks>
    /// Arrow C++ (pyarrow too, with dictionary encoding, small pages and a page index) can put an empty data page
    /// in a repeated column that shares the next page's first_row_index, so it covers no rows. Any reader-level
    /// pruner sends nested columns through the page metadata, so rejecting it failed the whole scan.
    /// </remarks>
    [Test]
    public async Task EmptyArrowDataPageSharingFirstRowIndexIsReadThroughPageMetadata()
    {
        var bytes = CreateArrowListFileWithEmptyDataPage();
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(bytes, writable: false), static (in ParquetDataPageMetadata _) => true);

        ulong rows = 0;
        var emptyPages = 0;
        using (var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages())
            foreach (var page in pages)
            {
                rows += page.RowCount ?? 0;
                if (page.RowCount == 0)
                    emptyPages++;
            }
        if (emptyPages == 0)
            throw new InvalidOperationException("The Arrow fixture no longer contains an empty data page.");

        var values = new List<int>();
        foreach (var buffer in reader.RowGroups[0].NestedColumn<int>(0))
            values.AddRange(buffer.Values.Values.ToArray());

        await Assert.That(rows).IsEqualTo(5UL);
        await Assert.That(values).IsEquivalentTo(new[] { 0, 0, 1, 1, 2, 2, 3, 3, 4, 4 });
    }

    /// <remarks>Without a page index, row positions come from DataPageV2 headers; num_rows 0 is a real count there.</remarks>
    [Test]
    public async Task EmptyArrowDataPageV2KeepsLaterPageRowPositionsWithoutPageIndex()
    {
        var bytes = CreateArrowListFileWithEmptyDataPage(pageIndex: false);
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(bytes, writable: false), static (in ParquetDataPageMetadata _) => true);

        ulong expectedFirst = 0;
        var emptyPages = 0;
        using (var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages())
            foreach (var page in pages)
            {
                if (page.FirstRowIndex != expectedFirst || page.RowCount is not { } rowCount)
                    throw new InvalidOperationException(
                        $"Page {page.PageOrdinal} starts at {page.FirstRowIndex?.ToString() ?? "unknown"} with " +
                        $"{page.RowCount?.ToString() ?? "unknown"} rows; expected row {expectedFirst}.");
                if (rowCount == 0)
                    emptyPages++;
                expectedFirst += rowCount;
            }
        if (emptyPages == 0)
            throw new InvalidOperationException("The Arrow fixture no longer contains an empty data page.");

        await Assert.That(expectedFirst).IsEqualTo(5UL);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void PruningOnlyEmptyPagesPreservesChunkValidation(bool pageIndex)
    {
        var bytes = CreateArrowListFileWithEmptyDataPage(pageIndex);
        using var logical = new ParquetReader();
        logical.Reset(new MemoryStream(bytes));
        using var physical = new ParquetFileReader();
        physical.Reset(new MemoryReadSource(bytes));
        using var metadata = PageMetadataReader.OpenHandle(physical, 0, 0, logical.Schema.LeafColumns[0],
            physical.Metadata.RowGroup(0).RowCount);
        var skipped = 0;
        using var cursor = physical.OpenPages(0, 0, metadata, (in ParquetDataPageMetadata page) =>
        {
            if (page.RowCount != 0)
                return true;
            skipped++;
            return false;
        });
        while (cursor.MoveNext()) { }
        if (skipped == 0 || cursor.SkippedDataPage)
            throw new InvalidOperationException("Skipping empty pages must preserve first-entry and value-count validation.");
    }

    static byte[] CreateArrowListFileWithEmptyDataPage(bool pageIndex = true)
    {
        var element = new ParquetSharp.Schema.PrimitiveNode("element", ParquetSharp.Repetition.Required,
            ParquetSharp.LogicalType.None(), ParquetSharp.PhysicalType.Int32);
        using var list = new ParquetSharp.Schema.GroupNode("values", ParquetSharp.Repetition.Required,
            [new ParquetSharp.Schema.GroupNode("list", ParquetSharp.Repetition.Repeated, [element])],
            ParquetSharp.LogicalType.List());
        using var root = new ParquetSharp.Schema.GroupNode("schema", ParquetSharp.Repetition.Required, [list]);
        // V1 pages with a page index, or V2 pages whose headers carry the row counts instead.
        using var builder = new ParquetSharp.WriterPropertiesBuilder()
            .Compression(ParquetSharp.Compression.Uncompressed)
            .EnableDictionary()
            .DataPagesize(1)
            .WriteBatchSize(1);
        if (pageIndex)
            builder.EnableWritePageIndex().DataPageVersion(ParquetSharp.ParquetDataPageVersion.V1);
        else
            builder.DisableWritePageIndex().DataPageVersion(ParquetSharp.ParquetDataPageVersion.V2);
        using var properties = builder.Build();
        using var stream = new MemoryStream();
        using (var writer = new ParquetSharp.ParquetFileWriter(stream, root, properties, null, leaveOpen: true))
        {
            using (var rowGroup = writer.AppendRowGroup())
            using (var column = (ParquetSharp.ColumnWriter<int>)rowGroup.NextColumn())
            {
                // Five rows of [r, r].
                short[] definitions = [1, 1, 1, 1, 1, 1, 1, 1, 1, 1];
                short[] repetitions = [0, 1, 0, 1, 0, 1, 0, 1, 0, 1];
                column.WriteBatch(10, definitions, repetitions, [0, 0, 1, 1, 2, 2, 3, 3, 4, 4]);
            }

            writer.Close();
        }

        return stream.ToArray();
    }

    public enum WriterKind
    {
        Int32,
        String,
        Double
    }

    // Statistics on and the page index off is the combination that produces a
    // header the reader has to parse without knowing its length, with a min and
    // a max inside it. Arrow writes a page index by default, which routes around
    // that path entirely.
    static byte[] CreateArrowFileWithHeaderStatistics(WriterKind kind)
    {
        using var stream = new MemoryStream();
        using var properties = new ParquetSharp.WriterPropertiesBuilder()
            .Compression(ParquetSharp.Compression.Uncompressed)
            .EnableStatistics()
            .DisableWritePageIndex()
            .Build();
        ParquetSharp.Column column = kind switch
        {
            WriterKind.Int32 => new ParquetSharp.Column<int>("value"),
            WriterKind.String => new ParquetSharp.Column<string?>("value"),
            _ => new ParquetSharp.Column<double>("value")
        };

        using (var writer = new ParquetSharp.ParquetFileWriter(stream, [column], null, properties, null,
            leaveOpen: true))
        {
            using (var rowGroup = writer.AppendRowGroup())
            using (var columnWriter = rowGroup.NextColumn())
                switch (kind)
                {
                    case WriterKind.Int32:
                        columnWriter.LogicalWriter<int>().WriteBatch([1, 2, 3, 4, 5, 6, 7, 8]);
                        break;
                    case WriterKind.String:
                        columnWriter.LogicalWriter<string?>()
                            .WriteBatch(["alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel"]);
                        break;
                    default:
                        columnWriter.LogicalWriter<double>().WriteBatch([1.5, 2.5, 3.5, 4.5, 5.5, 6.5, 7.5, 8.5]);
                        break;
                }

            writer.Close();
        }

        return stream.ToArray();
    }

    [Test]
    public async Task ReaderLevelPrunerSkipsRejectedPages()
    {
        var (schema, bytes) = CreateFile();
        using var reader = schema.CreateReader(new MemoryStream(bytes), pagePruner: _containsFour);

        var values = ReadValues(reader.RowGroups[0].Column<int>(schema.LeafColumns[0]));

        await Assert.That(values).IsEquivalentTo([3, 4]);
    }

    [Test]
    public async Task ResetWithoutPrunerClearsPreviousPolicy()
    {
        var (schema, bytes) = CreateFile();
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(bytes), _rejectAll);
        await Assert.That(ReadValues(reader.RowGroups[0].Column<int>(0))).IsEmpty();

        reader.Reset(new MemoryStream(bytes));

        await Assert.That(ReadValues(reader.RowGroups[0].Column<int>(0)))
            .IsEquivalentTo([1, 2, 3, 4, 5, 6]);
    }

    [Test]
    public void InspectionDoesNotReadColumnPayloads()
    {
        var (schema, bytes) = CreateFile();
        using var physicalReader = new ParquetFileReader();
        physicalReader.Reset(new MemoryReadSource(bytes));
        var chunk = physicalReader.Metadata.ColumnChunk(0, 0);
        var source = new TrackingReadSource(bytes);
        using var reader = schema.CreateReader(source);
        source.Clear();

        using var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();
        for (var i = 0; i < pages.Count; i++)
            _ = pages[i].Statistics.Minimum.Length;

        source.AssertDoesNotOverlap(chunk.ChunkOffset, chunk.TotalCompressedSize,
            "Metadata inspection read bytes from the column chunk.");
    }

    [Test]
    public async Task PruningReadsOnlyAcceptedDataPages()
    {
        var (schema, bytes) = CreateFile();
        var pageOffsets = new ulong[3];
        var pageSizes = new uint[3];
        using (var planningReader = schema.CreateReader(new MemoryStream(bytes)))
        using (var pages = planningReader.RowGroups[0].GetColumnMetadata(0).OpenPages())
            for (var i = 0; i < pages.Count; i++)
            {
                pageOffsets[i] = pages[i].Offset;
                pageSizes[i] = pages[i].CompressedSize;
            }

        var source = new TrackingReadSource(bytes);
        using var reader = schema.CreateReader(source, pagePruner: _containsFour);
        source.Clear();

        var values = ReadValues(reader.RowGroups[0].Column<int>(0));

        await Assert.That(values).IsEquivalentTo([3, 4]);
        source.AssertDoesNotOverlap(pageOffsets[0], pageSizes[0],
            "Pruning read bytes from the first rejected data page.");
        source.AssertDoesNotOverlap(pageOffsets[2], pageSizes[2],
            "Pruning read bytes from the last rejected data page.");
    }

    [Test]
    public void RejectingEveryPageDoesNotLoadTheColumnChunk()
    {
        var (schema, bytes) = CreateFile();
        using var physicalReader = new ParquetFileReader();
        physicalReader.Reset(new MemoryReadSource(bytes));
        var chunk = physicalReader.Metadata.ColumnChunk(0, 0);
        var source = new TrackingReadSource(bytes);
        using var reader = schema.CreateReader(source, pagePruner: _rejectAll);
        source.Clear();

        if (ReadValues(reader.RowGroups[0].Column<int>(0)).Length != 0)
            throw new InvalidOperationException("The reject-all pruner returned values.");

        source.AssertDoesNotOverlap(chunk.ChunkOffset, chunk.TotalCompressedSize,
            "Rejecting every data page still loaded the column chunk.");
    }

    [Test]
    public void HeaderFallbackExposesPagesWithoutIndexes()
    {
        var (schema, bytes) = CreateFile(writePageIndexes: false);
        using var reader = schema.CreateReader(new MemoryStream(bytes));
        var metadata = reader.RowGroups[0].GetColumnMetadata(schema.LeafColumns[0]);
        if (metadata.HasColumnIndex || metadata.HasOffsetIndex)
            throw new InvalidOperationException("The fallback fixture unexpectedly contains page indexes.");

        using var pages = metadata.OpenPages();
        if (pages.Count != 3 ||
            pages[0].Offset == 0 ||
            pages[0].RowCount != 2 ||
            pages[1].FirstRowIndex != 2 ||
            pages[2].FirstRowIndex != 4 ||
            pages[0].Statistics.NullCount != 0)
            throw new InvalidOperationException("Page-header fallback returned unexpected metadata.");
    }

    [Test]
    public void HeaderFallbackInspectionReadsOnlyHeaders()
    {
        var (schema, bytes) = CreateFile(writePageIndexes: false);
        using var physicalReader = new ParquetFileReader();
        physicalReader.Reset(new MemoryReadSource(bytes));
        var chunk = physicalReader.Metadata.ColumnChunk(0, 0);
        var source = new TrackingReadSource(bytes);
        using var reader = schema.CreateReader(source);
        source.Clear();

        using var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();

        source.AssertChunkReadsAreHeaders(chunk.ChunkOffset, chunk.TotalCompressedSize, pages);
    }

    [Test]
    public void HeaderFallbackProbesWithoutExceptions()
    {
        // Reading only header bytes means parsing many prefixes of each header. Each used to cost a thrown
        // CompactProtocolTruncatedException, which made header-scanned page metadata ~0.2 ms per page.
        var (schema, bytes) = CreateFile(writePageIndexes: false);
        using var reader = schema.CreateReader(new MemoryReadSource(bytes));
        var thread = Environment.CurrentManagedThreadId;
        var exceptions = 0;
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> count = (_, _) =>
        {
            if (Environment.CurrentManagedThreadId == thread)
                exceptions++;
        };
        AppDomain.CurrentDomain.FirstChanceException += count;
        try
        {
            using var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();
            if (pages.Count < 2)
                throw new InvalidOperationException("The fixture must have several pages.");
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= count;
        }

        if (exceptions != 0)
            throw new InvalidOperationException($"Probing page headers threw {exceptions} exceptions.");
    }

    [Test]
    public void PageCollectionRejectsAccessAfterDisposal()
    {
        var (schema, bytes) = CreateFile();
        using var reader = schema.CreateReader(new MemoryStream(bytes));
        var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();
        pages.Dispose();

        try
        {
            _ = pages[0];
            throw new InvalidOperationException("Disposed page metadata remained accessible.");
        }
        catch (ObjectDisposedException)
        {
        }
    }

    [Test]
    public void ResetInvalidatesColumnMetadataButNotAnOwnedPageCollection()
    {
        var (schema, bytes) = CreateFile();
        using var reader = schema.CreateReader(new MemoryStream(bytes));
        var metadata = reader.RowGroups[0].GetColumnMetadata(0);
        using var pages = metadata.OpenPages();

        reader.Reset(new MemoryStream(bytes));

        if (pages[0].PageOrdinal != 0)
            throw new InvalidOperationException("Reset invalidated an independently owned page collection.");
        try
        {
            _ = metadata.ValueCount;
            throw new InvalidOperationException("Reset did not invalidate the footer metadata view.");
        }
        catch (ArgumentException)
        {
        }
    }

    [Test]
    [Arguments("duplicate")]
    [Arguments("trailing")]
    [Arguments("negative offset")]
    [Arguments("negative size")]
    [Arguments("negative row")]
    public void ReaderAndMergerRejectSameInvalidOffsetIndex(string defect)
    {
        var (schema, bytes) = CreateFile(values: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
        using var physical = new ParquetFileReader();
        physical.Reset(new MemoryReadSource(bytes));
        var chunk = physical.Metadata.ColumnChunk(0, 0);
        var index = new List<byte> { 0x19, 0x5c }; // page_locations: five structs
        for (var i = 0; i < 5; i++)
            index.AddRange([0x16, (byte)(i == 0 && defect == "negative offset" ? 1 : 0),
                0x15, (byte)(i == 0 && defect == "negative size" ? 1 : 2),
                0x16, (byte)(i == 0 && defect == "negative row" ? 1 : 0), 0]);
        if (defect == "duplicate")
            index.AddRange([0x09, 0x02, 0x0c]); // explicit field 1, empty struct list
        index.Add(0);
        if (index.Count > chunk.OffsetIndexLength || defect == "trailing" && index.Count == chunk.OffsetIndexLength)
            throw new InvalidOperationException("Fixture does not leave room for padding.");
        var section = bytes.AsSpan(checked((int)chunk.OffsetIndexOffset), checked((int)chunk.OffsetIndexLength));
        section.Clear();
        index.ToArray().CopyTo(section);
        var expected = defect switch
        {
            "duplicate" => "duplicate page_locations",
            "trailing" => "trailing bytes",
            _ => "Expected a non-negative"
        };

        void Check(Action action)
        {
            try { action(); }
            catch (CorruptParquetException exception) when (exception.Message.Contains(expected, StringComparison.Ordinal))
            { return; }
            throw new InvalidOperationException($"{defect} was not rejected for the expected reason.");
        }

        Check(() =>
        {
            using var reader = schema.CreateReader(new MemoryStream(bytes));
            using var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();
        });
        Check(() =>
        {
            using var source = new MemoryReadSource(bytes);
            using var stream = new MemoryStream();
            var destination = new StreamParquetSource(stream);
            schema.CreateMerger(source, destination);
        });
    }

    [Test]
    public void EmptyOffsetIndexDoesNotChangePlainReadAndIsRejectedWhenPruning()
    {
        var bytes = Convert.FromBase64String("AIB/MRUEFSAVIEwVBBUAAAAbDwAAJAEKDsoRXeLU+zQAFQYVBhUOXBUKFQAVChUQFQAVABE8GAgHAAAAAAD//BgIBP/8AAAAAAAWACgIBwAAAAAAAAAYCAUAAAAAAAAAEREAAAALAYABAxQDGRECGRgIBQAAAAAAAAAZGAgHAAAAAAAAABUAGRYAABkMFkIVlgEWABEAFQIZLEgGc2NoZW1hFQIAFQQlABgBYwAWChkcGRwmABwVBBklABAZGAFjFQgWChbIARbQASZCJggcGAgHAAAAAAAAABgIBQAAAAAAAAAWACgIBwAAAAAAAAAYCAUAAAAAAAAAEREAABaWAhUWFtgBNT4AFsgBFgomCBbQAQA5HBwAAACDAAAAUEFSMQ==");
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(bytes));
        var values = new List<long>();
        foreach (var buffer in reader.RowGroups[0].Column<long>(0))
            values.AddRange(buffer.Values);
        if (!values.SequenceEqual(new long[] { 5, 5, 7, 5, 7 }))
            throw new InvalidOperationException("Plain read changed.");
        reader.Reset(new MemoryStream(bytes), static (in ParquetDataPageMetadata _) => true);
        Assert.Throws<CorruptParquetException>(() =>
        {
            foreach (var buffer in reader.RowGroups[0].Column<long>(0))
                _ = buffer.Values.Length;
        });
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public void ArrowEmptyRepeatedPageDoesNotPreventIndexedPruning(int sample)
    {
        // PyArrow 26.0.1, list<int32>, write_page_index=True, dictionary encoding, no compression.
        // 0: [[123]], V1, data_page_size=4; 1/2: [[1,2],[3],[4,5]], V1/V2,
        // data_page_size=80, write_batch_size=1, max_rows_per_page=1. See arrow#54533.
        var bytes = Convert.FromBase64String(sample switch
        {
            0 => "UEFSMRUEFQgVCEwVAhUAEgAAewAAABUAFRIVEiwVABUQFQYVBgAAAAAAAAAAAAAAFQAVHhUeLBUCFRAVBhUGAAACAAAAAgACAAAAAgMBAgAZIQECGSgABHsAAAAZKAAEewAAABUCGSYAABlGAAACABmGAAAAAAAAAAIAGSwWLBU0FgAAFmAVQBYAAAAVBBlMNQAYBnNjaGVtYRUCADUCGAJ4cxUCFQZMPAAAADUEGARsaXN0FQIAFQIlAhgHZWxlbWVudAAWAhkcGRwmABwVAhk1AAYQGTgCeHMEbGlzdAdlbGVtZW50FQAWAhaYARaYASYsJggcGAR7AAAAGAR7AAAAFgAoBHsAAAAYBHsAAAAREQAZLBUEFQAVAgAVABUQFQQAPCkmAgAZRgAAAAIAABb2ARUiFqABFVYAFpgBFgImCBaYAQAoIHBhcnF1ZXQtY3BwLWFycm93IHZlcnNpb24gMjYuMC4xGRwcAAAA4gAAAFBBUjE=",
            1 => "UEFSMRUEFSgVKEwVChUAEgAAAQAAAAIAAAADAAAABAAAAAUAAAAVABUeFR4sFQQVEBUGFQYAAAIAAAADAgIAAAAEAwEDAhUAFR4VHiwVAhUQFQYVBgAAAgAAAAIAAgAAAAIDAgICFQAVEhUSLBUAFRAVBhUGAAAAAAAAAAAAAAIVABUiFSIsFQQVEBUGFQYAAAIAAAADAgIAAAAEAwMDIwAAGUECAgECGUgEAQAAAAQDAAAAAAQEAAAAGUgEAgAAAAQDAAAAAAQFAAAAFQIZRgAAAAAZhgICAgAAAAICGfYQAAAABAAAAAIAAAAAAAAABAAZTBZMFUAWAAAWjAEVQBYCABbMARU0FgQAFoACFUQWBAAAFQQZTDUAGAZzY2hlbWEVAgA1AhgCeHMVAhUGTDwAAAA1BBgEbGlzdBUCABUCJQIYB2VsZW1lbnQAFgYZHBkcJgAcFQIZNQAGEBk4AnhzBGxpc3QHZWxlbWVudBUAFgoWvAIWvAImTCYIHBgEBQAAABgEAQAAABYAKAQFAAAAGAQBAAAAEREAGSwVBBUAFQIAFQAVEBUIADwpJgYEGUYAAAAKAAAW5AMVRBbEAhWgAQAWvAIWBiYIFrwCACggcGFycXVldC1jcHAtYXJyb3cgdmVyc2lvbiAyNi4wLjEZHBwAAADjAAAAUEFSMQ==",
            _ => "UEFSMRUEFSgVKEwVChUAEgAAAQAAAAIAAAADAAAABAAAAAUAAAAVBhUOFQ5cFQQVABUCFRAVBBUEEgAAAwIEAwEDAhUGFQ4VDlwVAhUAFQIVEBUEFQQSAAACAAIDAgICFQYVAhUCXBUAFQAVABUQFQAVABIAAAIVBhUSFRJcFQQVABUCFRAVBBUEEgAAAwIEAwMDIwAAGUECAgECGUgEAQAAAAQDAAAAAAQEAAAAGUgEAgAAAAQDAAAAAAQFAAAAFQIZRgAAAAAZhgICAgAAAAICGfYQAAAABAAAAAIAAAAAAAAABAAZTBZMFToWAAAWhgEVOhYCABbAARUuFgQAFu4BFT4WBAAAFQQZTDUAGAZzY2hlbWEVAgA1AhgCeHMVAhUGTDwAAAA1BBgEbGlzdBUCABUCJQIYB2VsZW1lbnQAFgYZHBkcJgAcFQIZNQAGEBk4AnhzBGxpc3QHZWxlbWVudBUAFgoWpAIWpAImTCYIHBgEBQAAABgEAQAAABYAKAQFAAAAGAQBAAAAEREAGSwVBBUAFQIAFQAVEBUIADwpJgYEGUYAAAAKAAAWzAMVRBasAhWgAQAWpAIWBiYIFqQCACggcGFycXVldC1jcHAtYXJyb3cgdmVyc2lvbiAyNi4wLjEZHBwAAADjAAAAUEFSMQ=="
        });
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(bytes));
        var all = new List<int>();
        var rowCount = 0;
        foreach (var page in reader.RowGroups[0].NestedColumn<int>(0))
        {
            all.AddRange(page.Values.Values.ToArray());
            rowCount += page.RowCount;
        }
        int[] expected = sample == 0 ? [123] : [1, 2, 3, 4, 5];
        if (!all.SequenceEqual(expected) || rowCount != (sample == 0 ? 1 : 3))
            throw new InvalidOperationException("Sequential scan lost repeated values or rows.");

        var target = sample == 0 ? 123 : 4;
        reader.Reset(new MemoryStream(bytes), (in ParquetDataPageMetadata page) =>
            page.RowCount != 0 && ContainsInt32(in page, target));
        using var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();
        var emptyOrdinal = sample == 0 ? 0 : 2;
        if (pages[emptyOrdinal].RowCount != 0 ||
            pages[emptyOrdinal].FirstRowIndex != pages[emptyOrdinal + 1].FirstRowIndex)
            throw new InvalidOperationException("Expected an indexed empty page before a real row.");
        var selected = new List<int>();
        foreach (var page in reader.RowGroups[0].NestedColumn<int>(0))
            selected.AddRange(page.Values.Values.ToArray());
        int[] expectedSelected = sample == 0 ? [123] : [4, 5];
        if (!selected.SequenceEqual(expectedSelected))
            throw new InvalidOperationException("Page pruning lost a matching row or read an unrelated page.");

        if (sample == 0)
            return;
        using var source = new MemoryReadSource(bytes);
        using var physical = new ParquetFileReader();
        physical.Reset(source);
        var chunk = physical.Metadata.ColumnChunk(0, 0);
        PageMetadataEntry[] locations = new PageMetadataEntry[pages.Count];
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            locations[i] = new PageMetadataEntry
            {
                Offset = page.Offset,
                CompressedSize = page.CompressedSize,
                FirstRowIndex = page.FirstRowIndex!.Value,
                HasLocation = true,
                HasFirstRowIndex = true
            };
        }
        locations[1].FirstRowIndex = 0; // The preceding data page really contains values.
        Assert.Throws<CorruptParquetException>(() =>
            PageMetadataReader.ValidateLocations(physical, chunk, locations, 3, allowEmptyRepeatedPages: true));
    }

    [Test]
    [Arguments("first row")]
    [Arguments("decreasing")]
    [Arguments("repeated")]
    [Arguments("past end")]
    [Arguments("skip first page")]
    public void InvalidOffsetIndexCoverageIsRejected(string defect)
    {
        var (schema, bytes) = CreateFile();
        using var physical = new ParquetFileReader();
        physical.Reset(new MemoryReadSource(bytes));
        var chunk = physical.Metadata.ColumnChunk(0, 0);
        var index = bytes.AsSpan(checked((int)chunk.OffsetIndexOffset), checked((int)chunk.OffsetIndexLength));
        var (offsets, sizes, rows) = FindLocationFields(index);
        switch (defect)
        {
            case "first row": index[rows[0]] = 2; break;
            case "decreasing": index[rows[1]] = 10; index[rows[2]] = 8; break;
            case "repeated": index[rows[1]] = index[rows[2]]; break;
            case "past end": index[rows[2]] = 12; break;
            case "skip first page": index[offsets[0]] += 2; index[sizes[0]] -= 2; break;
        }
        using var reader = schema.CreateReader(new MemoryStream(bytes),
            pagePruner: static (in ParquetDataPageMetadata _) => true);
        Assert.Throws<CorruptParquetException>(() => ReadValues(reader.RowGroups[0].Column<int>(0)));
    }

    // An index entry can fit the column chunk and its neighbours and still describe another page than the one it
    // points at. The page header shows it, so a selected page must match the size and rows the pruner was given.
    [Test]
    [Arguments(0, "indexed compressed size")]
    [Arguments(1, "indexed row count")]
    public void SelectedPageContradictingItsIndexEntryIsRejected(int selected, string expected)
    {
        var (schema, bytes) = CreateFile();
        using var physical = new ParquetFileReader();
        physical.Reset(new MemoryReadSource(bytes));
        var chunk = physical.Metadata.ColumnChunk(0, 0);
        var index = bytes.AsSpan(checked((int)chunk.OffsetIndexOffset), checked((int)chunk.OffsetIndexLength));
        var rows = FindLocationFields(index).Rows;
        if (selected == 0)
        {
            // Cut the first page to one value of four bytes; its entry keeps the old size but gets the new row count.
            var header = bytes.AsSpan(checked((int)chunk.DataPageOffset));
            if (!header[..13].SequenceEqual(new byte[]
                    { 0x15, 0x06, 0x15, 0x10, 0x15, 0x10, 0x5c, 0x15, 0x04, 0x15, 0x00, 0x15, 0x04 }))
                throw new InvalidOperationException("Expected a V2 page of two uncompressed INT32 values.");
            header[3] = header[5] = 0x08;
            header[8] = header[12] = 0x02;
            index[rows[1]] = 0x02;
        }
        else
        {
            // The second page starts at row 2, not at row 3.
            index[rows[1]] = 0x06;
        }

        using var reader = schema.CreateReader(new MemoryStream(bytes),
            pagePruner: (in ParquetDataPageMetadata page) => page.PageOrdinal == selected);
        var error = Assert.Throws<CorruptParquetException>(() => ReadValues(reader.RowGroups[0].Column<int>(0)));
        if (!error.Message.Contains(expected, StringComparison.Ordinal))
            throw new InvalidOperationException($"Rejected for another reason: {error.Message}");
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public void OmittedDataPageIsRejected(int omitted)
    {
        var (schema, bytes) = CreateFile();
        using var physical = new ParquetFileReader();
        physical.Reset(new MemoryReadSource(bytes));
        var chunk = physical.Metadata.ColumnChunk(0, 0);
        using var reader = schema.CreateReader(new MemoryStream(bytes));
        using var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();
        var locations = new List<PageMetadataEntry>();
        for (var i = 0; i < pages.Count; i++)
        {
            if (i == omitted) continue;
            var page = pages[i];
            locations.Add(new PageMetadataEntry
            {
                Offset = page.Offset,
                CompressedSize = page.CompressedSize,
                FirstRowIndex = locations.Count == 0 ? 0 : page.FirstRowIndex!.Value,
                HasLocation = true,
                HasFirstRowIndex = true
            });
        }
        Assert.Throws<CorruptParquetException>(() =>
            PageMetadataReader.ValidateLocations(physical, chunk, locations.ToArray(), 6));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void OffsetIndexPointingAtDictionaryIsRejected(bool secondSample)
    {
        var bytes = Convert.FromBase64String(secondSample
            ? "UEFyMRUEFUAVQEwVABUAAAAEAAAAAAAAAAQAAAABAAAABAAAAAIAAAAEAAAAAwAAABUAFRwVHCwVBhUQFQYVBhwYBAMAAAAYBAAAAAAWAigEAwAAABgEAAAAABERAAAACgAAAAUAAAAAAAADJDkZEQIZGAQAAAAAGRgEAwAAABUAGRYCABkcFggVehYAAAAVAhksSAZzY2hlbWEVAgAVDCUCGAFjABYQGRwZHCYAHBUMGTUAEAYZGAFjFQAWEBbUARbUASZiJggcGAQDAAAAGAQQAAAAFgIoBAMA/wAYBAAAAAAREQAAFooCFRQW3AEVLgAW6QEWECYIFtQBADkcHAAAAHQAAABQQVIx"
            : "UGFSMRUEFUAVQEwVABUAAAAEAAAAAAAAAAQAAAABAAAABAAAAAIAAAAEAAAAAwAAABUAFRwVHCwVAhUQFQYVBhwYBAMAAAAYBAAAAAAWAigEAwAAABgEAAAAABERAAAABgAAAAUAAAAAAAADJDkZEQIZGAQAAAAAGRgEAwAAABUAGRYCABkcFggVehYAAAAVAhksSAZzY2hlbWEVAgAVDCUCGAFjABYQGRwZHCYAHBUMGTUAEAYZGAFjFQAWEBbUARbUASZiJggcGAQDAAAAGAQQ+P8AFgIoBAMA/wAYBAAAAAAREQAAFooCFRQW3AEVLgAW6QEWECYIFtQBADkcHAAAAHQAAABQQVIx");
        using var physical = new ParquetFileReader();
        physical.Reset(new MemoryReadSource(bytes));
        var chunk = physical.Metadata.ColumnChunk(0, 0);
        if (chunk.DictionaryPageOffset != 4 || chunk.DataPageOffset != 49 ||
            bytes[checked((int)chunk.OffsetIndexOffset) + 3] != 8)
            throw new InvalidOperationException("The sample no longer points its offset index at the dictionary.");

        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(bytes), static (in ParquetDataPageMetadata _) => true);
        var error = Assert.Throws<CorruptParquetException>(() =>
        {
            foreach (var buffer in reader.RowGroups[0].Column<byte>(0))
                _ = buffer.Values.Length;
        });
        if (!error.Message.Contains("data region", StringComparison.Ordinal))
            throw new InvalidOperationException("The dictionary location was not rejected by location validation.");
    }

    [Test]
    public void DictionaryAndOffsetIndexReadWithAndWithoutPruning()
    {
        var (schema, bytes) = CreateDictionaryFile();
        using var physical = new ParquetFileReader();
        physical.Reset(new MemoryReadSource(bytes));
        var chunk = physical.Metadata.ColumnChunk(0, 0);
        if (chunk.DictionaryPageOffset == 0 || chunk.OffsetIndexLength == 0)
            throw new InvalidOperationException("Expected a dictionary and offset index.");
        using var reader = schema.CreateReader(new MemoryStream(bytes));
        var plain = ReadValues(reader.RowGroups[0].Column<int>(0));
        reader.Reset(new MemoryStream(bytes), static (in ParquetDataPageMetadata _) => true);
        var pruned = ReadValues(reader.RowGroups[0].Column<int>(0));
        if (!plain.SequenceEqual(new[] { 1, 1, 2, 2, 1, 2 }) || !pruned.SequenceEqual(plain))
            throw new InvalidOperationException("Dictionary reads did not return the expected values.");
    }

    [Test]
    public void IndexedNonDataPageInDataRegionIsRejected()
    {
        var (schema, bytes) = CreateFile();
        using var physical = new ParquetFileReader();
        physical.Reset(new MemoryReadSource(bytes));
        var chunk = physical.Metadata.ColumnChunk(0, 0);
        if (chunk.ColumnIndexLength == 0 || chunk.OffsetIndexLength == 0)
            throw new InvalidOperationException("Expected both page indexes.");
        // Replace the first data header with a valid empty index-page header, in place.
        byte[] header = [0x15, 0x02, 0x15, 0x00, 0x15, 0x00, 0x3c, 0x00, 0x00];
        header.CopyTo(bytes, checked((int)chunk.DataPageOffset));
        using var reader = schema.CreateReader(new MemoryStream(bytes),
            pagePruner: static (in ParquetDataPageMetadata _) => true);
        var error = Assert.Throws<CorruptParquetException>(() => ReadValues(reader.RowGroups[0].Column<int>(0)));
        if (!error.Message.Contains("instead of a data page", StringComparison.Ordinal))
            throw new InvalidOperationException("The selected page was not rejected for its type.");
    }

    [Test]
    public void CorruptPageIndexIsRejected()
    {
        var (schema, bytes) = CreateFile();
        using var physicalReader = new ParquetFileReader();
        physicalReader.Reset(new MemoryReadSource(bytes));
        var chunk = physicalReader.Metadata.ColumnChunk(0, 0);
        bytes[checked((int)chunk.ColumnIndexOffset)] = 0xff;
        using var reader = schema.CreateReader(new MemoryStream(bytes));

        try
        {
            using var _ = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();
            throw new InvalidOperationException("A corrupt column index was accepted.");
        }
        catch (CorruptParquetException)
        {
        }
    }

    [Test]
    public void PrunerExceptionsPropagateBeforePayloadReads()
    {
        var (schema, bytes) = CreateFile();
        using var physicalReader = new ParquetFileReader();
        physicalReader.Reset(new MemoryReadSource(bytes));
        var chunk = physicalReader.Metadata.ColumnChunk(0, 0);
        var source = new TrackingReadSource(bytes);
        using var reader = schema.CreateReader(source, pagePruner: _throw);
        source.Clear();

        try
        {
            _ = ReadValues(reader.RowGroups[0].Column<int>(0));
            throw new InvalidOperationException("The page-pruner exception was swallowed.");
        }
        catch (InvalidOperationException exception) when (exception.Message == "pruner failed")
        {
        }

        source.AssertDoesNotOverlap(chunk.ChunkOffset, chunk.TotalCompressedSize,
            "A callback exception caused column payload I/O.");
    }

    [Test]
    public void RejectingDictionaryDataPagesDoesNotLoadTheDictionary()
    {
        var (schema, bytes) = CreateDictionaryFile();
        using var physicalReader = new ParquetFileReader();
        physicalReader.Reset(new MemoryReadSource(bytes));
        var chunk = physicalReader.Metadata.ColumnChunk(0, 0);
        if (chunk.DictionaryPageOffset == 0)
            throw new InvalidOperationException("The dictionary fixture has no dictionary page.");
        var source = new TrackingReadSource(bytes);
        using var reader = schema.CreateReader(source, pagePruner: _rejectAll);
        source.Clear();

        _ = ReadValues(reader.RowGroups[0].Column<int>(0));

        source.AssertDoesNotOverlap(chunk.ChunkOffset, chunk.TotalCompressedSize,
            "Rejecting every dictionary-encoded data page loaded the dictionary.");
    }

    [Test]
    public void NullPagesExposeUnknownBoundsConservatively()
    {
        var schema = new ParquetSchema([
            ColumnDefinition.Leaf("Value", ParquetPhysicalType.Int32,
                new ColumnOptions(ParquetRepetition.Optional))
        ]);
        using var stream = new MemoryStream();
        var writer = schema.CreateWriter(stream, new ParquetWriterOptions
        {
            TargetDataPageSizeBytes = 8,
            WritePageIndexes = true
        });
        var column = writer.CreateSerializedColumn<int?>(schema.LeafColumns[0]);
        column.Serialize([null, null, null, null, null, null]);
        writer.StartRowGroup().Write(column);
        writer.CloseFile();
        using var reader = schema.CreateReader(new MemoryStream(stream.ToArray()));
        using var pages = reader.RowGroups[0].GetColumnMetadata(0).OpenPages();

        var foundNullPage = false;
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            if (page.IsNullPage != true)
                continue;
            foundNullPage = true;
            if (page.Statistics.HasMinimum ||
                page.Statistics.HasMaximum ||
                page.Statistics.NullCount != (long?)page.RowCount)
                throw new InvalidOperationException("Null-page statistics were not exposed conservatively.");
        }
        if (!foundNullPage)
            throw new InvalidOperationException("The all-null fixture produced no null page.");
    }

    /// <summary>Positions of the offset, size and first row values of three page locations.</summary>
    static (int[] Offsets, int[] Sizes, int[] Rows) FindLocationFields(ReadOnlySpan<byte> index)
    {
        if (index[0] != 0x19 || index[1] != 0x3c)
            throw new InvalidOperationException("Expected three page locations.");
        var position = 2;
        var offsets = new int[3];
        var sizes = new int[3];
        var rows = new int[3];
        for (var i = 0; i < 3; i++)
        {
            if (index[position++] != 0x16) throw new InvalidOperationException("Unexpected offset field.");
            offsets[i] = position;
            while ((index[position++] & 0x80) != 0) { }
            if (index[position++] != 0x15) throw new InvalidOperationException("Unexpected size field.");
            sizes[i] = position;
            while ((index[position++] & 0x80) != 0) { }
            if (index[position++] != 0x16) throw new InvalidOperationException("Unexpected row field.");
            rows[i] = position;
            while ((index[position++] & 0x80) != 0) { }
            if (index[position++] != 0) throw new InvalidOperationException("Unexpected location end.");
        }
        return (offsets, sizes, rows);
    }

    static (ParquetSchema Schema, byte[] Bytes) CreateFile(bool writePageIndexes = true, int[]? values = null)
    {
        var schema = new ParquetSchema([
            ColumnDefinition.Leaf("Value", ParquetPhysicalType.Int32)
        ]);
        using var stream = new MemoryStream();
        var writer = schema.CreateWriter(stream, new ParquetWriterOptions
        {
            TargetDataPageSizeBytes = 8,
            WritePageIndexes = writePageIndexes
        });
        var column = writer.CreateSerializedColumn<int>(schema.LeafColumns[0]);
        column.Serialize(values ?? [1, 2, 3, 4, 5, 6]);
        writer.StartRowGroup().Write(column);
        writer.CloseFile();
        return (schema, stream.ToArray());
    }

    /// <remarks>
    /// parquet-mr, Impala and Hadoop writers often leave dictionary_page_offset unset and put the dictionary page
    /// at data_page_offset. A plain scan walks the chunk from its start and finds it; a pruned scan only looked for it
    /// at dictionary_page_offset, so any reader-level pruner made these files unreadable.
    /// </remarks>
    [Test]
    [Arguments("data/alltypes_tiny_pages.parquet")]
    [Arguments("data/datapage_v2.snappy.parquet")]
    [Arguments("data/nullable.impala.parquet")]
    public void PrunedScanFindsDictionaryAtDataPageOffset(string relativePath)
    {
        if (!ParquetTesting.ParquetTestingCorpus.IsAvailable)
            throw new InvalidOperationException(ParquetTesting.ParquetTestingCorpus.MissingMessage);
        var bytes = ParquetTesting.ParquetTestingCorpus.ReadAllBytes(relativePath);

        var plain = ReadAllLeaves(bytes, pruner: null);
        var pruned = ReadAllLeaves(bytes, static (in ParquetDataPageMetadata _) => true);

        if (!plain.SequenceEqual(pruned))
            throw new InvalidOperationException("A keep-all pruned scan returned different levels or values.");
    }

    static List<string> ReadAllLeaves(byte[] bytes, ParquetPagePruner? pruner)
    {
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(bytes, writable: false), pruner);
        var output = new List<string>();
        foreach (var rowGroup in reader.RowGroups)
            for (var column = 0; column < reader.Schema.LeafColumns.Length; column++)
                switch (reader.Schema.LeafColumns[column].PhysicalType)
                {
                    case ParquetPhysicalType.Boolean: ReadLeaf<bool>(rowGroup, column, output); break;
                    case ParquetPhysicalType.Int32: ReadLeaf<int>(rowGroup, column, output); break;
                    case ParquetPhysicalType.Int64: ReadLeaf<long>(rowGroup, column, output); break;
                    case ParquetPhysicalType.Float: ReadLeaf<float>(rowGroup, column, output); break;
                    case ParquetPhysicalType.Double: ReadLeaf<double>(rowGroup, column, output); break;
                    default: ReadLeaf<byte>(rowGroup, column, output); break;
                }
        return output;
    }

    static void ReadLeaf<T>(RowGroup rowGroup, int column, List<string> output)
        where T : unmanaged
    {
        foreach (var buffer in rowGroup.NestedColumn<T>(column))
        {
            output.Add(string.Join(",", buffer.RepetitionLevels.ToArray()));
            output.Add(string.Join(",", buffer.DefinitionLevels.ToArray()));
            if (typeof(T) == typeof(byte))
            {
                var values = (ColumnBuffer<byte>)(object)buffer.Values;
                for (var i = 0; i < values.Count; i++)
                    output.Add(Convert.ToHexString(values.GetValue(i)));
            }
            else
                output.Add(string.Join(",", buffer.Values.Values.ToArray()));
        }
    }

    static (ParquetSchema Schema, byte[] Bytes) CreateDictionaryFile()
    {
        var schema = new ParquetSchema([
            ColumnDefinition.Leaf("Value", ParquetPhysicalType.Int32,
                new ColumnOptions(encodings: ImmutableArray.Create(EncodingKind.RleDictionary)),
                pageStrategy: ForceDictionaryPageStrategy.Shared)
        ]);
        using var stream = new MemoryStream();
        var writer = schema.CreateWriter(stream, new ParquetWriterOptions
        {
            TargetDataPageSizeBytes = 8,
            WritePageIndexes = true
        });
        var column = writer.CreateSerializedColumn<int>(schema.LeafColumns[0]);
        column.Serialize([1, 1, 2, 2, 1, 2]);
        writer.StartRowGroup().Write(column);
        writer.CloseFile();
        return (schema, stream.ToArray());
    }

    static bool ContainsInt32(in ParquetDataPageMetadata page, int value)
    {
        var statistics = page.Statistics;
        return !statistics.HasMinimum ||
            !statistics.HasMaximum ||
            statistics.Minimum.Length != sizeof(int) ||
            statistics.Maximum.Length != sizeof(int) ||
            BinaryPrimitives.ReadInt32LittleEndian(statistics.Minimum) <= value &&
            BinaryPrimitives.ReadInt32LittleEndian(statistics.Maximum) >= value;
    }

    static int[] ReadValues(RowGroupColumn<int> column)
    {
        var values = new List<int>();
        foreach (var buffer in column)
            values.AddRange(buffer.Values);
        return values.ToArray();
    }

    sealed class TrackingReadSource : IParquetReadSource
    {
        readonly byte[] _bytes;
        readonly List<ReadRange> _reads = [];

        internal TrackingReadSource(byte[] bytes)
            => _bytes = bytes;

        public ulong Length
            => (ulong)_bytes.Length;

        public void Dispose()
        {
        }

        public void ReadExactly(ulong offset, Span<byte> destination)
        {
            if (offset > Length || offset > int.MaxValue || (ulong)destination.Length > Length - offset)
                throw new CorruptParquetException("Tracking source read exceeds its bytes.");
            _reads.Add(new ReadRange(offset, checked((uint)destination.Length)));
            _bytes.AsSpan(checked((int)offset), destination.Length).CopyTo(destination);
        }

        internal void Clear()
            => _reads.Clear();

        internal void AssertDoesNotOverlap(ulong offset, ulong length, string message)
        {
            var end = checked(offset + length);
            for (var i = 0; i < _reads.Count; i++)
            {
                var read = _reads[i];
                var readEnd = checked(read.Offset + read.Length);
                if (read.Offset < end && offset < readEnd)
                    throw new InvalidOperationException(
                        $"{message} Read [{read.Offset}, {readEnd}) overlaps [{offset}, {end}).");
            }
        }

        internal void AssertChunkReadsAreHeaders(ulong chunkOffset, ulong chunkLength,
            ParquetDataPageMetadataCollection pages)
        {
            var chunkEnd = checked(chunkOffset + chunkLength);
            for (var readIndex = 0; readIndex < _reads.Count; readIndex++)
            {
                var read = _reads[readIndex];
                var readEnd = checked(read.Offset + read.Length);
                if (read.Offset >= chunkEnd || readEnd <= chunkOffset)
                    continue;

                var isHeaderByte = false;
                for (var pageIndex = 0; pageIndex < pages.Count; pageIndex++)
                {
                    var page = pages[pageIndex];
                    var available = Math.Min(_bytes.Length - checked((int)page.Offset), 64 * 1024);
                    var header = PageHeaderReader.Read(
                        _bytes.AsSpan(checked((int)page.Offset), available));
                    if (read.Offset < page.Offset ||
                        readEnd > page.Offset + (ulong)header.HeaderLength)
                        continue;
                    isHeaderByte = true;
                    break;
                }
                if (!isHeaderByte)
                    throw new InvalidOperationException(
                        $"Header fallback read non-header byte range [{read.Offset}, {readEnd}).");
            }
        }

        readonly record struct ReadRange(ulong Offset, uint Length);
    }
}

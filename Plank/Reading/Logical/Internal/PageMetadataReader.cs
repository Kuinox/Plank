using System.Runtime.CompilerServices;
using Plank.Reading.Internal;
using Plank.Reading.Physical;
using Plank.Schema;

namespace Plank.Reading.Logical.Internal;

static class PageMetadataReader
{
    const int InitialPageHeaderLength = 64 * 1024;

    internal static ParquetDataPageMetadataCollection Open(ParquetFileReader reader, int rowGroupOrdinal,
        int physicalColumnOrdinal, LeafColumn definition, ulong rowCount)
        => new(OpenHandle(reader, rowGroupOrdinal, physicalColumnOrdinal, definition, rowCount));

    internal static PageMetadataHandle OpenHandle(ParquetFileReader reader, int rowGroupOrdinal,
        int physicalColumnOrdinal, LeafColumn definition, ulong rowCount)
    {
        var chunk = reader.Metadata.ColumnChunk(rowGroupOrdinal, physicalColumnOrdinal);
        var columnIndex = ReadSection(reader, chunk.ColumnIndexOffset, chunk.ColumnIndexLength, "column index");
        ParquetBuffer offsetIndex = default;
        ParquetBuffer entries = default;
        var statisticsBuilder = new StatisticsBufferBuilder(reader.BufferPool);
        try
        {
            offsetIndex = ReadSection(reader, chunk.OffsetIndexOffset, chunk.OffsetIndexLength, "offset index");
            var count = -1;
            var capacity = 0;
            var boundaryOrder = ParquetBoundaryOrder.Unknown;
            if (!columnIndex.IsEmpty)
                ParseColumnIndex(columnIndex.Span, reader.BufferPool, ref entries, ref capacity, ref count,
                    ref boundaryOrder);

            if (!offsetIndex.IsEmpty)
            {
                ParseOffsetIndex(offsetIndex.Span[..checked((int)chunk.OffsetIndexLength)], reader.BufferPool,
                    ref entries, ref capacity, ref count);
                ValidateLocations(reader, chunk, Entries(entries, count), rowCount,
                    allowEmptyRepeatedPages: definition.MaxRepetitionLevel > 0);
                if (columnIndex.IsEmpty)
                    PopulateHeaderStatistics(reader, chunk, definition, Entries(entries, count),
                        ref statisticsBuilder);
            }
            else
                ScanPageLocations(reader, chunk, definition, rowCount, reader.BufferPool, ref entries, ref capacity, ref count,
                    columnIndex.IsEmpty, ref statisticsBuilder);

            DeriveRowCounts(Entries(entries, count), rowCount);
            var statisticsStorage = columnIndex.IsEmpty ? statisticsBuilder.Detach() : columnIndex;
            return new PageMetadataHandle(entries, count, statisticsStorage, definition, rowGroupOrdinal,
                boundaryOrder);
        }
        catch
        {
            entries.Dispose();
            statisticsBuilder.Dispose();
            columnIndex.Dispose();
            throw;
        }
        finally
        {
            offsetIndex.Dispose();
        }
    }

    static ParquetBuffer ReadSection(ParquetFileReader reader, ulong offset, uint length, string name)
    {
        if (length == 0)
            return default;
        if (offset > reader.Source.Length || length > reader.Source.Length - offset)
            throw new CorruptParquetException(
                $"The {name} at offset {offset} with length {length} exceeds the source length ({reader.Source.Length}).");

        var buffer = reader.BufferPool.Rent(length);
        try
        {
            reader.Source.ReadExactly(offset, buffer.Span[..checked((int)length)]);
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    static void ParseColumnIndex(ReadOnlySpan<byte> bytes, IParquetBufferPool pool, ref ParquetBuffer entries,
        ref int capacity, ref int count, ref ParquetBoundaryOrder boundaryOrder)
    {
        var reader = new CompactProtocolReader(bytes);
        var nullPagesCount = -1;
        var minimumCount = -1;
        var maximumCount = -1;
        var nullCountsCount = -1;
        reader.BeginRootStruct();
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
        {
            switch (fieldId)
            {
                case 1:
                {
                    var (listCount, elementType) = reader.ReadListHeader(type);
                    if (elementType is not (CompactProtocolType.BooleanTrue or CompactProtocolType.BooleanFalse))
                        throw new CorruptParquetException("Column index null_pages must be a boolean list.");
                    var itemCount = ListCount(listCount, reader.Remaining, "Column index null_pages");
                    EnsureEntries(pool, ref entries, ref capacity, itemCount);
                    var destination = Entries(entries, itemCount);
                    for (var i = 0; i < itemCount; i++)
                    {
                        destination[i].HasNullPage = true;
                        destination[i].IsNullPage = reader.ReadBool(elementType, null);
                    }
                    nullPagesCount = itemCount;
                    count = MergeCount(count, itemCount, "column index");
                    break;
                }
                case 2:
                    minimumCount = ReadBounds(ref reader, type, bytes, pool, ref entries, ref capacity, ref count,
                        writeMinimum: true);
                    break;
                case 3:
                    maximumCount = ReadBounds(ref reader, type, bytes, pool, ref entries, ref capacity, ref count,
                        writeMinimum: false);
                    break;
                case 4:
                    boundaryOrder = reader.ReadI32(type) switch
                    {
                        0 => ParquetBoundaryOrder.Unordered,
                        1 => ParquetBoundaryOrder.Ascending,
                        2 => ParquetBoundaryOrder.Descending,
                        var value => throw new CorruptParquetException(
                            $"Column index boundary order '{value}' is invalid.")
                    };
                    break;
                case 5:
                {
                    var (listCount, elementType) = reader.ReadListHeader(type);
                    if (elementType != CompactProtocolType.I64)
                        throw new CorruptParquetException("Column index null_counts must be an i64 list.");
                    var itemCount = ListCount(listCount, reader.Remaining, "Column index null_counts");
                    EnsureEntries(pool, ref entries, ref capacity, itemCount);
                    var destination = Entries(entries, itemCount);
                    for (var i = 0; i < itemCount; i++)
                    {
                        var nullCount = reader.ReadI64(elementType);
                        // parquet-mr writes -1 when statistics are disabled: the count is unknown, not corrupt.
                        if (nullCount < 0)
                            continue;
                        var previous = destination[i].Statistics;
                        destination[i].Statistics = new EncodedStatistics(previous.MinimumOffset,
                            previous.MinimumLength, previous.MaximumOffset, previous.MaximumLength, nullCount,
                            previous.DistinctCount, previous.HasMinimum, previous.HasMaximum, hasNullCount: true,
                            previous.HasDistinctCount, previous.IsMinimumExact, previous.IsMaximumExact);
                    }
                    nullCountsCount = itemCount;
                    count = MergeCount(count, itemCount, "column index");
                    break;
                }
                default:
                    reader.Skip(type, inlineBool);
                    break;
            }
        }

        if (nullPagesCount < 0 || minimumCount < 0 || maximumCount < 0)
            throw new CorruptParquetException(
                "Column index must contain null_pages, min_values, and max_values.");
        if (nullCountsCount >= 0 && nullCountsCount != count)
            throw new CorruptParquetException("Column index null_counts length does not match its page count.");

        var parsed = Entries(entries, count);
        for (var i = 0; i < parsed.Length; i++)
            if (parsed[i].HasNullPage && parsed[i].IsNullPage)
            {
                var previous = parsed[i].Statistics;
                parsed[i].Statistics = new EncodedStatistics(0, 0, 0, 0, previous.NullCount,
                    previous.DistinctCount, hasMinimum: false, hasMaximum: false, previous.HasNullCount,
                    previous.HasDistinctCount, minimumExact: false, maximumExact: false);
            }
    }

    static int ReadBounds(ref CompactProtocolReader reader, CompactProtocolType wireType, ReadOnlySpan<byte> storage,
        IParquetBufferPool pool, ref ParquetBuffer entries, ref int capacity, ref int count, bool writeMinimum)
    {
        var (listCount, elementType) = reader.ReadListHeader(wireType);
        if (elementType != CompactProtocolType.Binary)
            throw new CorruptParquetException("Column index bounds must be a binary list.");
        var itemCount = ListCount(listCount, reader.Remaining, "Column index bounds");
        EnsureEntries(pool, ref entries, ref capacity, itemCount);
        var destination = Entries(entries, itemCount);
        for (var i = 0; i < itemCount; i++)
        {
            var value = reader.ReadBinary(elementType);
            var offset = reader.Offset - value.Length;
            if ((uint)offset > (uint)storage.Length)
                throw new CorruptParquetException("Column index bound offset is invalid.");
            var previous = destination[i].Statistics;
            destination[i].Statistics = writeMinimum
                ? new EncodedStatistics(offset, value.Length, previous.MaximumOffset, previous.MaximumLength,
                    previous.NullCount, previous.DistinctCount, hasMinimum: true,
                    previous.HasMaximum, previous.HasNullCount, previous.HasDistinctCount,
                    minimumExact: false, previous.IsMaximumExact)
                : new EncodedStatistics(previous.MinimumOffset, previous.MinimumLength, offset, value.Length,
                    previous.NullCount, previous.DistinctCount, previous.HasMinimum,
                    hasMaximum: true, previous.HasNullCount, previous.HasDistinctCount,
                    previous.IsMinimumExact, maximumExact: false);
        }
        count = MergeCount(count, itemCount, "column index");
        return itemCount;
    }

    internal static void ParseOffsetIndex(ReadOnlySpan<byte> bytes, IParquetBufferPool pool, ref ParquetBuffer entries,
        ref int capacity, ref int count)
    {
        var reader = new CompactProtocolReader(bytes);
        var requiredIndex = new RequiredFields();
        var hasPageLocations = false;
        reader.BeginRootStruct();
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
        {
            if (fieldId != 1)
            {
                reader.Skip(type, inlineBool);
                continue;
            }

            if (hasPageLocations)
                throw new CorruptParquetException("Offset index contains duplicate page_locations fields.");
            hasPageLocations = true;
            requiredIndex.Add(1);
            var (listCount, elementType) = reader.ReadListHeader(type);
            if (elementType != CompactProtocolType.Struct)
                throw new CorruptParquetException("Offset index page_locations must be a struct list.");
            var itemCount = ListCount(listCount, reader.Remaining, "Offset index page_locations");
            EnsureEntries(pool, ref entries, ref capacity, itemCount);
            var destination = Entries(entries, itemCount);
            for (var i = 0; i < itemCount; i++)
            {
                var offset = 0UL;
                var compressedSize = 0U;
                var firstRowIndex = 0UL;
                var requiredLocation = new RequiredFields();
                reader.BeginStruct(elementType);
                while (reader.TryReadFieldHeader(out var locationFieldId, out var locationType,
                           out var locationInlineBool))
                {
                    requiredLocation.Add(locationFieldId);
                    switch (locationFieldId)
                    {
                        case 1:
                            offset = reader.ReadI64AsU64(locationType);
                            break;
                        case 2:
                            compressedSize = reader.ReadI32AsU32(locationType);
                            break;
                        case 3:
                            firstRowIndex = reader.ReadI64AsU64(locationType);
                            break;
                        default:
                            reader.Skip(locationType, locationInlineBool);
                            break;
                    }
                }

                requiredLocation.Validate(ParquetRequiredFields.PageLocation);

                destination[i].Offset = offset;
                destination[i].CompressedSize = compressedSize;
                destination[i].FirstRowIndex = firstRowIndex;
                destination[i].HasLocation = true;
                destination[i].HasFirstRowIndex = true;
            }
            count = MergeCount(count, itemCount, "page indexes");
        }

        requiredIndex.Validate(ParquetRequiredFields.OffsetIndex);
        if (reader.Remaining != 0)
            throw new CorruptParquetException("Offset index contains trailing bytes.");
    }

    // A copy must account for the entire declared chunk even when an offset index is present.
    // Probe headers only; importing a file does not require decoding its page payloads.
    internal static void ValidateImportPages(ParquetFileReader reader, ParquetColumnChunkInfo chunk, ulong rowCount)
    {
        ParquetBuffer entries = default;
        ParquetBuffer probe = default;
        try
        {
            var capacity = 0;
            var count = -1;
            if (chunk.ColumnIndexLength != 0)
            {
                using var index = ReadSection(reader, chunk.ColumnIndexOffset, chunk.ColumnIndexLength, "column index");
                var order = ParquetBoundaryOrder.Unknown;
                ParseColumnIndex(index.Span[..checked((int)chunk.ColumnIndexLength)], reader.BufferPool,
                    ref entries, ref capacity, ref count, ref order);
            }
            if (chunk.OffsetIndexLength != 0)
            {
                using var index = ReadSection(reader, chunk.OffsetIndexOffset, chunk.OffsetIndexLength, "offset index");
                ParseOffsetIndex(index.Span[..checked((int)chunk.OffsetIndexLength)], reader.BufferPool,
                    ref entries, ref capacity, ref count);
                ValidateLocations(reader, chunk, Entries(entries, count), rowCount,
                    reader.Metadata.ColumnSchema(chunk.ColumnOrdinal).IsRepeated);
            }

            var end = checked(chunk.ChunkOffset + chunk.TotalCompressedSize);
            var pages = 0;
            ulong values = 0;
            for (var offset = chunk.ChunkOffset; offset < end;)
            {
                var header = PageHeaderProbe.Read(reader, offset, (int)Math.Min(end - offset, int.MaxValue),
                    (uint)Math.Min(chunk.TotalUncompressedSize, uint.MaxValue), 256, allowBorrow: true, ref probe);
                var length = (ulong)header.HeaderLength + header.CompressedPageSize;
                if (length > end - offset)
                    throw new CorruptParquetException("Page exceeds the column chunk being imported.");
                if (offset == chunk.DictionaryPageOffset && header.Type != PageHeaderType.DictionaryPage)
                    throw new CorruptParquetException("Dictionary page offset does not point to a dictionary page.");
                if (header.Type is PageHeaderType.DataPage or PageHeaderType.DataPageV2)
                {
                    // Some writers report the dictionary start as data_page_offset.
                    if (pages == 0 && offset != chunk.DataPageOffset && chunk.DataPageOffset != chunk.ChunkOffset)
                        throw new CorruptParquetException("Data page offset does not match the first data page.");
                    if (chunk.OffsetIndexLength != 0)
                    {
                        if (pages >= count)
                            throw new CorruptParquetException("Offset index omits a data page.");
                        ref var entry = ref Entries(entries, count)[pages];
                        if (entry.Offset != offset || entry.CompressedSize != length)
                            throw new CorruptParquetException("Offset index does not match the data page range.");
                    }
                    if (header.ValueCount > chunk.ValueCount - values)
                        throw new CorruptParquetException("Data pages exceed the column chunk value count.");
                    values += header.ValueCount;
                    pages++;
                }
                offset += length;
            }
            if (values != chunk.ValueCount || count >= 0 && pages != count)
                throw new CorruptParquetException("Column chunk page or value count disagrees with its metadata.");
        }
        finally
        {
            probe.Dispose();
            entries.Dispose();
        }
    }

    static void ScanPageLocations(ParquetFileReader reader, ParquetColumnChunkInfo chunk, LeafColumn definition, ulong rowCount,
        IParquetBufferPool pool, ref ParquetBuffer entries, ref int capacity, ref int count,
        bool copyHeaderStatistics, ref StatisticsBufferBuilder statisticsBuilder)
    {
        if (chunk.ChunkOffset > reader.Source.Length ||
            chunk.TotalCompressedSize > reader.Source.Length - chunk.ChunkOffset)
            throw new CorruptParquetException("Column chunk exceeds the source length.");

        // Only the payload size is i32; adding the header can take a page past Int32.MaxValue.
        var chunkLength = checked((long)chunk.TotalCompressedSize);
        var offset = 0L;
        var dataPageCount = 0;
        var scannedValues = 0UL;
        var scannedRows = 0UL;
        var rowsKnown = true;
        while (offset < chunkLength)
        {
            var header = ReadPageHeader(reader, chunk.ChunkOffset + (ulong)offset, (int)Math.Min(chunkLength - offset, int.MaxValue),
                chunk.TotalUncompressedSize, copyHeaderStatistics, ref statisticsBuilder,
                out var headerStatistics);
            var pageSize = (long)header.HeaderLength + header.CompressedPageSize;
            if (pageSize > chunkLength - offset)
                throw new CorruptParquetException("Page size exceeds the remaining column chunk.");

            if (header.Type is PageHeaderType.DataPage or PageHeaderType.DataPageV2)
            {
                EnsureEntries(pool, ref entries, ref capacity, dataPageCount + 1);
                ref var entry = ref Entries(entries, dataPageCount + 1)[dataPageCount];
                entry.Offset = chunk.ChunkOffset + (ulong)offset;
                entry.CompressedSize = checked((uint)pageSize);
                entry.HasLocation = true;
                if (copyHeaderStatistics)
                    entry.Statistics = headerStatistics;
                scannedValues += header.ValueCount;
                // Nonempty repeated V1 pages have no row count. Still validate the value total for these chunks.
                if (header.Type == PageHeaderType.DataPageV2 || definition.MaxRepetitionLevel == 0 || header.ValueCount == 0)
                {
                    entry.RowCount = header.Type == PageHeaderType.DataPageV2 ? header.RowCount : header.ValueCount;
                    entry.HasRowCount = true;
                    scannedRows += entry.RowCount;
                }
                else
                    rowsKnown = false;
                if (copyHeaderStatistics && headerStatistics.HasNullCount &&
                    definition.Options.Repetition != ParquetRepetition.Repeated)
                {
                    entry.HasNullPage = true;
                    entry.IsNullPage = (ulong)headerStatistics.NullCount == header.ValueCount;
                }
                dataPageCount++;
            }

            offset += pageSize;
        }

        if (scannedRows > rowCount || rowsKnown && scannedRows != rowCount)
            throw new CorruptParquetException($"Scanned data pages have {scannedRows} rows but the row group declares {rowCount}.");
        if (scannedValues != chunk.ValueCount)
            throw new CorruptParquetException($"Scanned data pages have {scannedValues} values but the chunk declares {chunk.ValueCount}.");
        count = MergeCount(count, dataPageCount, "column index and scanned pages");
    }

    static void PopulateHeaderStatistics(ParquetFileReader reader, ParquetColumnChunkInfo chunk,
        LeafColumn definition, Span<PageMetadataEntry> entries, ref StatisticsBufferBuilder statisticsBuilder)
    {
        for (var i = 0; i < entries.Length; i++)
        {
            ref var entry = ref entries[i];
            if (entry.CompressedSize > int.MaxValue)
                throw new NotSupportedException("Pages larger than Int32.MaxValue are not supported.");
            var header = ReadPageHeader(reader, entry.Offset, checked((int)entry.CompressedSize),
                chunk.TotalUncompressedSize, copyStatistics: true, ref statisticsBuilder,
                out var statistics);
            if (header.Type is not (PageHeaderType.DataPage or PageHeaderType.DataPageV2))
                throw new CorruptParquetException(
                    $"Offset index entry {i} points to page type '{header.Type}' instead of a data page.");
            entry.Statistics = statistics;
            if (!statistics.HasNullCount || definition.Options.Repetition == ParquetRepetition.Repeated)
                continue;
            entry.HasNullPage = true;
            entry.IsNullPage = (ulong)statistics.NullCount == header.ValueCount;
        }
    }

    internal static void ValidateLocations(ParquetFileReader reader, ParquetColumnChunkInfo chunk,
        ReadOnlySpan<PageMetadataEntry> entries, ulong rowCount, bool allowEmptyRepeatedPages = false)
    {
        if (rowCount != 0 && entries.IsEmpty)
            throw new CorruptParquetException("Offset index has no data pages for a nonempty row group.");
        if (!entries.IsEmpty && entries[0].FirstRowIndex != 0)
            throw new CorruptParquetException("Offset index must begin at row 0.");
        if (chunk.ChunkOffset > reader.Source.Length ||
            chunk.TotalCompressedSize > reader.Source.Length - chunk.ChunkOffset)
            throw new CorruptParquetException("Column chunk exceeds the source length.");
        var chunkEnd = checked(chunk.ChunkOffset + chunk.TotalCompressedSize);
        var previousEnd = chunk.DataPageOffset;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (!entry.HasLocation || entry.CompressedSize == 0 ||
                entry.Offset < previousEnd || entry.Offset >= chunkEnd ||
                entry.CompressedSize > chunkEnd - entry.Offset)
                throw new CorruptParquetException(
                    $"Offset index page location {i} is outside the column chunk's data region or overlaps an earlier page.");
            previousEnd = checked(entry.Offset + entry.CompressedSize);
            if (entry.FirstRowIndex >= rowCount || i > 0 &&
                (entry.FirstRowIndex < entries[i - 1].FirstRowIndex ||
                 entry.FirstRowIndex == entries[i - 1].FirstRowIndex &&
                 (!allowEmptyRepeatedPages || !IsIndexedEmptyDataPage(reader, chunk, entries[i - 1]))))
                throw new CorruptParquetException("Offset index first_row_index values must be strictly increasing and within the row group.");
        }
        // Check gaps as well as the prefix and suffix: an omitted data page
        // otherwise looks like a larger row range on a neighbouring page. Some
        // writers put a dictionary at data_page_offset, so non-data pages are OK.
        var gapStart = chunk.DataPageOffset;
        for (var i = 0; i <= entries.Length; i++)
        {
            var gapEnd = i == entries.Length ? chunkEnd : entries[i].Offset;
            if (gapStart < gapEnd)
                ValidateLocationGap(reader, chunk, gapStart, gapEnd);
            if (i < entries.Length)
                gapStart = entries[i].Offset + entries[i].CompressedSize;
        }
    }

    // Arrow GH-54533 wrote empty data pages for repeated leaves. They occupy real bytes and
    // have a ColumnIndex slot, but contain no levels or rows. Validate the physical page
    // before treating its duplicate row index as a zero-width row range.
    static bool IsIndexedEmptyDataPage(ParquetFileReader reader, ParquetColumnChunkInfo chunk,
        PageMetadataEntry entry)
    {
        if (entry.CompressedSize > int.MaxValue)
            return false;
        var statistics = new StatisticsBufferBuilder(reader.BufferPool);
        try
        {
            var header = ReadPageHeader(reader, entry.Offset, (int)entry.CompressedSize,
                chunk.TotalUncompressedSize, copyStatistics: false, ref statistics, out _);
            return (ulong)header.HeaderLength + header.CompressedPageSize == entry.CompressedSize &&
                header.ValueCount == 0 && (header.Type == PageHeaderType.DataPage ||
                    header.Type == PageHeaderType.DataPageV2 && header.RowCount == 0);
        }
        finally
        {
            statistics.Dispose();
        }
    }

    static void ValidateLocationGap(ParquetFileReader reader, ParquetColumnChunkInfo chunk, ulong offset, ulong end)
    {
        var statistics = new StatisticsBufferBuilder(reader.BufferPool);
        try
        {
            while (offset < end)
            {
                var remaining = end - offset;
                var header = ReadPageHeader(reader, offset, (int)Math.Min(remaining, int.MaxValue), chunk.TotalUncompressedSize,
                    copyStatistics: false, ref statistics, out _);
                if (header.Type is PageHeaderType.DataPage or PageHeaderType.DataPageV2)
                    throw new CorruptParquetException("Offset index omits a data page.");
                var pageSize = (ulong)header.HeaderLength + header.CompressedPageSize;
                if (pageSize > remaining)
                    throw new CorruptParquetException("Offset index overlaps an earlier page.");
                offset += pageSize;
            }
        }
        finally
        {
            statistics.Dispose();
        }
    }

    /// <summary>Reads a page header, allowing bounded read-ahead for unusually complex headers.</summary>
    static PageHeader ReadPageHeader(ParquetFileReader reader, ulong offset, int remainingChunkLength,
        ulong totalUncompressedSize, bool copyStatistics, ref StatisticsBufferBuilder statisticsBuilder,
        out EncodedStatistics copiedStatistics)
    {
        var maxLength = remainingChunkLength;
        var buffer = reader.BufferPool.Rent(checked((uint)Math.Min(maxLength, InitialPageHeaderLength)));
        var maxUncompressedPageSize = (uint)Math.Min(totalUncompressedSize, uint.MaxValue);
        try
        {
            var header = PageHeaderProbe.Read(reader, offset, maxLength, maxUncompressedPageSize,
                initialLength: 1, allowBorrow: false, ref buffer);
            var statistics = header.Statistics;
            if (header.Type == PageHeaderType.DataPageV2 && !statistics.HasNullCount)
                statistics = WithNullCount(statistics, header.NullCount);

            copiedStatistics = copyStatistics
                ? statisticsBuilder.Copy(buffer.Span[..header.HeaderLength], statistics)
                : default;
            return header;
        }
        finally
        {
            buffer.Dispose();
        }
    }

    static EncodedStatistics WithNullCount(EncodedStatistics statistics, uint nullCount)
        => new(statistics.MinimumOffset, statistics.MinimumLength, statistics.MaximumOffset,
            statistics.MaximumLength, nullCount, statistics.DistinctCount, statistics.HasMinimum,
            statistics.HasMaximum, hasNullCount: true, statistics.HasDistinctCount,
            statistics.IsMinimumExact, statistics.IsMaximumExact);

    static void DeriveRowCounts(Span<PageMetadataEntry> entries, ulong rowGroupRowCount)
    {
        for (var i = 0; i < entries.Length; i++)
        {
            ref var entry = ref entries[i];
            if (entry.HasFirstRowIndex)
            {
                var end = i + 1 < entries.Length && entries[i + 1].HasFirstRowIndex
                    ? entries[i + 1].FirstRowIndex
                    : rowGroupRowCount;
                if (entry.FirstRowIndex > end || end > rowGroupRowCount)
                    throw new CorruptParquetException("Offset index first_row_index values are not monotonic.");
                entry.RowCount = end - entry.FirstRowIndex;
                entry.HasRowCount = true;
                continue;
            }

            if (!entry.HasRowCount)
                continue;
            entry.FirstRowIndex = i == 0
                ? 0
                : entries[i - 1].HasFirstRowIndex && entries[i - 1].HasRowCount
                    ? checked(entries[i - 1].FirstRowIndex + entries[i - 1].RowCount)
                    : 0;
            entry.HasFirstRowIndex = i == 0 ||
                entries[i - 1].HasFirstRowIndex && entries[i - 1].HasRowCount;
        }
    }

    static int MergeCount(int current, int next, string structure)
    {
        if (current >= 0 && current != next)
            throw new CorruptParquetException(
                $"{structure} contains inconsistent page counts ({current} and {next}).");
        return next;
    }

    // Every one of these counts comes off a Thrift list header in the file, and
    // every list element costs at least one byte, so a count larger than what
    // is left cannot be satisfied. Checking here rather than casting keeps a
    // corrupt column or offset index from raising OverflowException at a
    // reader instead of the CorruptParquetException callers are told to catch,
    // and matches how PhysicalMetadataThriftReader bounds the footer's lists.
    static int ListCount(uint listCount, uint remaining, string structure)
    {
        if (listCount > remaining)
            throw new CorruptParquetException(
                $"{structure} declares {listCount} entries, which exceeds the {remaining} bytes remaining.");
        return (int)listCount;
    }

    static void EnsureEntries(IParquetBufferPool pool, ref ParquetBuffer buffer, ref int capacity, int required)
    {
        if (required <= capacity)
            return;
        // `required` is the page count declared by the column index, so it is
        // file-controlled: a corrupt one made both the growth doubling and the
        // byte-size multiply below overflow, surfacing as OverflowException
        // rather than the CorruptParquetException a reader is documented to
        // throw. Compute in long and reject over-large counts as what they are.
        var nextCapacity = Math.Max((long)required, Math.Max(8L, (long)capacity * 2));
        var byteLength = nextCapacity * Unsafe.SizeOf<PageMetadataEntry>();
        if ((ulong)byteLength > int.MaxValue)
            throw new CorruptParquetException(
                $"Column index declares {required} pages, which needs more than {int.MaxValue} bytes of page metadata.");

        var next = pool.Rent((uint)byteLength);
        var nextEntries = ParquetBuffer.AsSpan<PageMetadataEntry>(next, (int)nextCapacity);
        nextEntries.Clear();
        if (capacity != 0)
            Entries(buffer, capacity).CopyTo(nextEntries);
        buffer.Dispose();
        buffer = next;
        capacity = (int)nextCapacity;
    }

    internal static Span<PageMetadataEntry> Entries(ParquetBuffer buffer, int count)
        => count == 0 ? [] : ParquetBuffer.AsSpan<PageMetadataEntry>(buffer, count);
}

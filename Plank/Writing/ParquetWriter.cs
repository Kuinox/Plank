using System.Buffers.Binary;
using System.Collections.Immutable;
using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Schema;
using Plank.Writing.PageStrategy;
using Plank.Writing.Thrift;
using TextEncoding = System.Text.Encoding;

namespace Plank.Writing;

public sealed class ParquetWriter : IDisposable
{
    static readonly byte[] _fileMagic = "PAR1"u8.ToArray();

    IParquetWriteSource _destination = null!;
    readonly ParquetSchema _schema;
    readonly ParquetWriterOptions _options;
    string? _createdBy;
    ParquetKeyValueMetadata[] _keyValueMetadata;
    bool[]? _retainedInt96TimestampOrders;
    bool[]? _retainedUndefinedOrders;
    internal readonly Column[] ColumnsByOrdinal;
    readonly PageStrategyContext[] _pageStrategyContextsByOrdinal;
    internal readonly ImmutableArray<ImmutableArray<string>> ColumnPathsByOrdinal;
    internal readonly LeafProjectionInfo[] ColumnProjectionInfosByOrdinal;
    internal readonly int ColumnCount;
    internal readonly BufferWriterFactory BufferWriters;
    internal readonly ParquetFileVersion FileVersion;
    internal readonly ParquetDataPageVersion DataPageVersion;
    internal readonly ResolvedCompression[] ColumnCompressionsByOrdinal;
    internal readonly bool WritePageIndexes;
    readonly ParquetSortingColumn[] _sortingColumns;
    internal ReadOnlySpan<ParquetSortingColumn> SortingColumns
        => _replacingLatestRowGroup
            ? LatestSortingOrder is { } order ? order.GetVerifiedColumns() : []
            : _sortingColumns;
    internal AppendSortingOrder? LatestSortingOrder { get; private set; }
    internal bool HasRetainedInt96TimestampOrder(int columnOrdinal)
        => _retainedInt96TimestampOrders?[columnOrdinal] == true;
    internal readonly bool WritePageCrc;
    internal readonly ColumnChunkMetadata[] OpenRowGroupColumnMetadata;
    readonly RowGroupWriter _rowGroupWriter;
    readonly List<ISerializedColumn> _serializedColumns;
    internal BufferWriter SerializedRowGroupsMetadata;
    internal BufferWriter SerializedFileMetadata;
    internal long FileOffset;
    int _rowGroupCount;
    long _totalRowCount;
    LatestRowGroupValues? _latestRowGroupValues;
    bool _untouchedAppendFooter;
    byte[]? _latestRowGroupMetadata;
    long _latestRowGroupOffset;
    long _originalFooterOffset;
    // The original in-place footer stays available for rollback until the first import commits.
    ParquetBuffer _retainedFooter;
    uint _latestRowCount;
    bool _replacingLatestRowGroup;
    bool _rowGroupOpen;
    bool _fileClosed;
    bool _disposed;

    internal ParquetWriter(Stream stream, ParquetSchema schema, ParquetWriterOptions options)
        : this(new StreamParquetSource(stream), schema, options, appendOptions: null)
    {
    }

    internal ParquetWriter(Stream stream, ParquetSchema schema, ParquetAppendOptions options)
        : this(new StreamParquetSource(stream), schema, options)
    {
    }

    ParquetWriter(StreamParquetSource source, ParquetSchema schema, ParquetAppendOptions options)
        : this(source, source, schema, options)
    {
    }

    internal ParquetWriter(IParquetWriteSource destination, ParquetSchema schema, ParquetWriterOptions options,
        bool truncate = false)
        : this(destination, schema, options, appendOptions: null, truncate: truncate)
    {
    }

    internal ParquetWriter(IParquetReadSource source, IParquetWriteSource destination, ParquetSchema schema,
        ParquetAppendOptions options)
        : this(destination, schema, options.WriterOptions, options, source)
    {
    }

    ParquetWriter(IParquetWriteSource destination, ParquetSchema schema, ParquetWriterOptions options,
        ParquetAppendOptions? appendOptions, IParquetReadSource? appendSource = null, bool truncate = false)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(options);

        _schema = schema;
        _options = options;
        if (appendOptions is null)
            _options.Validate();
        else
            appendOptions.Validate();
        _createdBy = null;
        _keyValueMetadata = [];
        ColumnsByOrdinal = _schema.Columns.IsDefault ? [] : _schema.Columns.ToArray();
        ColumnPathsByOrdinal = _schema.LeafPaths;
        ColumnProjectionInfosByOrdinal = _schema.LeafProjectionInfos.IsDefault || _schema.LeafProjectionInfos.Length == 0
            ? ColumnsByOrdinal.Select(static c => new LeafProjectionInfo(IsList: false, ListOptional: false,
                ElementOptional: false, MaxRepetitionLevel: 0,
                MaxDefinitionLevel: c.Options.Repetition == ParquetRepetition.Optional ? 1 : 0)).ToArray()
            : _schema.LeafProjectionInfos.ToArray();
        if (ColumnPathsByOrdinal.Length != ColumnsByOrdinal.Length)
            throw new InvalidOperationException("Leaf path projection did not match projected column count.");
        if (ColumnProjectionInfosByOrdinal.Length != ColumnsByOrdinal.Length)
            throw new InvalidOperationException("Leaf projection metadata did not match projected column count.");
        ColumnCount = ColumnsByOrdinal.Length;
        _pageStrategyContextsByOrdinal = CreateColumnPageStrategyContexts(ColumnsByOrdinal,
            _options.TargetDataPageSizeBytes);
        BufferWriters = new BufferWriterFactory(_options.BufferPool, _options.BufferChunkSizeBytes,
            _options.InitialPageBufferBytes, _options.InitialColumnBufferBytes, _options.BufferChunkSizeBytes,
            _options.TargetDataPageSizeBytes);
        FileVersion = _options.FileVersion;
        DataPageVersion = _options.DataPageVersion;
        ColumnCompressionsByOrdinal = ResolveColumnCompressions(ColumnsByOrdinal, _options);
        WritePageIndexes = _options.WritePageIndexes;
        _sortingColumns = ValidateSortingColumns(_options.SortingColumns, ColumnCount);
        WritePageCrc = _options.WritePageCrc;
        OpenRowGroupColumnMetadata = ColumnCount == 0 ? [] : new ColumnChunkMetadata[ColumnCount];
        _rowGroupWriter = new RowGroupWriter(this);
        _serializedColumns = [];
        SerializedRowGroupsMetadata = BufferWriters.CreateMetadataBufferWriter();
        SerializedFileMetadata = BufferWriters.CreateMetadataBufferWriter();
        FileOffset = 0;
        if (appendOptions is null)
        {
            _createdBy = options.CreatedBy;
            _keyValueMetadata = SnapshotMetadata(options.KeyValueMetadata);
            try
            {
                // Merger construction must finish schema-dependent option validation before clearing a file.
                if (truncate)
                    destination.SetLength(0);
                OpenFile(destination);
            }
            catch
            {
                ReleaseBuffers();
                throw;
            }
        }
        else
        {
            try
            {
                OpenAppendFile(appendSource ?? throw new ArgumentNullException(nameof(appendSource)), destination,
                    appendOptions);
            }
            catch
            {
                ReleaseBuffers();
                throw;
            }
        }
    }

    internal (int RowGroupCount, long RowCount) CommittedCounts => (_rowGroupCount, _totalRowCount);

    public uint RowApiMaxParallelism
    {
        get
        {
            ThrowIfDisposed();
            return _options.RowApiMaxParallelism;
        }
    }

    /// <summary>Creates a column that can be serialized and written in any number of row groups.</summary>
    /// <remarks>
    /// The writer keeps the column and its pooled buffers until the file is closed or the writer is disposed, so
    /// create it once and reuse it. For a column used in a single row group, use
    /// <see cref="RowGroupWriter.CreateSerializedColumn{T}"/>, which gives its buffers back when the row group completes.
    /// </remarks>
    public SerializedColumn<T> CreateSerializedColumn<T>(LeafColumn column)
    {
        var serialized = CreateSerializedColumnCore<T>(column, rowGroupScoped: false);
        _serializedColumns.Add(serialized);
        return serialized;
    }

    internal SerializedColumn<T> CreateRowGroupSerializedColumn<T>(LeafColumn column)
    {
        var serialized = CreateSerializedColumnCore<T>(column, rowGroupScoped: true);
        _rowGroupWriter.TrackColumn(serialized);
        return serialized;
    }

    SerializedColumn<T> CreateSerializedColumnCore<T>(LeafColumn column, bool rowGroupScoped)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(column);
        var ordinal = GetColumnOrdinal(column);
        var retainedValues = _latestRowGroupValues?.GetValues<T>(checked((int)ordinal));
        return new SerializedColumn<T>(this, column, _options.InitialPageCapacity, retainedValues, rowGroupScoped);
    }

    internal void TrackRowGroupColumn(ISerializedColumn serialized)
        => _rowGroupWriter.TrackColumn(serialized);

    internal int TrackedSerializedColumnCount => _serializedColumns.Count + _rowGroupWriter.TrackedColumnCount;

    /// <summary>Starts a new file on a stream while retaining the writer's reusable buffers.</summary>
    /// <remarks>
    /// The writer takes ownership of <paramref name="stream"/>. It closes the current stream before switching to a
    /// different one, and closes the active stream when the file is finished or the writer is disposed.
    /// </remarks>
    public void Reset(Stream stream)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(stream);
        if (_rowGroupOpen)
            throw new InvalidOperationException("Cannot reset while a row group is open.");
        var streamSource = _destination as StreamParquetSource;
        if (ReferenceEquals(stream, streamSource?.Stream))
        {
            Reset(_destination);
            return;
        }

        CloseCurrentFile();
        try
        {
            if (streamSource is null)
                streamSource = new StreamParquetSource(stream);
            else
            {
                streamSource.Reset(stream);
                if (stream.CanSeek)
                    streamSource.SetLength(0);
            }

            OpenFile(streamSource);
        }
        catch
        {
            // Ownership has transferred, even when positioning, truncating, or writing the header fails.
            _fileClosed = true;
            if (streamSource is not null && ReferenceEquals(stream, streamSource.Stream))
                streamSource.Close();
            else
                stream.Dispose();
            throw;
        }
    }

    /// <summary>Starts a new file on a caller-owned destination while retaining the writer's reusable buffers.</summary>
    /// <remarks>
    /// The writer calls <see cref="IParquetWriteSource.Close"/> when it finishes with a destination, but never calls
    /// <see cref="IDisposable.Dispose"/> on a caller-provided destination.
    /// </remarks>
    public void Reset(IParquetWriteSource destination)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(destination);
        if (_rowGroupOpen)
            throw new InvalidOperationException("Cannot reset while a row group is open.");

        if (ReferenceEquals(destination, _destination))
            PrepareCurrentFileForReset();
        else
            CloseCurrentFile();
        OpenFile(destination);
    }

    internal (int RowGroupCount, long RowCount) ImportFile(IParquetReadSource source, ParquetReader reader,
        bool preserveMetadata)
    {
        ThrowIfFileClosed();
        ArgumentNullException.ThrowIfNull(source);
        if (_rowGroupOpen)
            throw new InvalidOperationException("Cannot merge a file while a row group is open.");
        if (ParquetSourceIdentity.AreSame(source, _destination))
            throw new ArgumentException("The merge source and destination must be different.", nameof(source));

        reader.Reset(source);
        var metadata = reader.PhysicalReader.Metadata;
        MutationSchemaValidator.Validate(_schema, metadata);
        if (metadata.RowGroupCount > int.MaxValue - _rowGroupCount)
            throw new InvalidOperationException($"Cannot write more than {int.MaxValue} row groups to one file.");

        var importedRowCount = ValidateImport(metadata, ColumnCount);
        _ = checked(_totalRowCount + importedRowCount);
        var importedCreatedBy = preserveMetadata ? _options.CreatedBy ?? DecodeCreatedBy(metadata) : _createdBy;
        var importedKeyValueMetadata = preserveMetadata
            ? MergeMetadata(metadata, _options.KeyValueMetadata)
            : _keyValueMetadata;
        var undefinedOrders = ReadUndefinedOrders(metadata.FooterBytes);
        var fileOffsetBeforeImport = FileOffset;
        var metadataLengthBeforeImport = SerializedRowGroupsMetadata.WrittenLength;
        var rowGroupCountBeforeImport = _rowGroupCount;
        var totalRowCountBeforeImport = _totalRowCount;

        try
        {
            TruncateRetainedFooter();
            using var copyBuffer = _options.BufferPool.Rent(64 * 1024);
            for (var rowGroupOrdinal = 0; rowGroupOrdinal < metadata.RowGroupCount; rowGroupOrdinal++)
                if (metadata.RowGroups[rowGroupOrdinal].RowCount != 0)
                    ImportRowGroup(source, reader.PhysicalReader, metadata, rowGroupOrdinal, undefinedOrders,
                        copyBuffer.Span);
        }
        catch
        {
            FileOffset = fileOffsetBeforeImport;
            _rowGroupCount = rowGroupCountBeforeImport;
            _totalRowCount = totalRowCountBeforeImport;
            SerializedRowGroupsMetadata.Truncate(metadataLengthBeforeImport);
            SerializedFileMetadata.Reset();
            _destination.SetLength(checked((ulong)fileOffsetBeforeImport));
            if (!_retainedFooter.IsEmpty)
                RestoreRetainedFooter(fileOffsetBeforeImport);
            throw;
        }

        _retainedFooter.Dispose();
        if (preserveMetadata)
        {
            _createdBy = importedCreatedBy;
            _keyValueMetadata = importedKeyValueMetadata;
        }
        return (_rowGroupCount - rowGroupCountBeforeImport, importedRowCount);
    }

    public RowGroupWriter StartRowGroup()
    {
        ThrowIfFileClosed();
        if (_rowGroupOpen)
            throw new InvalidOperationException("A row group is already open for this writer.");
        if (_rowGroupCount == int.MaxValue)
            throw new InvalidOperationException($"Cannot write more than {int.MaxValue} row groups to one file.");

        if (_latestRowGroupMetadata is not null)
            PrepareLatestRowGroupReplacement();
        else
            TruncateUntouchedAppendFooter();

        _rowGroupOpen = true;
        if (ColumnCount == 0)
        {
            ParquetMetadataThriftWriter.WriteRowGroup(ref SerializedRowGroupsMetadata, ColumnsByOrdinal,
                ColumnPathsByOrdinal.AsSpan(), OpenRowGroupColumnMetadata, SortingColumns, 0);
            CompleteOpenRowGroup(0);
        }

        _rowGroupWriter.ResetForNewRowGroup();
        return _rowGroupWriter;
    }

    public void CloseFile()
    {
        ThrowIfDisposed();
        FinishFile();
        ReleaseBuffers();
    }

    /// <summary>
    /// Releases the writer's pooled buffers and its destination.
    /// </summary>
    /// <remarks>
    /// Disposing does not finish the file — call <see cref="CloseFile"/> for that. A parquet file is only valid once
    /// its footer has been written, and committing one implicitly here would turn a failure part-way through writing
    /// into a truncated file that still looks closed. Dispose is the cleanup path: it makes
    /// <c>using var writer = ...</c> release buffers and close the destination even when an exception escapes
    /// before <see cref="CloseFile"/>. It is safe to call after <see cref="CloseFile"/>, and more than once.
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        ReleaseBuffers();
        CloseCurrentFile();
    }

    internal void FinishFile()
    {
        ThrowIfFileClosed();
        if (_rowGroupOpen)
            throw new InvalidOperationException("Cannot close the file while a row group is still open.");

        if (_latestRowGroupMetadata is not null)
            RestoreUnchangedLatestRowGroup();
        else
            TruncateUntouchedAppendFooter();
        TruncateRetainedFooter();
        WriteFileFooter();
        _destination.Flush();
        CloseCurrentFile();
    }

    void ThrowIfFileClosed()
    {
        ThrowIfDisposed();
        if (_fileClosed)
            throw new InvalidOperationException("The current file is closed. Call Reset(file) to start a new file.");
    }

    internal void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ParquetWriter));
    }

    void CloseCurrentFile()
    {
        if (_fileClosed)
            return;
        _destination.Close();
        _fileClosed = true;
    }

    void PrepareCurrentFileForReset()
    {
        _destination.SetLength(0);
    }

    internal uint GetColumnOrdinal(LeafColumn column)
    {
        var ordinal = column.Ordinal;
        if ((uint)ordinal < (uint)ColumnsByOrdinal.Length &&
            ReferenceEquals(ColumnsByOrdinal[ordinal], column.Column))
            return (uint)ordinal;

        throw new ArgumentException("Leaf column does not belong to this writer's schema.", nameof(column));
    }

    internal PageStrategyContext GetPageStrategyContext(uint columnOrdinal)
        => _pageStrategyContextsByOrdinal[columnOrdinal];

    static PageStrategyContext[] CreateColumnPageStrategyContexts(Column[] columns, uint targetDataPageSizeBytes)
    {
        if (columns.Length == 0)
            return [];

        var result = new PageStrategyContext[columns.Length];
        for (var i = 0; i < result.Length; i++)
            result[i] = new PageStrategyContext(columns[i].PageStrategy
                ?? new DefaultStrategy(columns[i], targetDataPageSizeBytes));
        return result;
    }

    static ParquetSortingColumn[] ValidateSortingColumns(
        System.Collections.Immutable.ImmutableArray<ParquetSortingColumn> sortingColumns, int columnCount)
    {
        if (sortingColumns.IsDefaultOrEmpty)
            return [];

        var result = sortingColumns.ToArray();
        for (var i = 0; i < result.Length; i++)
        {
            var columnOrdinal = result[i].ColumnOrdinal;
            if ((uint)columnOrdinal >= (uint)columnCount)
                throw new ArgumentOutOfRangeException(nameof(ParquetWriterOptions.SortingColumns), columnOrdinal,
                    $"Sorting column ordinal must be between zero and {columnCount - 1}.");
            for (var previous = 0; previous < i; previous++)
                if (result[previous].ColumnOrdinal == columnOrdinal)
                    throw new ArgumentException($"Sorting column ordinal {columnOrdinal} is declared more than once.",
                        nameof(ParquetWriterOptions.SortingColumns));
        }
        return result;
    }

    static ResolvedCompression[] ResolveColumnCompressions(Column[] columns, ParquetWriterOptions options)
    {
        if (columns.Length == 0)
            return [];

        var result = new ResolvedCompression[columns.Length];
        for (var i = 0; i < result.Length; i++)
        {
            var columnOptions = columns[i].Options;
            var compression = columnOptions.Compression ?? options.Compression;
            var configuredLevel = columnOptions.CompressionLevel;
            if (!configuredLevel.HasValue && !columnOptions.Compression.HasValue)
                configuredLevel = options.CompressionLevel;
            var level = CompressionConfiguration.ResolveLevel(compression, configuredLevel,
                nameof(ColumnOptions.Compression), nameof(ColumnOptions.CompressionLevel));
            result[i] = new ResolvedCompression(compression, level);
        }
        return result;
    }

    internal void WriteBuffer(ref BufferWriter buffer)
    {
        buffer.WriteTo(_destination, checked((ulong)FileOffset));
        FileOffset = checked(FileOffset + buffer.WrittenLength);
    }

    internal void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        _destination.Write(checked((ulong)FileOffset), bytes);
        FileOffset = checked(FileOffset + bytes.Length);
    }

    void OpenFile(IParquetWriteSource destination)
    {
        _retainedInt96TimestampOrders = null;
        _retainedUndefinedOrders = null;
        _destination = destination;
        _fileClosed = false;
        _rowGroupCount = 0;
        _totalRowCount = 0;
        _rowGroupOpen = false;
        _latestRowGroupValues = null;
        LatestSortingOrder = null;
        _latestRowGroupMetadata = null;
        _replacingLatestRowGroup = false;
        _untouchedAppendFooter = false;
        _retainedFooter.Dispose();
        FileOffset = 0;
        if (!SerializedRowGroupsMetadata.IsInitialized)
            SerializedRowGroupsMetadata = BufferWriters.CreateMetadataBufferWriter();
        else
            SerializedRowGroupsMetadata.Reset();
        if (!SerializedFileMetadata.IsInitialized)
            SerializedFileMetadata = BufferWriters.CreateMetadataBufferWriter();
        else
            SerializedFileMetadata.Reset();
        WriteFileHeader();
    }

    void OpenAppendFile(IParquetReadSource source, IParquetWriteSource destination,
        ParquetAppendOptions appendOptions)
    {
        using var reader = new ParquetReader(_schema, new ParquetReaderOptions
        {
            BufferPool = _options.BufferPool,
            Strict = true
        });
        reader.Reset(source);
        var metadata = reader.PhysicalReader.Metadata;
        MutationSchemaValidator.Validate(_schema, metadata);
        _ = ValidateImport(metadata, ColumnCount);
        _retainedInt96TimestampOrders = ReadInt96TimestampOrders(metadata.FooterBytes);
        _retainedUndefinedOrders = ReadUndefinedOrders(metadata.FooterBytes);

        var appendLatest = appendOptions.AppendToLatestRowGroup && metadata.RowGroupCount > 0 &&
            metadata.RowGroups[metadata.RowGroupCount - 1].RowCount != 0;
        var retainedRowGroupCount = metadata.RowGroupCount - (appendLatest ? 1 : 0);
        if (appendLatest)
        {
            var latestOrdinal = metadata.RowGroupCount - 1;
            var latestPhysical = metadata.RowGroups[latestOrdinal];
            _latestRowGroupValues = LatestRowGroupValues.Read(reader.RowGroups[latestOrdinal], ColumnsByOrdinal);
            var sourceSorting = metadata.RowGroupSortingColumns(latestOrdinal).ToArray();
            // A different requested order is not established for the retained rows.
            LatestSortingOrder = new AppendSortingOrder(
                _sortingColumns.Length == 0 || _sortingColumns.SequenceEqual(sourceSorting) ? sourceSorting : []);
            var latestRelativeOffset = checked((int)(latestPhysical.MetadataOffset - metadata.FooterOffset));
            _latestRowGroupMetadata = metadata.FooterBytes
                .Slice(latestRelativeOffset, latestPhysical.MetadataLength).ToArray();
            _latestRowGroupOffset = checked((long)GetLatestRowGroupReplacementOffset(metadata));
            _originalFooterOffset = checked((long)metadata.FooterOffset);
            _latestRowCount = checked((uint)latestPhysical.RowCount);
        }

        SerializedRowGroupsMetadata.Reset();
        long totalRowCount = 0;
        var nonEmptyRowGroupCount = 0;
        for (var i = 0; i < retainedRowGroupCount; i++)
        {
            var rowGroup = metadata.RowGroups[i];
            if (rowGroup.RowCount == 0)
                continue;
            nonEmptyRowGroupCount++;
            var relativeOffset = checked((int)(rowGroup.MetadataOffset - metadata.FooterOffset));
            WriteRetainedRowGroup(metadata.FooterBytes.Slice(relativeOffset, rowGroup.MetadataLength));
            totalRowCount = checked(totalRowCount + checked((long)rowGroup.RowCount));
        }

        if (appendOptions.PreserveExistingMetadata)
        {
            _createdBy = _options.CreatedBy ?? DecodeCreatedBy(metadata);
            _keyValueMetadata = MergeMetadata(metadata, _options.KeyValueMetadata);
        }
        else
        {
            _createdBy = _options.CreatedBy;
            _keyValueMetadata = SnapshotMetadata(_options.KeyValueMetadata);
        }

        _destination = destination;
        _fileClosed = false;
        _rowGroupCount = nonEmptyRowGroupCount;
        _totalRowCount = totalRowCount;
        _rowGroupOpen = false;
        FileOffset = checked((long)metadata.FooterOffset);
        _untouchedAppendFooter = ParquetSourceIdentity.AreSame(source, destination);
        if (!_untouchedAppendFooter)
        {
            // A separate destination must receive the retained pages too. If custom adapters alias the
            // same storage this is still safe: each source range is written back at its original offset.
            using var copyBuffer = _options.BufferPool.Rent(64 * 1024);
            FileOffset = 0;
            CopyRange(source, 0, metadata.FooterOffset, copyBuffer.Span);
            destination.SetLength(checked((ulong)FileOffset));
        }
        else if (appendOptions.DeferFooterTruncation && !appendLatest)
        {
            // In-place merge: also keep the committed footer bytes so a rolled-back import can restore them.
            _retainedFooter = metadata.FooterBuffer.RetainSlice(0, metadata.FooterByteCount);
        }
        SerializedFileMetadata.Reset();
    }

    // Puts the original footer back after the first import into an in-place destination failed, so the
    // destination is the readable file it was before the merge started. Best effort: the import's own exception
    // is what the caller sees.
    void RestoreRetainedFooter(long footerOffset)
    {
        try
        {
            _destination.Write(checked((ulong)footerOffset), _retainedFooter.Span);
            var trailerOffset = checked(footerOffset + _retainedFooter.Length);
            var endOffset = WriteFooterTrailer(trailerOffset, _retainedFooter.Length);
            _destination.SetLength(checked((ulong)endOffset));
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException)
        {
        }
    }

    void TruncateRetainedFooter()
    {
        if (_retainedFooter.IsEmpty)
            return;
        _destination.SetLength(checked((ulong)FileOffset));
    }

    static ulong GetLatestRowGroupReplacementOffset(Reading.Physical.ParquetFileMetadata metadata)
    {
        var latestOrdinal = metadata.RowGroupCount - 1;
        var replacementOffset = metadata.FooterOffset;
        for (var column = 0; column < metadata.RowGroups[latestOrdinal].ColumnCount; column++)
            replacementOffset = Math.Min(replacementOffset, metadata.ColumnChunk(latestOrdinal, column).ChunkOffset);

        // RowGroup.file_offset is advisory, not a safe truncation boundary. Other writers may also place
        // earlier groups' indexes or Bloom filters after the latest group's pages. Keep the original data
        // section in those layouts and write replacement pages at the footer instead of erasing live data.
        for (var group = 0; group < latestOrdinal; group++)
            for (var column = 0; column < metadata.RowGroups[group].ColumnCount; column++)
            {
                var chunk = metadata.ColumnChunk(group, column);
                if (checked(chunk.ChunkOffset + chunk.TotalCompressedSize) > replacementOffset ||
                    chunk.ColumnIndexLength != 0 &&
                    checked(chunk.ColumnIndexOffset + chunk.ColumnIndexLength) > replacementOffset ||
                    chunk.OffsetIndexLength != 0 &&
                    checked(chunk.OffsetIndexOffset + chunk.OffsetIndexLength) > replacementOffset ||
                    chunk.HasBloomFilter && (chunk.BloomFilterLength == 0 ||
                        checked(chunk.BloomFilterOffset + chunk.BloomFilterLength) > replacementOffset))
                    return metadata.FooterOffset;
            }
        return replacementOffset;
    }

    void TruncateUntouchedAppendFooter()
    {
        if (!_untouchedAppendFooter)
            return;
        _destination.SetLength(checked((ulong)FileOffset));
        _untouchedAppendFooter = false;
    }

    void PrepareLatestRowGroupReplacement()
    {
        _destination.SetLength(checked((ulong)_latestRowGroupOffset));
        _untouchedAppendFooter = false;
        FileOffset = _latestRowGroupOffset;
        _latestRowGroupMetadata = null;
        _replacingLatestRowGroup = true;
    }

    void RestoreUnchangedLatestRowGroup()
    {
        if (_latestRowGroupMetadata is not { } metadata)
            return;

        WriteRetainedRowGroup(metadata);
        _rowGroupCount++;
        _totalRowCount = checked(_totalRowCount + _latestRowCount);
        _destination.SetLength(checked((ulong)_originalFooterOffset));
        _untouchedAppendFooter = false;
        FileOffset = _originalFooterOffset;
        _latestRowGroupMetadata = null;
        _latestRowGroupValues = null;
        LatestSortingOrder = null;
    }

    static string? DecodeCreatedBy(Reading.Physical.ParquetFileMetadata metadata)
        => metadata.HasCreatedBy ? TextEncoding.UTF8.GetString(metadata.CreatedByUtf8) : null;

    static ParquetKeyValueMetadata[] MergeMetadata(Reading.Physical.ParquetFileMetadata metadata,
        IReadOnlyList<ParquetKeyValueMetadata> additions)
    {
        if (metadata.KeyValueMetadataCount == 0)
            return SnapshotMetadata(additions);

        var result = new ParquetKeyValueMetadata[checked(metadata.KeyValueMetadataCount + additions.Count)];
        for (var i = 0; i < metadata.KeyValueMetadataCount; i++)
        {
            var entry = metadata.KeyValueMetadata[i];
            var key = TextEncoding.UTF8.GetString(metadata.KeyValueMetadataKeyUtf8(i));
            var value = entry.HasValue ? TextEncoding.UTF8.GetString(metadata.KeyValueMetadataValueUtf8(i)) : null;
            result[i] = new ParquetKeyValueMetadata(key, value);
        }
        for (var i = 0; i < additions.Count; i++)
            result[metadata.KeyValueMetadataCount + i] = additions[i];
        return result;
    }

    static ParquetKeyValueMetadata[] SnapshotMetadata(IReadOnlyList<ParquetKeyValueMetadata> metadata)
        => metadata.Count == 0 ? [] : metadata.ToArray();

    internal static long ValidateImport(Reading.Physical.ParquetFileMetadata metadata, int columnCount)
    {
        long rowCount = 0;
        for (var rowGroupOrdinal = 0; rowGroupOrdinal < metadata.RowGroupCount; rowGroupOrdinal++)
        {
            var rowGroup = metadata.RowGroups[rowGroupOrdinal];
            // Empty groups are omitted, so none of their chunks will be read or relocated.
            if (rowGroup.RowCount == 0)
                continue;
            if (rowGroup.ColumnCount != columnCount)
                throw new CorruptParquetException(
                    $"Row group {rowGroupOrdinal} has {rowGroup.ColumnCount} columns; expected {columnCount}.");
            rowCount = checked(rowCount + checked((long)rowGroup.RowCount));
            for (var columnOrdinal = 0; columnOrdinal < rowGroup.ColumnCount; columnOrdinal++)
                ValidateImportChunk(metadata.ColumnChunk(rowGroupOrdinal, columnOrdinal), metadata.FooterOffset);
        }

        return rowCount;
    }

    static void ValidateImportChunk(Reading.Physical.ParquetColumnChunkInfo chunk, ulong footerOffset)
    {
        ValidateImportRange(chunk.ChunkOffset, chunk.TotalCompressedSize, footerOffset, "column chunk");
        var chunkEnd = checked(chunk.ChunkOffset + chunk.TotalCompressedSize);
        if (chunk.DataPageOffset < chunk.ChunkOffset || chunk.DataPageOffset >= chunkEnd)
            throw new CorruptParquetException("Column data page offset is outside its column chunk.");
        if (chunk.DictionaryPageOffset != 0 &&
            (chunk.DictionaryPageOffset < chunk.ChunkOffset || chunk.DictionaryPageOffset >= chunkEnd))
            throw new CorruptParquetException("Column dictionary page offset is outside its column chunk.");
        if (chunk.ColumnIndexLength != 0)
            ValidateImportRange(chunk.ColumnIndexOffset, chunk.ColumnIndexLength, footerOffset, "column index");
        if (chunk.BloomFilterLength != 0)
            ValidateImportRange(chunk.BloomFilterOffset, chunk.BloomFilterLength, footerOffset, "Bloom filter");
        if (chunk.OffsetIndexLength != 0)
        {
            if (chunk.OffsetIndexLength > int.MaxValue)
                throw new NotSupportedException("Offset indexes larger than Int32.MaxValue are not supported.");
            ValidateImportRange(chunk.OffsetIndexOffset, chunk.OffsetIndexLength, footerOffset, "offset index");
        }
    }

    static void ValidateImportRange(ulong offset, ulong length, ulong footerOffset, string name)
    {
        if (length == 0 || offset < (ulong)_fileMagic.Length || offset > footerOffset ||
            length > footerOffset - offset)
            throw new CorruptParquetException(
                $"The {name} at offset {offset} with length {length} is outside the source data section.");
        if (offset > long.MaxValue || length > long.MaxValue)
            throw new NotSupportedException($"The {name} exceeds the supported stream offset range.");
    }

    void ImportRowGroup(IParquetReadSource source, Reading.Physical.ParquetFileReader physicalReader,
        Reading.Physical.ParquetFileMetadata sourceMetadata, int rowGroupOrdinal, bool[]? undefinedOrders,
        Span<byte> copyBuffer)
    {
        var rowGroup = sourceMetadata.RowGroups[rowGroupOrdinal];
        for (var columnOrdinal = 0; columnOrdinal < rowGroup.ColumnCount; columnOrdinal++)
        {
            var sourceChunk = sourceMetadata.ColumnChunk(rowGroupOrdinal, columnOrdinal);
            ref var importedChunk = ref OpenRowGroupColumnMetadata[columnOrdinal];
            importedChunk = default;
            var destinationChunkOffset = FileOffset;
            var relocation = checked(destinationChunkOffset - checked((long)sourceChunk.ChunkOffset));
            CopyRange(source, sourceChunk.ChunkOffset, sourceChunk.TotalCompressedSize, copyBuffer);
            importedChunk.DataPageOffset = RelocateOffset(sourceChunk.DataPageOffset, relocation);
            importedChunk.DictionaryPageOffset = RelocateOffset(sourceChunk.DictionaryPageOffset, relocation);
            importedChunk.ValueCount = checked((long)sourceChunk.ValueCount);
            importedChunk.TotalUncompressedSize = checked((long)sourceChunk.TotalUncompressedSize);
            importedChunk.TotalCompressedSize = checked((long)sourceChunk.TotalCompressedSize);
            importedChunk.Compression = sourceChunk.Compression;
            importedChunk.HasDictionaryPage = sourceChunk.DictionaryPageOffset != 0;
        }

        for (var columnOrdinal = 0; columnOrdinal < rowGroup.ColumnCount; columnOrdinal++)
        {
            var sourceChunk = sourceMetadata.ColumnChunk(rowGroupOrdinal, columnOrdinal);
            ref var importedChunk = ref OpenRowGroupColumnMetadata[columnOrdinal];
            if (sourceChunk.HasBloomFilter)
            {
                importedChunk.BloomFilterOffset = FileOffset;
                if (sourceChunk.BloomFilterLength != 0)
                {
                    importedChunk.BloomFilterLength = sourceChunk.BloomFilterLength;
                    CopyRange(source, sourceChunk.BloomFilterOffset, sourceChunk.BloomFilterLength, copyBuffer);
                }
                else
                {
                    using var bloomFilter = physicalReader.OpenBloomFilter(rowGroupOrdinal, columnOrdinal);
                    SerializedFileMetadata.Reset();
                    ParquetMetadataThriftWriter.WriteBloomFilterHeader(ref SerializedFileMetadata,
                        bloomFilter.BitsetSizeBytes);
                    importedChunk.BloomFilterLength = checked((uint)(SerializedFileMetadata.WrittenLength +
                        bloomFilter.BitsetSizeBytes));
                    WriteBuffer(ref SerializedFileMetadata);
                    WriteBytes(bloomFilter.Bitset);
                }
            }
            // The destination always declares TYPE_ORDER; that order cannot carry an INT96 ColumnIndex, nor one
            // whose order the source did not define.
            if (sourceChunk.ColumnIndexLength != 0 && ColumnsByOrdinal[columnOrdinal].PhysicalType != ParquetPhysicalType.Int96
                && undefinedOrders?[columnOrdinal] != true)
            {
                importedChunk.ColumnIndexOffset = FileOffset;
                importedChunk.ColumnIndexLength = sourceChunk.ColumnIndexLength;
                CopyRange(source, sourceChunk.ColumnIndexOffset, sourceChunk.ColumnIndexLength, copyBuffer);
            }
            if (sourceChunk.OffsetIndexLength == 0)
                continue;

            using var offsetIndex = _options.BufferPool.Rent(sourceChunk.OffsetIndexLength);
            source.ReadExactly(sourceChunk.OffsetIndexOffset,
                offsetIndex.Span[..checked((int)sourceChunk.OffsetIndexLength)]);
            SerializedFileMetadata.Reset();
            var relocation = checked(importedChunk.DataPageOffset - checked((long)sourceChunk.DataPageOffset));
            ParquetMetadataThriftWriter.RelocateOffsetIndex(ref SerializedFileMetadata,
                offsetIndex.Span[..checked((int)sourceChunk.OffsetIndexLength)], relocation, _options.BufferPool);
            importedChunk.OffsetIndexOffset = FileOffset;
            importedChunk.OffsetIndexLength = checked((uint)SerializedFileMetadata.WrittenLength);
            WriteBuffer(ref SerializedFileMetadata);
        }

        ParquetMetadataThriftWriter.WriteImportedRowGroup(ref SerializedRowGroupsMetadata, ColumnsByOrdinal,
            ColumnPathsByOrdinal.AsSpan(), OpenRowGroupColumnMetadata, sourceMetadata, rowGroupOrdinal, rowGroup.RowCount,
            undefinedOrders);
        _rowGroupCount++;
        _totalRowCount = checked(_totalRowCount + checked((long)rowGroup.RowCount));
    }

    void CopyRange(IParquetReadSource source, ulong offset, ulong length, Span<byte> buffer)
    {
        var remaining = length;
        while (remaining > 0)
        {
            var count = checked((int)Math.Min(remaining, (ulong)buffer.Length));
            source.ReadExactly(offset, buffer[..count]);
            _destination.Write(checked((ulong)FileOffset), buffer[..count]);
            FileOffset = checked(FileOffset + count);
            offset += (uint)count;
            remaining -= (uint)count;
        }
    }

    static long RelocateOffset(ulong offset, long relocation)
        => offset == 0 ? 0 : checked(checked((long)offset) + relocation);

    void ReleaseBuffers()
    {
        _retainedFooter.Dispose();
        SerializedRowGroupsMetadata.Dispose();
        SerializedFileMetadata.Dispose();
        _rowGroupWriter.ReleaseBuffers();
        for (var i = 0; i < _serializedColumns.Count; i++)
            _serializedColumns[i].ReleaseBuffers();
    }

    void WriteFileHeader()
    {
        _destination.Write(checked((ulong)FileOffset), _fileMagic);
        FileOffset = checked(FileOffset + _fileMagic.Length);
    }

    bool[]? ReadInt96TimestampOrders(ReadOnlySpan<byte> footer)
    {
        if (!Array.Exists(ColumnsByOrdinal, static column => column.PhysicalType == ParquetPhysicalType.Int96))
            return null;

        var reader = new CompactProtocolReader(footer);
        reader.BeginRootStruct();
        while (reader.TryReadFieldHeader(out var id, out var type, out var inlineBool))
        {
            if (id != 7) // FileMetaData.column_orders
            {
                reader.Skip(type, inlineBool);
                continue;
            }

            if (type != CompactProtocolType.List)
                return null;
            var (count, elementType) = reader.ReadListHeader(type);
            if (count != (uint)ColumnCount || elementType != CompactProtocolType.Struct)
                return null;
            bool[]? orders = null;
            for (var columnOrdinal = 0; columnOrdinal < ColumnCount; columnOrdinal++)
            {
                reader.BeginStruct(elementType);
                while (reader.TryReadFieldHeader(out var order, out var orderType, out var orderBool))
                {
                    if (order == 3 && orderType == CompactProtocolType.Struct &&
                        ColumnsByOrdinal[columnOrdinal].PhysicalType == ParquetPhysicalType.Int96)
                        (orders ??= new bool[ColumnCount])[columnOrdinal] = true;
                    reader.Skip(orderType, orderBool);
                }
            }
            return orders;
        }
        return null;
    }

    // The columns whose bounds have no usable meaning because the source has no TYPE_ORDER for them. Without
    // column_orders the format leaves min_value, max_value and the ColumnIndex undefined.
    bool[]? ReadUndefinedOrders(ReadOnlySpan<byte> footer)
    {
        var undefined = new bool[ColumnCount];
        Array.Fill(undefined, true);
        var reader = new CompactProtocolReader(footer);
        reader.BeginRootStruct();
        while (reader.TryReadFieldHeader(out var id, out var type, out var inlineBool))
        {
            if (id != 7) // FileMetaData.column_orders
            {
                reader.Skip(type, inlineBool);
                continue;
            }

            if (type != CompactProtocolType.List)
                return undefined;
            var (count, elementType) = reader.ReadListHeader(type);
            if (count != (uint)ColumnCount || elementType != CompactProtocolType.Struct)
                return undefined;
            for (var columnOrdinal = 0; columnOrdinal < ColumnCount; columnOrdinal++)
            {
                reader.BeginStruct(elementType);
                while (reader.TryReadFieldHeader(out var order, out var orderType, out var orderBool))
                {
                    // INT96_TIMESTAMP_ORDER (3) is retained when appending; see ReadInt96TimestampOrders.
                    if (order == 1 || order == 3 &&
                        ColumnsByOrdinal[columnOrdinal].PhysicalType == ParquetPhysicalType.Int96)
                        undefined[columnOrdinal] = false;
                    reader.Skip(orderType, orderBool);
                }
            }
            return Array.IndexOf(undefined, true) < 0 ? null : undefined;
        }
        return undefined;
    }

    void WriteRetainedRowGroup(ReadOnlySpan<byte> rowGroup)
    {
        if (_retainedUndefinedOrders is { } undefinedOrders)
            ParquetMetadataThriftWriter.WriteRowGroupWithoutBounds(ref SerializedRowGroupsMetadata, rowGroup,
                undefinedOrders);
        else
            SerializedRowGroupsMetadata.Write(rowGroup);
    }

    void WriteFileFooter()
    {
        SerializedFileMetadata.Reset();
        ParquetMetadataThriftWriter.WriteFileMetaData(ref SerializedFileMetadata, _schema, FileVersion, _rowGroupCount,
            _totalRowCount, ref SerializedRowGroupsMetadata, _createdBy, _keyValueMetadata,
            _retainedInt96TimestampOrders);
        var metadataLength = SerializedFileMetadata.WrittenLength;
        WriteBuffer(ref SerializedFileMetadata);
        FileOffset = WriteFooterTrailer(FileOffset, metadataLength);
    }

    long WriteFooterTrailer(long offset, int metadataLength)
    {
        Span<byte> suffix = stackalloc byte[sizeof(int) + 4];
        BinaryPrimitives.WriteInt32LittleEndian(suffix, metadataLength);
        _fileMagic.CopyTo(suffix[sizeof(int)..]);
        _destination.Write(checked((ulong)offset), suffix);
        return checked(offset + suffix.Length);
    }

    internal void CompleteOpenRowGroup(uint rowCount)
    {
        _rowGroupCount++;
        _totalRowCount = checked(_totalRowCount + rowCount);
        _rowGroupOpen = false;
        if (_replacingLatestRowGroup)
        {
            _latestRowGroupValues = null;
            LatestSortingOrder = null;
            _replacingLatestRowGroup = false;
        }
    }
}

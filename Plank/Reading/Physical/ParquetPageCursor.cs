namespace Plank.Reading.Physical;

using Plank.Reading.Logical;
using Plank.Reading.Logical.Internal;
using Plank.Schema;

public struct ParquetPageCursor : IDisposable
{
    ParquetFileReader? _owner;
    readonly int _generation;
    readonly ParquetColumnChunkInfo _chunk;
    readonly PageMetadataHandle _pageMetadata;
    readonly ParquetPagePruner? _pruner;
    ParquetBuffer _payloadBuffer;
    ReadOnlyMemory<byte> _borrowedPayload;
    long _chunkLength;
    long _offset;
    int _payloadLength;
    int _directPlainWidth;
    bool _blockMode;
    bool _bufferedPage;
    int _remainingSourceBytes;
    internal int RemainingPlainBytes => _remainingSourceBytes;

    /// <summary>Byte offset of the current block within its uncompressed page, or zero for whole pages.</summary>
    public int CurrentBlockOffset { get; private set; }
    int _nextCandidatePageOrdinal;
    int _pendingPageOrdinal;
    ulong _dataValueCount;
    bool _dictionaryPending;
    bool _skippedDataPage;

    internal ParquetPageCursor(ParquetFileReader owner, int generation, int rowGroupOrdinal, int columnOrdinal)
    {
        _owner = owner;
        _generation = generation;
        _chunk = owner.Metadata.ColumnChunk(rowGroupOrdinal, columnOrdinal);
        _pageMetadata = default;
        _pruner = null;
        _payloadBuffer = default;
        _borrowedPayload = default;
        _chunkLength = 0;
        _offset = 0;
        _payloadLength = 0;
        _nextCandidatePageOrdinal = 0;
        _pendingPageOrdinal = -1;
        _dataValueCount = 0;
        _dictionaryPending = false;
        _skippedDataPage = false;
        CurrentHeader = default;

        if (_chunk.ChunkOffset > owner.Source.Length ||
            _chunk.TotalCompressedSize > owner.Source.Length - _chunk.ChunkOffset)
            throw new CorruptParquetException(
                $"Column chunk at offset {_chunk.ChunkOffset} with size {_chunk.TotalCompressedSize} exceeds source length ({owner.Source.Length}).");

        if (_chunk.ValueCount != 0 && _chunk.DataPageOffset != 0 &&
            _chunk.DataPageOffset - _chunk.ChunkOffset >= _chunk.TotalCompressedSize)
            throw new CorruptParquetException("Data page offset is outside the column chunk.");

        _chunkLength = checked((long)_chunk.TotalCompressedSize);
    }

    internal ParquetPageCursor(ParquetFileReader owner, int generation, int rowGroupOrdinal, int columnOrdinal,
        PageMetadataHandle pageMetadata, ParquetPagePruner pruner)
        : this(owner, generation, rowGroupOrdinal, columnOrdinal)
    {
        _pageMetadata = pageMetadata;
        _pruner = pruner;
        // Resolved before the first selected page: the dictionary precedes the first data page.
        _dictionaryPending = true;
    }

    public PageHeader CurrentHeader { get; private set; }

    internal bool SkippedDataPage
        => _skippedDataPage;

    public ParquetPage Current
        => new(CurrentHeader, CurrentPayload);

    public ReadOnlySpan<byte> CurrentPayload
    {
        get
        {
            ValidateCurrent();
            var payload = CurrentPayloadUnchecked;
            if (!_bufferedPage)
                return payload;
            var remaining = payload[CurrentBlockOffset..];
            return remaining[..Math.Min(remaining.Length, ColumnChunkReader.DecodeBatchSizeBytes)];
        }
    }

    // The logical continuation path already owns an active page and avoids repeating cursor validation per batch.
    internal ReadOnlySpan<byte> CurrentPayloadUnchecked
        => _borrowedPayload.IsEmpty
            ? _payloadBuffer.Span[.._payloadLength]
            : _borrowedPayload.Span;

    internal ReadOnlyMemory<byte> CurrentBorrowedPayloadUnchecked
        => _borrowedPayload;

    public ParquetPageCursor GetEnumerator()
        => this;

    // The logical reader can supply the final typed output buffer instead of cursor storage.
    internal void EnableDirectPlainReads(int width) => _directPlainWidth = width;

    internal void ReadPlainBatch(Span<byte> destination)
    {
        var owner = GetOwner();
        if ((uint)destination.Length > (uint)_remainingSourceBytes)
            throw new ArgumentOutOfRangeException(nameof(destination));
        owner.Source.ReadExactly(_chunk.ChunkOffset + (ulong)(_offset - _remainingSourceBytes), destination);
        _remainingSourceBytes -= destination.Length;
    }

    /// <summary>
    /// Advances by at most 256 KiB within a page. CurrentHeader describes the entire page;
    /// CurrentPayload and Current.Payload expose only this block. An empty page yields one empty block.
    /// Uncompressed pages can be read incrementally. Compressed pages and verified checksums still
    /// require the full page before returning the first block. MoveNext skips any remaining blocks.
    /// </summary>
    public bool MoveNextBlock()
    {
        var owner = GetOwner();
        if (_bufferedPage && _payloadLength - CurrentBlockOffset >
            ColumnChunkReader.DecodeBatchSizeBytes)
        {
            CurrentBlockOffset += ColumnChunkReader.DecodeBatchSizeBytes;
            return true;
        }
        if (_remainingSourceBytes == 0 && !MoveNextPage(owner, blocks: true))
            return false;
        if (_remainingSourceBytes != 0)
        {
            var offset = (int)CurrentHeader.UncompressedPageSize - _remainingSourceBytes;
            var length = Math.Min(_remainingSourceBytes, ColumnChunkReader.DecodeBatchSizeBytes);
            EnsurePayloadBuffer(owner, length);
            ReadPlainBatch(_payloadBuffer.Span[..length]);
            CurrentBlockOffset = offset;
            _payloadLength = length;
        }
        return true;
    }

    public bool MoveNext() => MoveNextPage(GetOwner(), blocks: false);

    bool MoveNextPage(ParquetFileReader owner, bool blocks)
    {
        _blockMode = blocks;
        _bufferedPage = false;
        CurrentBlockOffset = 0;
        _remainingSourceBytes = 0;
        if (_pruner is not null)
            return MoveNextPruned(owner);
        if (_offset >= _chunkLength)
        {
            ValidateDataValueCount(_dataValueCount);
            CurrentHeader = default;
            _payloadLength = 0;
            _borrowedPayload = default;
            ReturnPayloadBuffer();
            return false;
        }

        return ReadPage(owner, _offset);
    }

    bool MoveNextPruned(ParquetFileReader owner)
    {
        var metadata = _pageMetadata;
        if (_pendingPageOrdinal < 0)
        {
            while (_nextCandidatePageOrdinal < metadata.Count)
            {
                var ordinal = _nextCandidatePageOrdinal++;
                var page = metadata.GetMetadata(ordinal);
                var accepted = _pruner!(in page);
                owner.ValidateGeneration(_generation);
                if (!accepted)
                {
                    // A verified empty page contributes no entries to the chunk.
                    if (page.RowCount != 0)
                        _skippedDataPage = true;
                    continue;
                }
                _pendingPageOrdinal = ordinal;
                break;
            }
        }

        if (_pendingPageOrdinal < 0)
        {
            if (!_skippedDataPage)
                ValidateDataValueCount(_dataValueCount);
            CurrentHeader = default;
            _payloadLength = 0;
            _borrowedPayload = default;
            ReturnPayloadBuffer();
            return false;
        }

        if (_dictionaryPending)
        {
            // A dictionary sits at dictionary_page_offset when the writer set it, and otherwise often at
            // data_page_offset (parquet-mr, Impala); either way it is the chunk's first page, ahead of the first
            // data page. Location validation allows only non-data pages there.
            var firstDataPage = metadata.GetMetadata(0).Offset;
            var foundDictionary = firstDataPage > _chunk.ChunkOffset &&
                ReadPage(owner, 0, (int)Math.Min(firstDataPage - _chunk.ChunkOffset, int.MaxValue)) &&
                CurrentHeader.Type == PageHeaderType.DictionaryPage;
            _dictionaryPending = false;
            if (foundDictionary)
                return true;
        }

        var selected = metadata.GetMetadata(_pendingPageOrdinal);
        if (selected.Offset < _chunk.ChunkOffset ||
            selected.Offset - _chunk.ChunkOffset > (ulong)_chunkLength)
            throw new CorruptParquetException(
                $"Selected page offset {selected.Offset} is outside its column chunk.");
        if (selected.CompressedSize > int.MaxValue)
            throw new NotSupportedException("Pages larger than Int32.MaxValue are not supported.");
        var readData = ReadPage(owner, checked((long)(selected.Offset - _chunk.ChunkOffset)),
            checked((int)selected.CompressedSize), requireDataPage: true);
        _pendingPageOrdinal = -1;
        return readData;
    }

    bool ReadPage(ParquetFileReader owner, long pageOffset, int? boundedPageLength = null,
        bool requireDataPage = false)
    {
        if ((ulong)pageOffset >= (ulong)_chunkLength)
        {
            CurrentHeader = default;
            _payloadLength = 0;
            _borrowedPayload = default;
            ReturnPayloadBuffer();
            return false;
        }

        CurrentHeader = default;
        _payloadLength = 0;
        _borrowedPayload = default;
        var pageFileOffset = _chunk.ChunkOffset + (ulong)pageOffset;
        var remainingChunkLength = _chunkLength - pageOffset;
        // Pages are at most Int32.MaxValue bytes (the format stores their sizes as i32); only the chunk can be larger.
        var maxHeaderLength = (int)Math.Min(remainingChunkLength, int.MaxValue);
        if (boundedPageLength.HasValue)
        {
            if (boundedPageLength.Value <= 0 || boundedPageLength.Value > remainingChunkLength)
                throw new CorruptParquetException(
                    $"Indexed page size {boundedPageLength.Value} is outside its column chunk.");
            maxHeaderLength = boundedPageLength.Value;
        }
        var maxUncompressedPageSize = (uint)Math.Min(_chunk.TotalUncompressedSize, uint.MaxValue);
        var header = PageHeaderProbe.Read(owner, pageFileOffset, maxHeaderLength, maxUncompressedPageSize,
            PageHeaderProbe.CursorInitialLength, allowBorrow: true, ref _payloadBuffer);
        if (pageOffset == 0 && _chunk.DictionaryPageOffset != 0 && pageFileOffset == _chunk.DictionaryPageOffset &&
            header.Type != PageHeaderType.DictionaryPage)
            throw new CorruptParquetException(
                $"Dictionary page offset {pageFileOffset} points to a page of type '{header.Type}'.");
        ValidateV2Levels(header, owner.Metadata.ColumnSchema(_chunk.ColumnOrdinal));
        if (requireDataPage && header.Type is not (PageHeaderType.DataPage or PageHeaderType.DataPageV2))
            throw new CorruptParquetException(
                $"Indexed page at offset {pageFileOffset} has type '{header.Type}' instead of a data page.");
        // 64-bit, so a compressed size near Int32.MaxValue is reported by the bounds checks rather than overflowing.
        var totalPageLength = (long)header.HeaderLength + header.CompressedPageSize;
        if (boundedPageLength.HasValue && totalPageLength > boundedPageLength.Value)
            throw new CorruptParquetException(
                $"Page size {totalPageLength} exceeds its indexed compressed size {boundedPageLength.Value}.");
        var payloadOffset = pageOffset + header.HeaderLength;
        if (header.CompressedPageSize > _chunkLength - payloadOffset)
            throw new CorruptParquetException(
                $"Page compressed size ({header.CompressedPageSize}) exceeds remaining column chunk buffer ({_chunkLength - payloadOffset}).");

        var compressedLength = checked((int)header.CompressedPageSize);
        var sourceOffset = _chunk.ChunkOffset + (ulong)payloadOffset;
        var nextOffset = payloadOffset + compressedLength;
        var dataValueCount = _dataValueCount;
        if (header.Type is PageHeaderType.DataPage or PageHeaderType.DataPageV2)
            dataValueCount += header.ValueCount;
        if (_pruner is null && (dataValueCount > _chunk.ValueCount || nextOffset == _chunkLength))
            ValidateDataValueCount(dataValueCount);
        if (!RequiresDecompression(header))
        {
            if (header.CompressedPageSize != header.UncompressedPageSize)
                throw new CorruptParquetException(
                    $"Uncompressed page size ({header.UncompressedPageSize}) does not match its payload size ({header.CompressedPageSize}).");

            ReadOnlySpan<byte> payload;
            if (owner.TryBorrowSource(sourceOffset, compressedLength, out var borrowedPayload))
            {
                _borrowedPayload = borrowedPayload;
                payload = borrowedPayload.Span;
            }
            else if (compressedLength > 0 && !(owner.VerifyPageCrc && header.Crc.HasValue) &&
                (_blockMode || CanReadPlainDirectly(header, compressedLength)))
            {
                // No transform or checksum needs the full page. Keep only the unread suffix.
                _remainingSourceBytes = compressedLength;
                CommitPage(header, 0, nextOffset, dataValueCount);
                return true;
            }
            else
            {
                EnsurePayloadBuffer(owner, compressedLength);
                if (compressedLength > 0)
                    owner.Source.ReadExactly(sourceOffset, _payloadBuffer.Span[..compressedLength]);
                payload = _payloadBuffer.Span[..compressedLength];
            }
            if (owner.VerifyPageCrc && header.Crc.HasValue)
                VerifyPageCrc(header, ParquetCrc32.Compute(payload), pageFileOffset);
            CommitPage(header, compressedLength, nextOffset, dataValueCount);
            return true;
        }

        if (header.UncompressedPageSize > int.MaxValue)
            throw new NotSupportedException("Page payloads larger than Int32.MaxValue are not supported.");

        var uncompressedLength = checked((int)header.UncompressedPageSize);
        EnsurePayloadBuffer(owner, uncompressedLength);
        var destination = _payloadBuffer.Span[..uncompressedLength];
        var verifyPageCrc = owner.VerifyPageCrc && header.Crc.HasValue;
        var crcState = ParquetCrc32.InitialState;

        if (header.Type == PageHeaderType.DataPageV2)
        {
            var levelLength = checked((int)(header.RepetitionLevelsByteLength +
                header.DefinitionLevelsByteLength));
            if (levelLength > compressedLength || levelLength > destination.Length)
                throw new CorruptParquetException("DataPageV2 level bytes exceed the page payload.");

            if (levelLength > 0)
            {
                owner.Source.ReadExactly(sourceOffset, destination[..levelLength]);
                if (verifyPageCrc)
                    crcState = ParquetCrc32.Append(crcState, destination[..levelLength]);
            }

            sourceOffset += (ulong)levelLength;
            compressedLength -= levelLength;
            destination = destination[levelLength..];
        }

        if (compressedLength > 0)
        {
            using var compressed = RentPayloadBuffer(owner.BufferPool, compressedLength);
            var compressedPayload = compressed.Span[..compressedLength];
            owner.Source.ReadExactly(sourceOffset, compressedPayload);
            if (verifyPageCrc)
            {
                crcState = ParquetCrc32.Append(crcState, compressedPayload);
                VerifyPageCrc(header, ParquetCrc32.Complete(crcState), pageFileOffset);
            }
            ParquetDecompressor.DecompressInto(compressedPayload, _chunk.Compression, destination);
        }
        else
        {
            if (verifyPageCrc)
                VerifyPageCrc(header, ParquetCrc32.Complete(crcState), pageFileOffset);
            if (!destination.IsEmpty)
                throw new CorruptParquetException("Compressed page payload is empty but its uncompressed payload is not.");
        }

        CommitPage(header, uncompressedLength, nextOffset, dataValueCount);
        return true;
    }

    bool CanReadPlainDirectly(PageHeader header, int length)
        => _directPlainWidth != 0 && header.Type is PageHeaderType.DataPage or PageHeaderType.DataPageV2 &&
            header.Encoding == EncodingKind.Plain &&
            (header.Type != PageHeaderType.DataPageV2 || (header.NullCount == 0 &&
                header.RepetitionLevelsByteLength == 0 && header.DefinitionLevelsByteLength == 0)) &&
            (long)header.ValueCount * _directPlainWidth == length;

    void CommitPage(PageHeader header, int payloadLength, long nextOffset, ulong dataValueCount)
    {
        // An I/O failure must not advance this cursor past the page being read.
        CurrentHeader = header;
        _bufferedPage = _blockMode && _remainingSourceBytes == 0;
        _payloadLength = payloadLength;
        _offset = nextOffset;
        _dataValueCount = dataValueCount;
    }

    internal static void ValidateV2Levels(PageHeader header, ParquetColumnSchemaInfo column)
    {
        if (header.Type != PageHeaderType.DataPageV2)
            return;
        // The levels are stored uncompressed ahead of the values and count in both page sizes. Summing the two
        // unsigned lengths in 64 bits keeps an oversized pair from overflowing the Int32 arithmetic of the decoders.
        if ((ulong)header.RepetitionLevelsByteLength + header.DefinitionLevelsByteLength >
            Math.Min(header.CompressedPageSize, header.UncompressedPageSize))
            throw new CorruptParquetException("DataPageV2 level bytes exceed the page payload.");
        if (header.ValueCount == 0)
            return;
        if (column.IsRepeated && header.RepetitionLevelsByteLength == 0)
            throw new CorruptParquetException("DataPageV2 repetition levels are empty for a nonempty page.");
        if (column.HasDefinitionLevels && header.DefinitionLevelsByteLength == 0)
            throw new CorruptParquetException("DataPageV2 definition levels are empty for a nonempty page.");
    }

    void ValidateDataValueCount(ulong dataValueCount)
    {
        if (dataValueCount != _chunk.ValueCount)
            throw new CorruptParquetException(
                $"Data pages in row group {_chunk.RowGroupOrdinal}, column {_chunk.ColumnOrdinal} have {dataValueCount} values but the column chunk declares {_chunk.ValueCount}.");
    }

    public void Dispose()
    {
        var owner = _owner;
        if (owner is null)
            return;

        ReturnPayloadBuffer();

        _owner = null;
        _borrowedPayload = default;
        _payloadLength = 0;
        CurrentHeader = default;
    }

    bool RequiresDecompression(PageHeader header)
    {
        if (_chunk.Compression == CompressionKind.None ||
            header.CompressedPageSize == 0 && header.UncompressedPageSize == 0)
            return false;
        return header.Type != PageHeaderType.DataPageV2 || header.IsCompressed;
    }

    void VerifyPageCrc(PageHeader header, uint actual, ulong pageFileOffset)
    {
        var expected = header.Crc!.Value;
        if (actual != expected)
            throw new CorruptParquetException(
                $"Page CRC mismatch at offset {pageFileOffset} for row group {_chunk.RowGroupOrdinal}, column {_chunk.ColumnOrdinal}: expected 0x{expected:X8}, computed 0x{actual:X8}.");
    }

    void EnsurePayloadBuffer(ParquetFileReader owner, int length)
    {
        if (_payloadBuffer.Length >= length)
            return;

        ReturnPayloadBuffer();
        _payloadBuffer = RentPayloadBuffer(owner.BufferPool, length);
    }

    static ParquetBuffer RentPayloadBuffer(IParquetBufferPool pool, int length)
    {
        if (length > DefaultParquetBufferPool.MaximumRentByteLength && pool is DefaultParquetBufferPool)
            throw new NotSupportedException(
                $"Page payload of {length} bytes exceeds the default buffer pool limit of {DefaultParquetBufferPool.MaximumRentByteLength} bytes.");
        return pool.Rent(checked((uint)length));
    }

    void ReturnPayloadBuffer()
    {
        _payloadBuffer.Dispose();
    }

    ParquetFileReader GetOwner()
    {
        var owner = _owner ?? throw new ObjectDisposedException(nameof(ParquetPageCursor));
        owner.ValidateGeneration(_generation);
        return owner;
    }

    void ValidateCurrent()
    {
        _ = GetOwner();
        if (CurrentHeader.HeaderLength == 0)
            throw new InvalidOperationException("The cursor is not positioned on a page.");
    }
}

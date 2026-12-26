using Plank.Reading.Physical;
using Plank.Schema;

namespace Plank.Reading.Logical.Internal;

readonly struct NestedColumnBufferEnumerable<T>
{
    readonly ParquetFileReader _physicalReader;
    readonly int _rowGroupOrdinal;
    readonly int _columnOrdinal;
    readonly LeafColumn _definition;
    readonly IParquetBufferPool _bufferPool;
    readonly ulong _rowCount;
    readonly ParquetPagePruner? _pruner;

    internal NestedColumnBufferEnumerable(ParquetFileReader physicalReader, int rowGroupOrdinal, int columnOrdinal,
        LeafColumn definition, IParquetBufferPool bufferPool, ulong rowCount, ParquetPagePruner? pruner)
    {
        ArgumentNullException.ThrowIfNull(physicalReader);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(bufferPool);

        _physicalReader = physicalReader;
        _rowGroupOrdinal = rowGroupOrdinal;
        _columnOrdinal = columnOrdinal;
        _definition = definition;
        _bufferPool = bufferPool;
        _rowCount = rowCount;
        _pruner = pruner;
    }

    internal Enumerator GetEnumerator()
        => new(_physicalReader, _rowGroupOrdinal, _columnOrdinal, _definition, _bufferPool, _rowCount, _pruner);

    internal struct Enumerator : IDisposable
    {
        readonly ParquetFileReader _physicalReader;
        readonly int _rowGroupOrdinal;
        readonly int _columnOrdinal;
        readonly LeafColumn _definition;
        readonly IParquetBufferPool _bufferPool;
        readonly ulong _rowCount;
        readonly ParquetPagePruner? _pruner;
        ParquetPageCursor _cursor;
        PageMetadataHandle _pageMetadata;
        ColumnReadBuffers<T> _buffers;
        bool _openedCursor;
        bool _checkedFirstEntry;
        ulong _readRows;

        internal Enumerator(ParquetFileReader physicalReader, int rowGroupOrdinal, int columnOrdinal,
            LeafColumn definition, IParquetBufferPool bufferPool, ulong rowCount, ParquetPagePruner? pruner)
        {
            ArgumentNullException.ThrowIfNull(physicalReader);
            ArgumentNullException.ThrowIfNull(definition);
            ArgumentNullException.ThrowIfNull(bufferPool);

            _physicalReader = physicalReader;
            _rowGroupOrdinal = rowGroupOrdinal;
            _columnOrdinal = columnOrdinal;
            _definition = definition;
            _bufferPool = bufferPool;
            _rowCount = rowCount;
            _pruner = pruner;
            _cursor = default;
            _pageMetadata = default;
            _buffers = default;
            _openedCursor = false;
            _checkedFirstEntry = false;
            _readRows = 0;
            Current = default;
        }

        internal NestedColumnBuffer<T> Current { get; private set; }

        internal bool MoveNext()
        {
            if (!_openedCursor)
            {
                if (_pruner is null)
                    _cursor = _physicalReader.OpenPages(_rowGroupOrdinal, _columnOrdinal);
                else
                {
                    _pageMetadata = PageMetadataReader.OpenHandle(_physicalReader, _rowGroupOrdinal, _columnOrdinal,
                        _definition, _rowCount);
                    _cursor = _physicalReader.OpenPages(_rowGroupOrdinal, _columnOrdinal, _pageMetadata, _pruner);
                }
                _openedCursor = true;
            }

            while (_cursor.MoveNext())
            {
                if (_cursor.CurrentHeader.Type == PageHeaderType.IndexPage)
                    continue;

                if (ColumnChunkReader.TryDecodeDictionaryPageIntoNative<T>(_cursor.CurrentHeader,
                        _cursor.CurrentPayload, _definition.Column, ref _buffers, _bufferPool))
                    continue;

                if (ColumnChunkReader.TryDecodeNestedPageIntoNative(_cursor.CurrentHeader,
                        _cursor.CurrentPayload, _definition, ref _buffers, _bufferPool, out var buffer))
                {
                    if (!_checkedFirstEntry && buffer.Count != 0)
                    {
                        // Only a chunk's first data page must start a row; pruning may begin later.
                        if (!_cursor.SkippedDataPage && buffer.StartsWithContinuation)
                            throw new CorruptParquetException(
                                $"Nested column '{_definition.Path}' starts with a non-zero repetition level.");
                        _checkedFirstEntry = true;
                    }
                    _readRows += (uint)buffer.RowCount;
                    Current = buffer;
                    return true;
                }

                throw new NotSupportedException(
                    $"Page type '{_cursor.CurrentHeader.Type}' with encoding '{_cursor.CurrentHeader.Encoding}' " +
                    $"for nested column '{_definition.Path}' cannot be decoded into pooled values of type '{typeof(T)}'.");
            }

            // Levels with extra rows are handed out, but missing rows would shift this column against the others.
            if (!_cursor.SkippedDataPage && _readRows < _rowCount)
                throw new CorruptParquetException(
                    $"Nested column '{_definition.Path}' has {_readRows} rows but row group {_rowGroupOrdinal} has {_rowCount} rows.");
            return false;
        }

        public void Dispose()
        {
            if (_openedCursor)
                _cursor.Dispose();
            _pageMetadata.Dispose();
            _pageMetadata = default;
            _buffers.Dispose();
            _openedCursor = false;
            _checkedFirstEntry = false;
            _readRows = 0;
            Current = default;
        }
    }
}

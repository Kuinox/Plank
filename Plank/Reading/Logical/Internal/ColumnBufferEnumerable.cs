using Plank.Reading.Physical;
using Plank.Schema;

namespace Plank.Reading.Logical.Internal;

readonly struct ColumnBufferEnumerable<T>
{
    readonly ParquetFileReader _physicalReader;
    readonly int _rowGroupOrdinal;
    readonly int _columnOrdinal;
    readonly Column _column;
    readonly LeafColumn _definition;
    readonly IParquetBufferPool _bufferPool;
    readonly ulong _rowCount;
    readonly ParquetPagePruner? _pruner;
    readonly bool _borrowRequiredPlainValues;
    readonly bool _borrowBinaryValues;

    internal ColumnBufferEnumerable(ParquetFileReader physicalReader, int rowGroupOrdinal, int columnOrdinal,
        LeafColumn definition, IParquetBufferPool bufferPool, ulong rowCount, ParquetPagePruner? pruner,
        bool borrowRequiredPlainValues, bool borrowBinaryValues, ParquetRepetition physicalRepetition)
    {
        ArgumentNullException.ThrowIfNull(physicalReader);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(bufferPool);

        _physicalReader = physicalReader;
        _rowGroupOrdinal = rowGroupOrdinal;
        _columnOrdinal = columnOrdinal;
        var column = definition.Column;
        var options = column.Options;
        // The requested CLR type controls nullable materialization, but page layout is dictated
        // by the file. Required V1 pages have no definition-level prefix, even when requested as
        // optional. Preserve requested logical types and converters when binding file repetition.
        _column = options.Repetition == physicalRepetition
            ? column
            : new Column(column.Name, column.PhysicalType,
                new ColumnOptions(physicalRepetition, options.Encodings, options.TypeLength,
                    options.Compression, options.CompressionLevel, options.BloomFilter),
                column.LogicalType, column.PageStrategy, column.Converter, column.FieldId);
        _definition = definition;
        _bufferPool = bufferPool;
        _rowCount = rowCount;
        _pruner = pruner;
        _borrowRequiredPlainValues = borrowRequiredPlainValues;
        _borrowBinaryValues = borrowBinaryValues;
    }

    internal Enumerator GetEnumerator()
        => new(_physicalReader, _rowGroupOrdinal, _columnOrdinal, _column, _definition, _bufferPool, _rowCount, _pruner,
            _borrowRequiredPlainValues, _borrowBinaryValues);

    internal struct Enumerator : IDisposable
    {
        readonly ParquetFileReader _physicalReader;
        readonly int _rowGroupOrdinal;
        readonly int _columnOrdinal;
        readonly Column _column;
        readonly LeafColumn _definition;
        readonly IParquetBufferPool _bufferPool;
        readonly ulong _rowCount;
        readonly ParquetPagePruner? _pruner;
        readonly bool _borrowRequiredPlainValues;
        readonly bool _borrowBinaryValues;
        ParquetPageCursor _cursor;
        PageMetadataHandle _pageMetadata;
        ColumnReadBuffers<T> _buffers;
        ColumnChunkReader.EncodedPageState _encodedPage;
        ColumnChunkReader.FixedWidthPageState _fixedWidthPage;
        bool _openedCursor;

        internal Enumerator(ParquetFileReader physicalReader, int rowGroupOrdinal, int columnOrdinal,
            Column column, LeafColumn definition,
            IParquetBufferPool bufferPool, ulong rowCount, ParquetPagePruner? pruner,
            bool borrowRequiredPlainValues, bool borrowBinaryValues)
        {
            ArgumentNullException.ThrowIfNull(physicalReader);
            ArgumentNullException.ThrowIfNull(definition);
            ArgumentNullException.ThrowIfNull(bufferPool);

            _physicalReader = physicalReader;
            _rowGroupOrdinal = rowGroupOrdinal;
            _columnOrdinal = columnOrdinal;
            _column = column;
            _definition = definition;
            _bufferPool = bufferPool;
            _rowCount = rowCount;
            _pruner = pruner;
            _borrowRequiredPlainValues = borrowRequiredPlainValues;
            _borrowBinaryValues = borrowBinaryValues;
            _cursor = default;
            _pageMetadata = default;
            _buffers = default;
            _encodedPage = default;
            _fixedWidthPage = default;
            _openedCursor = false;
            Current = default;
        }

        internal ColumnBuffer<T> Current { get; private set; }

        bool ReadPlainBatch()
        {
            var header = _cursor.CurrentHeader;
            if (header.ValueCount > _rowCount)
                throw new CorruptParquetException(
                    $"Page value count ({header.ValueCount}) exceeds row group row count ({_rowCount}).");
            var length = Math.Min(_cursor.RemainingPlainBytes, ColumnChunkReader.DecodeBatchSizeBytes);
            _cursor.ReadPlainBatch(_buffers.GetValues<byte>(length, _bufferPool));
            Current = _buffers.CreateNativeBuffer(length / System.Runtime.CompilerServices.Unsafe.SizeOf<T>());
            return true;
        }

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
                _cursor.EnableDirectPlainReads(ColumnChunkReader.DirectPlainWidth<T>(_column));
                _openedCursor = true;
            }

            if (_cursor.RemainingPlainBytes != 0)
                return ReadPlainBatch();

            if (_encodedPage.Active)
            {
                Current = ColumnChunkReader.DecodeNextEncodedBatch(
                    _cursor.CurrentPayloadUnchecked, _column, ref _buffers, _bufferPool,
                    ref _encodedPage);
                return true;
            }

            if (_fixedWidthPage.Active)
            {
                Current = ColumnChunkReader.DecodeNextFixedWidthBatch(
                    _cursor.CurrentPayloadUnchecked, _column, ref _buffers, _bufferPool,
                    ref _fixedWidthPage);
                return true;
            }

            while (_cursor.MoveNext())
            {
                if (_cursor.RemainingPlainBytes != 0)
                    return ReadPlainBatch();
                if (_cursor.CurrentHeader.Type == PageHeaderType.IndexPage)
                    continue;

                var borrowedBinaryPayload = typeof(T) == typeof(BinaryValueDescriptor) &&
                    _borrowBinaryValues
                        ? _cursor.CurrentBorrowedPayloadUnchecked
                        : default;
                if (ColumnChunkReader.TryDecodeDictionaryPageIntoNative<T>(_cursor.CurrentHeader,
                        _cursor.CurrentPayload, borrowedBinaryPayload, _column,
                        ref _buffers, _bufferPool))
                    continue;

                if (ColumnChunkReader.TryStartFixedWidthPageBatches(_cursor.CurrentHeader,
                        _cursor.CurrentPayload,
                        _borrowRequiredPlainValues ? _cursor.CurrentBorrowedPayloadUnchecked : default,
                        _column, _rowCount, ref _buffers, _bufferPool,
                        ref _fixedWidthPage, out var batchedFixedWidthBuffer))
                {
                    Current = batchedFixedWidthBuffer;
                    return true;
                }

                if (ColumnChunkReader.TryStartEncodedPageBatches(_cursor.CurrentHeader,
                        _cursor.CurrentPayload, borrowedBinaryPayload, _column, _rowCount,
                        ref _buffers, _bufferPool, ref _encodedPage,
                        out var encodedBuffer))
                {
                    Current = encodedBuffer;
                    return true;
                }

                if (ColumnChunkReader.TryDecodeNullablePageIntoNative<T>(_cursor.CurrentHeader,
                        _cursor.CurrentPayload, borrowedBinaryPayload, _column, _rowCount,
                        ref _buffers, _bufferPool, out var nullableBuffer))
                {
                    Current = nullableBuffer;
                    return true;
                }

                if (ColumnChunkReader.TryDecodeRequiredPageIntoNative<T>(_cursor.CurrentHeader,
                        _cursor.CurrentPayload, borrowedBinaryPayload, _column, _rowCount,
                        ref _buffers, _bufferPool, out var nativeBuffer))
                {
                    Current = nativeBuffer;
                    return true;
                }

                throw new NotSupportedException(
                    $"Page type '{_cursor.CurrentHeader.Type}' with encoding '{_cursor.CurrentHeader.Encoding}' " +
                    $"for column '{_column.Name}' cannot be decoded into pooled values of type '{typeof(T)}'.");
            }

            return false;
        }

        public void Dispose()
        {
            if (_openedCursor)
                _cursor.Dispose();
            _pageMetadata.Dispose();
            _pageMetadata = default;
            _buffers.Dispose();
            _encodedPage = default;
            _fixedWidthPage = default;
            _openedCursor = false;
            Current = default;
        }
    }
}

using System.Runtime.CompilerServices;
using Plank.Schema;
using Plank.Writing;

namespace Plank.RowApi;

/// <summary>Coordinates buffered row batches for a generated pipeline row writer.</summary>
/// <typeparam name="TSlot">The generated buffer-slot type.</typeparam>
/// <remarks>
/// This unstable API supports Plank-generated code and is not intended for direct use by applications.
/// </remarks>
public abstract class PipelineRowWriterBase<TSlot> : RowWriterBase<TSlot>
    where TSlot : RowBufferSlot
{
    readonly Action<int>? _onFlush;
    readonly ulong _targetRowGroupSizeBytes;
    ulong _bufferedSizeBytes;
    TSlot _active;
    bool _completed;

    /// <summary>Identifies the current writable buffers for generated cursor invalidation.</summary>
    protected long BufferGeneration { get; private set; } = 1;

    /// <summary>Initializes the infrastructure for a generated pipeline row writer.</summary>
    /// <param name="stream">The destination stream.</param>
    /// <param name="schema">The generated Parquet schema.</param>
    /// <param name="maxParallelism">The maximum number of serialization workers.</param>
    /// <param name="onFlush">An optional callback invoked with each flushed row count.</param>
    /// <param name="options">The Parquet writer options.</param>
    /// <param name="rowBatchSize">The number of rows in each generated buffer slot.</param>
    /// <param name="workerThreadNamePrefix">The worker-thread name prefix.</param>
    protected PipelineRowWriterBase(Stream stream, ParquetSchema schema, uint maxParallelism, Action<int>? onFlush,
        ParquetWriterOptions options, int rowBatchSize, string workerThreadNamePrefix)
        : base(stream, schema, maxParallelism, options)
    {
        if (rowBatchSize < 0)
            throw new ArgumentOutOfRangeException(nameof(rowBatchSize), rowBatchSize, "Row batch size must be non-negative.");
        ArgumentException.ThrowIfNullOrEmpty(workerThreadNamePrefix);

        RowBatchSize = rowBatchSize;
        _onFlush = onFlush;
        _targetRowGroupSizeBytes = options.TargetRowGroupSizeBytes;
        WorkerThreadNamePrefix = workerThreadNamePrefix;
        _active = InitializePipeline();
        _bufferedSizeBytes = 0;
        _completed = false;
    }

    /// <summary>Initializes a rolling generated pipeline row writer.</summary>
    /// <param name="file">The reusable destination used for each produced file.</param>
    /// <param name="filePath">Selects the path of each produced file.</param>
    /// <param name="schema">The generated Parquet schema.</param>
    /// <param name="maxParallelism">The maximum number of serialization workers.</param>
    /// <param name="onFlush">An optional callback invoked with each flushed row count.</param>
    /// <param name="options">The Parquet writer options.</param>
    /// <param name="rowBatchSize">The initial row capacity of each generated buffer slot.</param>
    /// <param name="workerThreadNamePrefix">The worker-thread name prefix.</param>
    protected PipelineRowWriterBase(IParquetWriteSource file, ParquetFilePath filePath, ParquetSchema schema,
        uint maxParallelism, Action<int>? onFlush, ParquetWriterOptions options, int rowBatchSize,
        string workerThreadNamePrefix)
        : base(file, filePath, schema, maxParallelism, options)
    {
        if (rowBatchSize < 0)
            throw new ArgumentOutOfRangeException(nameof(rowBatchSize), rowBatchSize, "Row batch size must be non-negative.");
        ArgumentException.ThrowIfNullOrEmpty(workerThreadNamePrefix);

        RowBatchSize = rowBatchSize;
        _onFlush = onFlush;
        _targetRowGroupSizeBytes = options.TargetRowGroupSizeBytes;
        WorkerThreadNamePrefix = workerThreadNamePrefix;
        _active = InitializePipeline();
        _bufferedSizeBytes = 0;
        _completed = false;
    }

    TSlot InitializePipeline()
    {
        try
        {
            InitializeSlots();
            return TakeInitialSlot();
        }
        catch
        {
            // A worker can report a startup fault before the constructor takes the first slot.
            // There is no returned writer for the caller to dispose in that case.
            try
            {
                Dispose();
            }
            catch (Exception)
            {
                // Preserve the initialization failure if closing the incomplete file also fails.
            }
            throw;
        }
    }

    /// <summary>Gets the generated writer's row-batch size.</summary>
    protected int RowBatchSize { get; }

    /// <inheritdoc />
    protected override void SerializeSlot(TSlot slot)
        => slot.SerializeColumns();

    /// <inheritdoc />
    protected override void WriteSerializedSlot(TSlot slot, RowGroupWriter rowGroupWriter)
        => slot.WriteSerialized(rowGroupWriter);

    /// <inheritdoc />
    protected override void OnSlotWritten(TSlot slot)
        => _onFlush?.Invoke(slot.Count);

    /// <inheritdoc />
    protected override void ResetSlotForReuse(TSlot slot)
        => slot.ResetForPipelineReuse();

    private protected override bool SlotNeedsZeroing(TSlot slot)
        => slot.HasPendingZeroRows;

    private protected override void ZeroSlot(TSlot slot)
        => slot.ZeroPendingRows();

    /// <inheritdoc />
    protected override string WorkerThreadNamePrefix { get; }

    /// <summary>Gets the current buffer slot for generated row assignment.</summary>
    /// <returns>The current writable slot.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected TSlot GetSlotForRow()
    {
        ThrowIfFaulted();
        if (_completed)
            throw new InvalidOperationException("Pipeline writer is already completed.");
        return _active;
    }

    /// <summary>Commits an already validated fixed-width row and returns the slot prepared for the next row.</summary>
    /// <param name="slot">The current active slot.</param>
    /// <param name="rowsPerGroup">The generated row-count cutoff for one row group.</param>
    /// <returns>The slot prepared for the next row.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected TSlot CommitFixedRow(TSlot slot, int rowsPerGroup)
    {
        if (slot.TryAdvanceBefore(rowsPerGroup))
            return slot;
        return CommitFixedRowBoundary(slot, rowsPerGroup);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    TSlot CommitFixedRowBoundary(TSlot slot, int rowsPerGroup)
    {
        slot.Next();
        return CompleteFixedAdvance(slot, rowsPerGroup);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    TSlot CompleteFixedAdvance(TSlot slot, int rowsPerGroup)
    {
        if (slot.Count < rowsPerGroup)
        {
            if (slot.IsFull)
            {
                if (!slot.Grow())
                    return SwitchFixedSlot(slot);
                BufferGeneration++;
            }
            return slot;
        }
        return SwitchFixedSlot(slot);
    }

    TSlot SwitchFixedSlot(TSlot slot)
    {
        _active = EnqueueAndTakeFree(slot);
        BufferGeneration++;
        return _active;
    }

    /// <summary>Commits an already validated variable-width row and returns the slot prepared for the next row.</summary>
    /// <param name="slot">The current active slot.</param>
    /// <param name="rowSizeBytes">The generated estimate of the current row's buffered size.</param>
    /// <returns>The slot prepared for the next row.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected TSlot CommitVariableRow(TSlot slot, ulong rowSizeBytes)
    {
        _bufferedSizeBytes = checked(_bufferedSizeBytes + rowSizeBytes);
        slot.Next();
        if (_bufferedSizeBytes < _targetRowGroupSizeBytes && !slot.IsFull)
            return slot;

        return CommitVariableRowBoundary(slot);
    }

    /// <summary>The most rows one generated append step copies before committing them.</summary>
    /// <remarks>Bounds the rows a variable-width step copies past a row-group boundary and then discards.</remarks>
    const int AppendStepRows = 256;

    /// <summary>Gets how many appended fixed-width rows the generated writer stores into the active slot in one step.</summary>
    /// <param name="slot">The current active slot.</param>
    /// <param name="remainingRows">The number of rows left to append.</param>
    /// <param name="rowsPerGroup">The generated row-count cutoff for one row group.</param>
    /// <returns>The number of rows to store from the slot's current index; they all fit before the slot fills or the row group ends.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static int GetFixedAppendRowCount(TSlot slot, int remainingRows, int rowsPerGroup)
        => GetAppendRowCount(slot, remainingRows, Math.Min(slot.Capacity, rowsPerGroup));

    /// <summary>Gets how many appended variable-width rows the generated writer stores into the active slot in one step.</summary>
    /// <param name="slot">The current active slot.</param>
    /// <param name="remainingRows">The number of rows left to append.</param>
    /// <returns>The number of rows to store from the slot's current index; they all fit in the slot.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static int GetVariableAppendRowCount(TSlot slot, int remainingRows)
        => GetAppendRowCount(slot, remainingRows, slot.Capacity);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int GetAppendRowCount(TSlot slot, int remainingRows, int limit)
    {
        // The commit paths grow or replace a slot as soon as it is full, so this only fails on a broken slot.
        var available = limit - slot.Count;
        if (available <= 0)
            throw new InvalidOperationException("No more row slots are available.");
        return Math.Min(Math.Min(available, remainingRows), AppendStepRows);
    }

    /// <summary>Gets how many more buffered bytes the current row group accepts before its rows are flushed.</summary>
    /// <remarks>A variable-width row is committed with the rows before it, so the row that reaches this budget is the last one of its row group.</remarks>
    protected ulong RemainingRowGroupBytes
        => _targetRowGroupSizeBytes > _bufferedSizeBytes ? _targetRowGroupSizeBytes - _bufferedSizeBytes : 0;

    /// <summary>Commits fixed-width rows stored from the slot's current index and returns the slot prepared for the next row.</summary>
    /// <param name="slot">The current active slot.</param>
    /// <param name="count">The number of rows stored, as returned by <see cref="GetFixedAppendRowCount"/> or fewer.</param>
    /// <param name="rowsPerGroup">The generated row-count cutoff for one row group.</param>
    /// <returns>The slot prepared for the next row.</returns>
    protected TSlot CommitFixedRows(TSlot slot, int count, int rowsPerGroup)
    {
        slot.Advance(count);
        return CompleteFixedAdvance(slot, rowsPerGroup);
    }

    /// <summary>Commits variable-width rows stored from the slot's current index and returns the slot prepared for the next row.</summary>
    /// <param name="slot">The current active slot.</param>
    /// <param name="count">The number of rows to commit. Rows stored after them must be cleared with <see cref="DiscardStoredRows"/> first.</param>
    /// <param name="rowsSizeBytes">The generated estimate of the committed rows' buffered size.</param>
    /// <returns>The slot prepared for the next row.</returns>
    protected TSlot CommitVariableRows(TSlot slot, int count, ulong rowsSizeBytes)
    {
        _bufferedSizeBytes = checked(_bufferedSizeBytes + rowsSizeBytes);
        slot.Advance(count);
        if (_bufferedSizeBytes < _targetRowGroupSizeBytes && !slot.IsFull)
            return slot;

        return CommitVariableRowBoundary(slot);
    }

    /// <summary>Clears rows stored past the slot's current index that the generated writer does not commit to it.</summary>
    /// <param name="slot">The current active slot.</param>
    /// <param name="start">The first stored row to clear.</param>
    /// <param name="count">The number of rows to clear.</param>
    protected static void DiscardStoredRows(TSlot slot, int start, int count)
    {
        if (start < slot.Count)
            throw new ArgumentOutOfRangeException(nameof(start), start, "Committed rows cannot be discarded.");
        slot.ClearRows(start, count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    TSlot CommitVariableRowBoundary(TSlot slot)
    {
        if (_bufferedSizeBytes < _targetRowGroupSizeBytes && slot.Grow())
        {
            BufferGeneration++;
            return slot;
        }
        _active = EnqueueAndTakeFree(slot);
        BufferGeneration++;
        _bufferedSizeBytes = 0;
        return _active;
    }

    /// <summary>Calculates the generated row-count cutoff for a fixed-width schema.</summary>
    /// <param name="fixedRowSizeBytes">The generated fixed size of one row.</param>
    /// <returns>The number of rows to buffer before flushing.</returns>
    protected int GetFixedRowsPerGroup(ulong fixedRowSizeBytes)
    {
        if (fixedRowSizeBytes == 0)
            throw new ArgumentOutOfRangeException(nameof(fixedRowSizeBytes), fixedRowSizeBytes,
                "Fixed row size must be greater than zero.");

        var rowCount = _targetRowGroupSizeBytes / fixedRowSizeBytes;
        if (_targetRowGroupSizeBytes % fixedRowSizeBytes != 0)
            rowCount++;
        return checked((int)Math.Min(rowCount, (ulong)int.MaxValue));
    }

    /// <summary>Flushes pending rows and completes the generated writer.</summary>
    protected void CompleteWriter()
    {
        ThrowIfFaulted();
        if (_completed)
            return;

        Complete(_active, !_active.IsEmpty);
        _completed = true;
    }

    /// <summary>Resets a completed generated writer to a new destination stream.</summary>
    /// <param name="stream">The new destination stream.</param>
    protected void ResetWriter(Stream stream)
    {
        if (!_completed)
            throw new InvalidOperationException("Pipeline writer must be completed before it can be reset.");

        ResetPipeline(stream);
        _active = TakeInitialSlot();
        _bufferedSizeBytes = 0;
        _completed = false;
        BufferGeneration++;
    }
}

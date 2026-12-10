using Plank.Writing;

namespace Plank.RowApi;

abstract class RowApiColumnWriteState
{
    internal abstract ulong? FixedValueSizeBytes { get; }

    internal abstract void Bind(ParquetWriter writer);

    internal abstract void Unbind();

    internal abstract void Serialize(int count);

    internal abstract void Write(RowGroupWriter rowGroupWriter);

    internal abstract void ResetForReuse(int start, int count);

    /// <summary>Clears every row before the slot is reused.</summary>
    internal virtual void ResetSlot(int count)
        => ResetForReuse(0, count);

    /// <summary>
    /// Releases what the rows reference before a pipeline slot is reused, leaving value-type rows to
    /// <see cref="ZeroValues"/>, which the pipeline runs on the producer just before the rows are written again.
    /// </summary>
    internal virtual void ResetSlotDeferred(int count)
        => ResetSlot(count);

    /// <summary>Writes the default value to the first <paramref name="count"/> value-type rows.</summary>
    internal virtual void ZeroValues(int count)
    {
    }

    internal abstract ulong GetValueSize(int index);

    internal abstract void Resize(int rowCount);

    internal abstract void CopyValueTo(int sourceIndex, RowApiColumnWriteState destination, int destinationIndex);
}

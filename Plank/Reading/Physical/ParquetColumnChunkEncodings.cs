using System.Runtime.CompilerServices;
using Plank.Schema;

namespace Plank.Reading.Physical;

// Collection of encodings for a column chunk, limited to 10 values.
public readonly struct ParquetColumnChunkEncodings : IEquatable<ParquetColumnChunkEncodings>
{
    internal const int MaxCount = 10;
    readonly EncodingBuffer _buffer;

    internal ParquetColumnChunkEncodings(EncodingBuffer buffer, int count)
    {
        _buffer = buffer;
        Count = count;
    }

    public int Count { get; }

    public EncodingKind this[int ordinal]
    {
        get
        {
            if ((uint)ordinal >= (uint)Count)
                throw new ArgumentOutOfRangeException(nameof(ordinal), ordinal,
                    $"Ordinal must be between zero and {Count - 1}.");

            return _buffer[ordinal];
        }
    }

    // The inline-array storage has no built-in equality, so compare the first Count elements explicitly.
    public bool Equals(ParquetColumnChunkEncodings other)
    {
        if (Count != other.Count)
            return false;
        for (var i = 0; i < Count; i++)
        {
            if (_buffer[i] != other._buffer[i])
                return false;
        }
        return true;
    }

    public override bool Equals(object? obj)
        => obj is ParquetColumnChunkEncodings other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Count);
        for (var i = 0; i < Count; i++)
            hash.Add(_buffer[i]);
        return hash.ToHashCode();
    }

    public static bool operator ==(ParquetColumnChunkEncodings left, ParquetColumnChunkEncodings right)
        => left.Equals(right);

    public static bool operator !=(ParquetColumnChunkEncodings left, ParquetColumnChunkEncodings right)
        => !left.Equals(right);

    internal void CopyTo(Span<EncodingKind> destination)
    {
        for (var i = 0; i < Count; i++)
            destination[i] = _buffer[i];
    }

    [InlineArray(MaxCount)]
    internal struct EncodingBuffer
    {
        EncodingKind _element0;
    }
}

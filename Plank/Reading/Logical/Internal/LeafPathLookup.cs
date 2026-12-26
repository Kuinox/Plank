using System.Collections.Immutable;
using System.Numerics;

namespace Plank.Reading.Logical.Internal;

/// <summary>Finds leaf columns by path without scanning the schema once per requested column.</summary>
ref struct LeafPathLookup
{
    internal const int NotFound = -1;
    internal const int Duplicate = -2;

    readonly ImmutableArray<ImmutableArray<string>> _paths;
    // Hash chains over the paths: the first ordinal of each bucket and the ordinal that follows each path, plus one.
    readonly Span<int> _buckets;
    readonly Span<int> _next;
    ParquetBuffer _rented;

    internal LeafPathLookup(ImmutableArray<ImmutableArray<string>> paths, IParquetBufferPool bufferPool)
    {
        _paths = paths;
        if (paths.IsEmpty)
            return;

        var bucketCount = checked((int)BitOperations.RoundUpToPowerOf2((uint)paths.Length));
        var count = checked(bucketCount + paths.Length);
        _rented = bufferPool.Rent(checked((uint)count * sizeof(int)));
        var storage = ParquetBuffer.AsSpan<int>(_rented, count);
        _buckets = storage[..bucketCount];
        _next = storage[bucketCount..];
        _buckets.Clear();
        for (var i = 0; i < paths.Length; i++)
        {
            ref var bucket = ref _buckets[Hash(paths[i]) & (bucketCount - 1)];
            _next[i] = bucket;
            bucket = i + 1;
        }
    }

    /// <summary>Returns the ordinal of the only leaf with this path, <see cref="NotFound"/> or <see cref="Duplicate"/>.</summary>
    internal readonly int Find(ImmutableArray<string> path)
    {
        if (_paths.IsEmpty)
            return NotFound;

        var match = NotFound;
        for (var i = _buckets[Hash(path) & (_buckets.Length - 1)] - 1; i >= 0; i = _next[i] - 1)
        {
            if (!_paths[i].AsSpan().SequenceEqual(path.AsSpan()))
                continue;
            if (match >= 0)
                return Duplicate;
            match = i;
        }
        return match;
    }

    internal void Dispose()
        => _rented.Dispose();

    // String hashes and HashCode are both seeded per process, so a file cannot choose names that share a bucket.
    static int Hash(ImmutableArray<string> path)
    {
        var hash = new HashCode();
        foreach (var segment in path)
            hash.Add(segment);
        return hash.ToHashCode();
    }
}

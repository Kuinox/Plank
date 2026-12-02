using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Plank.Reading;
using Plank.Schema;
using Plank.Writing;

namespace Plank.Tests.Writer;

/// <summary>
/// Columns created through <see cref="RowGroupWriter.CreateSerializedColumn{T}"/> used to stay referenced by the
/// writer, with their pooled buffers, until it was closed: creating one per row group grew memory with
/// row groups x columns. They now give their buffers back when their row group completes.
/// </summary>
internal sealed class RowGroupSerializedColumnReleaseTests
{
    const int RowsPerGroup = 1000;

    [Test]
    public async Task ColumnsCreatedPerRowGroupGiveTheirBuffersBackWhenTheRowGroupCompletes()
    {
        var schema = CreateSchema();
        using var pool = new TrackingBufferPool();
        using var stream = new MemoryStream();
        int outstandingAfterWarmup;
        int outstandingAtEnd;
        int trackedAtEnd;
        using (var writer = schema.CreateWriter(stream, CreateOptions(pool)))
        {
            outstandingAfterWarmup = 0;
            for (var i = 0; i < 300; i++)
            {
                var rowGroup = writer.StartRowGroup();
                var serialized = rowGroup.CreateSerializedColumn<int>(schema.LeafColumns[0]);
                serialized.Serialize(Values(i));
                rowGroup.Write(serialized);
                if (i == 9)
                    outstandingAfterWarmup = pool.Outstanding;
            }

            outstandingAtEnd = pool.Outstanding;
            trackedAtEnd = writer.TrackedSerializedColumnCount;
            writer.CloseFile();
        }

        // Each retained column holds at least its page header and content buffers: 580+ more without the release.
        await Assert.That(outstandingAtEnd - outstandingAfterWarmup).IsLessThan(20);
        await Assert.That(trackedAtEnd).IsEqualTo(0);
        await Assert.That(pool.Outstanding).IsEqualTo(0);
        await AssertValues(schema, stream, Enumerable.Range(0, 300).ToArray());
    }

    [Test]
    public async Task WriterDoesNotReferenceAColumnAfterItsRowGroup()
    {
        var schema = CreateSchema();
        using var pool = new TrackingBufferPool();
        using var stream = new MemoryStream();
        using var writer = schema.CreateWriter(stream, CreateOptions(pool));

        var column = WriteRowGroupAndForgetColumn(writer, schema.LeafColumns[0], 0);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        await Assert.That(column.TryGetTarget(out _)).IsFalse();
        writer.CloseFile();
    }

    [Test]
    public async Task ColumnReusedInLaterRowGroupsStillWritesAndIsReleasedOnClose()
    {
        var schema = CreateSchema();
        using var pool = new TrackingBufferPool();
        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream, CreateOptions(pool)))
        {
            SerializedColumn<int>? serialized = null;
            for (var i = 0; i < 3; i++)
            {
                var rowGroup = writer.StartRowGroup();
                serialized ??= rowGroup.CreateSerializedColumn<int>(schema.LeafColumns[0]);
                serialized.Serialize(Values(i));
                rowGroup.Write(serialized);
            }

            // Serialized but never written: the writer must still give these buffers back.
            writer.StartRowGroup();
            serialized!.Serialize(Values(3));
            await Assert.That(writer.TrackedSerializedColumnCount).IsEqualTo(1);
            writer.Dispose();
        }

        await Assert.That(pool.Outstanding).IsEqualTo(0);
    }

    [Test]
    public async Task ColumnSerializedBeforeTheRowGroupCompletesKeepsItsDataForTheNextOne()
    {
        var schema = CreateSchema();
        using var pool = new TrackingBufferPool();
        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream, CreateOptions(pool)))
        {
            var first = writer.StartRowGroup();
            var current = first.CreateSerializedColumn<int>(schema.LeafColumns[0]);
            var next = first.CreateSerializedColumn<int>(schema.LeafColumns[0]);
            current.Serialize(Values(0));
            next.Serialize(Values(1));
            first.Write(current);

            var second = writer.StartRowGroup();
            second.Write(next);
            writer.CloseFile();
        }

        await Assert.That(pool.Outstanding).IsEqualTo(0);
        await AssertValues(schema, stream, [0, 1]);
    }

    [Test]
    public async Task ColumnsCreatedOnTheWriterAreStillKeptForReuse()
    {
        var schema = CreateSchema();
        using var pool = new TrackingBufferPool();
        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream, CreateOptions(pool)))
        {
            var serialized = writer.CreateSerializedColumn<int>(schema.LeafColumns[0]);
            for (var i = 0; i < 3; i++)
            {
                var rowGroup = writer.StartRowGroup();
                serialized.Serialize(Values(i));
                rowGroup.Write(serialized);
            }

            await Assert.That(writer.TrackedSerializedColumnCount).IsEqualTo(1);
            writer.CloseFile();
        }

        await Assert.That(pool.Outstanding).IsEqualTo(0);
        await AssertValues(schema, stream, [0, 1, 2]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference<SerializedColumn<int>> WriteRowGroupAndForgetColumn(ParquetWriter writer, LeafColumn column,
        int group)
    {
        var rowGroup = writer.StartRowGroup();
        var serialized = rowGroup.CreateSerializedColumn<int>(column);
        serialized.Serialize(Values(group));
        rowGroup.Write(serialized);
        return new WeakReference<SerializedColumn<int>>(serialized);
    }

    static ParquetSchema CreateSchema()
        => new([ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.Int32)]);

    static ParquetWriterOptions CreateOptions(IParquetBufferPool pool)
        => new() { Compression = CompressionKind.None, BufferPool = pool };

    // Every value of a group is the group index, so each row group reads back as one distinct value.
    static int[] Values(int group)
        => Enumerable.Repeat(group, RowsPerGroup).ToArray();

    static async Task AssertValues(ParquetSchema schema, MemoryStream stream, int[] groups)
    {
        using var reader = schema.CreateReader(new MemoryReadSource(stream.ToArray()));
        await Assert.That(reader.RowGroups.Count).IsEqualTo(groups.Length);
        for (var i = 0; i < groups.Length; i++)
        {
            var values = new List<int>();
            foreach (var buffer in reader.RowGroups[i].Column<int>(0))
                values.AddRange(buffer.Values);
            await Assert.That(values).IsEquivalentTo(Values(groups[i]));
        }
    }

    sealed class TrackingBufferPool : IParquetBufferPool, IDisposable
    {
        readonly HashSet<nint> _allocations = [];
        readonly object _gate = new();

        public int Outstanding
        {
            get
            {
                lock (_gate)
                    return _allocations.Count;
            }
        }

        public ParquetBuffer Rent(uint minimumByteLength)
        {
            var payloadLength = checked((int)minimumByteLength);
            var allocationLength = checked(payloadLength + 128);
            var allocation = Marshal.AllocHGlobal(allocationLength);
            lock (_gate)
                _allocations.Add(allocation);
            return ParquetBuffer.Create(allocation, allocationLength, 128, payloadLength, Return);
        }

        void Return(nint allocation)
        {
            lock (_gate)
                if (!_allocations.Remove(allocation))
                    throw new InvalidOperationException("Buffer allocation was returned more than once.");
            Marshal.FreeHGlobal(allocation);
        }

        public void Dispose()
        {
            // Keep a failed assertion from leaking unmanaged memory into other tests.
            lock (_gate)
            {
                foreach (var allocation in _allocations)
                    Marshal.FreeHGlobal(allocation);
                _allocations.Clear();
            }
        }
    }
}

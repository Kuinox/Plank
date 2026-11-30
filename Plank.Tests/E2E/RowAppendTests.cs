using Plank.Reading;
using Plank.Schema;
using Plank.Writing;

namespace Plank.Tests.E2E;

/// <summary>
/// Append must write the same file as assigning the same rows one by one: same values, same row groups.
/// Tiny slot capacities and row-group targets make the appended steps grow slots, switch slots, and, for
/// variable-width rows, discard the rows stored past a row-group boundary.
/// </summary>
internal sealed class RowAppendTests
{
    delegate void Append<T>(ReadOnlySpan<T> rows);

    // Step lengths, cycled: 0 appends an empty span, a negative length assigns that many rows one by one
    // between appends, and the longest steps exceed the writer's per-step row limit.
    static readonly int[] s_steps = [1, 0, 7, 300, -2, 600, 3, -1, 257, 64];

    static ParquetWriterOptions Options(int initialRowCapacity, ulong targetRowGroupSizeBytes) => new()
    {
        RowApiMaxParallelism = 1,
        RowApiInitialRowCapacity = initialRowCapacity,
        TargetRowGroupSizeBytes = targetRowGroupSizeBytes,
        Compression = CompressionKind.None
    };

    /// <summary>Splits the rows into steps: (start, length, appended) where unappended rows are assigned one by one.</summary>
    static List<(int Start, int Length, bool Appended)> Plan(int rowCount)
    {
        var plan = new List<(int, int, bool)>();
        var next = 0;
        for (var step = 0; next < rowCount; step++)
        {
            var length = s_steps[step % s_steps.Length];
            var appended = length >= 0;
            length = Math.Min(Math.Abs(length), rowCount - next);
            plan.Add((next, length, appended));
            next += length;
        }
        return plan;
    }

    static void Feed<T>(T[] rows, Append<T> append, Action<T> assignOne)
    {
        foreach (var (start, length, appended) in Plan(rows.Length))
        {
            if (appended)
                append(rows.AsSpan(start, length));
            else
                for (var i = start; i < start + length; i++)
                    assignOne(rows[i]);
        }
    }

    static void AssertSameFile(byte[] expected, byte[] actual, string schema)
    {
        if (!expected.AsSpan().SequenceEqual(actual))
            throw new InvalidOperationException($"{schema}: appended rows wrote a different file than rows assigned one by one.");
    }

    [Test]
    [Arguments(1, 100UL)]
    [Arguments(3, 100UL)]
    [Arguments(1024, 1UL)]
    [Arguments(1024, 128UL * 1024 * 1024)]
    public void FixedWidthAppendMatchesRowByRow(int initialRowCapacity, ulong target)
    {
        var rows = Enumerable.Range(0, 2500).Select(static i => new EvolvingRowSchema
        {
            Id = i,
            Added = i * 3,
            Maybe = i % 5 == 0 ? null : -i
        }).ToArray();

        using var expected = new MemoryStream();
        using (var writer = EvolvingRowSchema.CreateRowWriter(expected, Options(initialRowCapacity, target)))
        {
            foreach (var value in rows)
            {
                var row = writer.GetRow();
                row.Id = value.Id;
                row.Added = value.Added;
                row.Maybe = value.Maybe;
            }
            writer.Complete();
        }

        using var actual = new MemoryStream();
        using (var writer = EvolvingRowSchema.CreateRowWriter(actual, Options(initialRowCapacity, target)))
        {
            // A cursor row left pending before an append is committed by it, and the cursor keeps working after it.
            var cursor = writer.CreateCursor();
            foreach (var (start, length, appended) in Plan(rows.Length))
            {
                if (appended)
                {
                    writer.Append(rows.AsSpan(start, length));
                    continue;
                }
                for (var i = start; i < start + length; i++)
                {
                    cursor.NextRow();
                    cursor.Id = rows[i].Id;
                    cursor.Added = rows[i].Added;
                    cursor.Maybe = rows[i].Maybe;
                }
            }
            writer.Complete();
        }

        AssertSameFile(expected.ToArray(), actual.ToArray(), nameof(EvolvingRowSchema));
        if (target == 100UL)
        {
            using var reader = EvolvingRowSchema.CreateReader(new MemoryStream(actual.ToArray()));
            if (reader.RowGroups.Count < 2)
                throw new InvalidOperationException("The fixed-width test did not cross a row-group boundary.");
        }
    }

    [Test]
    [Arguments(1, 64UL)]
    [Arguments(2, 700UL)]
    [Arguments(1024, 4096UL)]
    [Arguments(1024, 1UL)]
    public void VariableWidthAppendMatchesRowByRow(int initialRowCapacity, ulong target)
    {
        var rows = Enumerable.Range(0, 2500).Select(static i => new DatasetRowSchema
        {
            Value = i,
            Path = Enumerable.Range(0, i % 17).Select(b => (byte)(b + i)).ToArray()
        }).ToArray();

        using var expected = new MemoryStream();
        using (var writer = DatasetRowSchema.CreateRowWriter(expected, Options(initialRowCapacity, target)))
        {
            foreach (var value in rows)
            {
                var row = writer.GetRow();
                row.Value = value.Value;
                row.Path = value.Path;
            }
            writer.Complete();
        }

        using var actual = new MemoryStream();
        using (var writer = DatasetRowSchema.CreateRowWriter(actual, Options(initialRowCapacity, target)))
        {
            Feed(rows, writer.Append, value =>
            {
                var row = writer.GetRow();
                row.Value = value.Value;
                row.Path = value.Path;
            });
            writer.Complete();
        }

        AssertSameFile(expected.ToArray(), actual.ToArray(), nameof(DatasetRowSchema));
        using var source = new MemoryReadSource(actual.ToArray());
        using var reader = DatasetRowSchema.CreateRowReader(source);
        var count = 0;
        while (reader.MoveNext())
        {
            if (reader.Current.Value != count || !reader.Current.Path.Value.SequenceEqual(rows[count].Path.Span))
                throw new InvalidOperationException($"Appended row {count} did not round-trip.");
            count++;
        }
        if (count != rows.Length)
            throw new InvalidOperationException($"Expected {rows.Length} appended rows, read {count}.");
    }

    [Test]
    [Arguments(1, 64UL)]
    [Arguments(4, 1000UL)]
    public void StructGroupAppendMatchesRowByRow(int initialRowCapacity, ulong target)
    {
        var rows = Enumerable.Range(0, 1500).Select(static i => new NullableStructGroupRow
        {
            Position = i % 3 == 0 ? null : new NullableStructPoint { X = i, Y = -i },
            Details = new NullableStructContainer
            {
                Position = i % 4 == 0 ? null : new NullableStructPoint { X = i * 2, Y = i * 7 },
                Id = i
            },
            Metrics = new NullableStructMetrics { Count = i % 2 == 0 ? null : i }
        }).ToArray();

        using var expected = new MemoryStream();
        using (var writer = NullableStructGroupRow.CreateRowWriter(expected, Options(initialRowCapacity, target)))
        {
            foreach (var value in rows)
            {
                var row = writer.GetRow();
                row.Position = value.Position;
                row.Details = value.Details;
                row.Metrics = value.Metrics;
            }
            writer.Complete();
        }

        using var actual = new MemoryStream();
        using (var writer = NullableStructGroupRow.CreateRowWriter(actual, Options(initialRowCapacity, target)))
        {
            Feed(rows, writer.Append, value =>
            {
                var row = writer.GetRow();
                row.Position = value.Position;
                row.Details = value.Details;
                row.Metrics = value.Metrics;
            });
            writer.Complete();
        }

        AssertSameFile(expected.ToArray(), actual.ToArray(), nameof(NullableStructGroupRow));
    }

    [Test]
    [Arguments(1, 512UL)]
    [Arguments(2, 4096UL)]
    [Arguments(1024, 32UL * 1024)]
    public void NestedAppendMatchesRowByRow(int initialRowCapacity, ulong target)
    {
        var rows = Enumerable.Range(0, 1500).Select(static i => new GeneratedNestedRowSchema
        {
            Sequence = i,
            CorrelationId = GeneratedNestedRowE2ETests.CreateGuid(i),
            Label = $"row-{i}",
            Values = GeneratedNestedRowE2ETests.CreateValues(i),
            Scores = GeneratedNestedRowE2ETests.CreateScores(i),
            Location = GeneratedNestedRowE2ETests.CreateLocation(i),
            Items = GeneratedNestedRowE2ETests.CreateItems(i),
            Names = GeneratedNestedRowE2ETests.CreateNames(i),
            Identifiers = GeneratedNestedRowE2ETests.CreateIdentifiers(i),
            Dates = GeneratedNestedRowE2ETests.CreateDates(i),
            Times = GeneratedNestedRowE2ETests.CreateTimes(i),
            Timestamps = GeneratedNestedRowE2ETests.CreateTimestamps(i),
            Instants = GeneratedNestedRowE2ETests.CreateInstants(i)
        }).ToArray();

        using var expected = new MemoryStream();
        using (var writer = GeneratedNestedRowSchema.CreateRowWriter(expected, Options(initialRowCapacity, target)))
        {
            foreach (var value in rows)
                Assign(writer.GetRow(), value);
            writer.Complete();
        }

        using var actual = new MemoryStream();
        using (var writer = GeneratedNestedRowSchema.CreateRowWriter(actual, Options(initialRowCapacity, target)))
        {
            Feed(rows, writer.Append, value => Assign(writer.GetRow(), value));
            writer.Complete();
        }

        AssertSameFile(expected.ToArray(), actual.ToArray(), nameof(GeneratedNestedRowSchema));
        using var reader = GeneratedNestedRowSchema.Schema.CreateReader(new MemoryStream(actual.ToArray()));
        if (target == 512UL && reader.RowGroups.Count < 2)
            throw new InvalidOperationException("The nested test did not cross a row-group boundary.");
    }

    static void Assign(GeneratedNestedRowSchema.Row row, GeneratedNestedRowSchema value)
    {
        row.Sequence = value.Sequence;
        row.CorrelationId = value.CorrelationId;
        row.Label = value.Label;
        row.Values = value.Values;
        row.Scores = value.Scores;
        row.Location = value.Location;
        row.Items = value.Items;
        row.Names = value.Names;
        row.Identifiers = value.Identifiers;
        row.Dates = value.Dates;
        row.Times = value.Times;
        row.Timestamps = value.Timestamps;
        row.Instants = value.Instants;
    }

    [Test]
    public void NullRowIsRejectedBeforeAnythingIsStored()
    {
        using var stream = new MemoryStream();
        using (var writer = DatasetRowSchema.CreateRowWriter(stream, Options(1, 64UL)))
        {
            writer.Append([new DatasetRowSchema { Value = 1, Path = new byte[] { 1 } }]);
            var rejected = false;
            try
            {
                writer.Append([new DatasetRowSchema { Value = 2 }, null!]);
            }
            catch (ArgumentException exception) when (exception.ParamName == "rows")
            {
                rejected = true;
            }
            if (!rejected)
                throw new InvalidOperationException("Append accepted a null row.");
            writer.Complete();
        }

        using var source = new MemoryReadSource(stream.ToArray());
        using var reader = DatasetRowSchema.CreateRowReader(source);
        if (!reader.MoveNext() || reader.Current.Value != 1 || reader.MoveNext())
            throw new InvalidOperationException("A rejected append stored rows.");
    }

    [Test]
    public void AppendAfterCompleteIsRejected()
    {
        using var stream = new MemoryStream();
        using var writer = EvolvingRowSchema.CreateRowWriter(stream, Options(4, 100UL));
        writer.Append([new EvolvingRowSchema { Id = 1 }]);
        writer.Complete();
        var rejected = false;
        try
        {
            writer.Append([new EvolvingRowSchema { Id = 2 }]);
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }
        if (!rejected)
            throw new InvalidOperationException("A completed writer accepted appended rows.");
    }

    [Test]
    public void AppendedRowsAreNotPending()
    {
        // Append commits its last row, so a following GetRow starts a new row rather than reopening it.
        using var stream = new MemoryStream();
        using (var writer = EvolvingRowSchema.CreateRowWriter(stream, Options(2, 100UL)))
        {
            writer.Append([new EvolvingRowSchema { Id = 1 }, new EvolvingRowSchema { Id = 2 }]);
            var row = writer.GetRow();
            row.Id = 3;
            writer.Append([new EvolvingRowSchema { Id = 4 }]);
            writer.Complete();
        }

        using var source = new MemoryReadSource(stream.ToArray());
        using var reader = EvolvingRowSchema.CreateRowReader(source);
        for (var id = 1; id <= 4; id++)
        {
            if (!reader.MoveNext() || reader.Current.Id != id)
                throw new InvalidOperationException($"Expected row {id}.");
        }
        if (reader.MoveNext())
            throw new InvalidOperationException("Append wrote an extra row.");
    }
}

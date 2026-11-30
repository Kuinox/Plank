# Row write layer

The row write layer ingests rows and automatically creates row groups around the target size.

Use this layer when you want to produce good Parquet files without managing their structure yourself.

By default, row groups target [128 MiB](https://iceberg.apache.org/docs/latest/configuration/#write-properties).

It can also roll over to a new file around the [512 MiB](https://iceberg.apache.org/docs/latest/configuration/#write-properties) default target with `EventSchema.CreateRowWriter(filePath, file)`.

## Write rows

The example uses [EventSchema](../schema.md#define-a-schema). Set `path` to the output file, such as `"events.parquet"`.

[!code-csharp[](../../../Samples/Plank.Sample/RowApiSample.cs#WriteRows)]

`writer.GetRow()` commits the previously returned row and returns a small view over the next reusable row buffer.
Assign the generated row properties to write into their corresponding column buffers.
Use a row only until the next `GetRow()`, `Complete()`, `Reset()`, or `Dispose()` call.
`Complete()` commits the last row.

The generated `PipelineWriter` is a class: it can be stored in a field and reused with `Reset()`.
Only the temporary `Row` view is a `ref struct`; it cannot be kept across an `await` or `yield` boundary.

## Append schema objects

When the rows already exist as instances of the schema class, append them without assigning each property:

```csharp
EventSchema[] events = LoadEvents();
using var writer = EventSchema.CreateRowWriter(stream);
writer.Append(events);
writer.Complete();
```

`Append` takes a `ReadOnlySpan<EventSchema>`, so it accepts an array, a slice, or `CollectionsMarshal.AsSpan(list)`.
Call it as many times as needed, and mix it with `GetRow()` or a cursor: a row that was being assigned is committed
first, and the appended rows are all committed when `Append` returns.

The rows are copied one property at a time, a few hundred rows per step, and committed together. The file is the
same as assigning the same rows one by one, including where row groups end. Each row is read once and not retained,
but binary values such as `byte[]` and `ReadOnlyMemory<byte>` are referenced, not copied, until their row group is
written: do not modify them before `Complete()`.

A null row throws `ArgumentException` before anything is stored. Any other exception leaves the file unusable, as
with a failing row setter: dispose the writer.

## Reuse a cursor in a hot loop

For repeated assignments, keep one mutable cursor outside the loop:

```csharp
var row = writer.CreateCursor();
for (var id = 0; id < 100; id++)
{
    row.NextRow();
    row.Id = id;
    row.Name = "event"u8.ToArray();
    row.OccurredAt = DateTimeOffset.UtcNow;
}
writer.Complete();
```

`CreateCursor()` does not reserve a row. `NextRow()` commits the previous pending row and
positions the cursor on the next row; `Complete()` commits the last one. Do not assign
properties before the first successful `NextRow()`. After another cursor or `GetRow()`
advances the writer, call `NextRow()` on this cursor before assigning again.

The cursor retains one GC-tracked managed ref per column, initialized on its first
`NextRow()` and rebound when a buffer grows or the writer switches slots. Setters use
these refs directly, without array null probes or bounds checks. Row advancement still
validates writer state and capacity; variable-width row-size accounting is unchanged.
One buffer-generation comparison detects when rebinding is necessary, including after
`Reset()`. The cold refresh helper returns a new internal buffer holder instead of
taking the cursor by reference, allowing the JIT to keep the row index in a register.
Even a wide cursor is initialized only once, not copied for every row. Pass it to
helpers with `ref` and avoid by-value copies or readonly receivers.

`PipelineWriter` remains a class. Only `RowCursor` is a mutable `ref struct`, so
create a new local cursor after an `await` or `yield`. A cursor can be reused after
`Reset()` by calling `NextRow()` again. Do not assign through a cursor after the
writer advances, completes, resets, or is disposed until it is positioned again.
Neither the writer nor its cursors support concurrent writes.

The row writer handles row-group construction, encoding, and file finalization. `Complete()` commits the file. If
writing fails first, `Dispose()` stops the workers and releases resources without committing the incomplete file.
A disposed writer cannot be reused.

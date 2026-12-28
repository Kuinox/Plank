using Plank.Reading.Logical;
using Plank.Reading.Logical.Internal;
using Plank.Schema;
using TextEncoding = System.Text.Encoding;

namespace Plank.Writing;

sealed class LatestRowGroupValues
{
    // The footer can declare any number of rows, and the pages show only while reading whether they exist.
    // Row groups up to this size are still read into an array of their final length.
    const int InitialRowCapacity = 1 << 20;

    readonly Column[] _columns;
    readonly Array[] _values;

    LatestRowGroupValues(Column[] columns, Array[] values)
    {
        _columns = columns;
        _values = values;
    }

    internal static LatestRowGroupValues Read(RowGroup rowGroup, Column[] columns)
    {
        if (rowGroup.RowCount > int.MaxValue)
            throw new NotSupportedException("Appending to a row group with more than Int32.MaxValue rows is not supported.");

        var values = new Array[columns.Length];
        for (var i = 0; i < columns.Length; i++)
        {
            var column = columns[i];
            if (column.Options.Repetition == ParquetRepetition.Repeated)
                throw new NotSupportedException(
                    $"Appending to the latest row group is not supported for repeated column '{column.Name}'.");

            var optional = column.Options.Repetition == ParquetRepetition.Optional;
            if (column.Converter is { } converter)
            {
                // Retained values are read as the converter's value type so they feed straight back through it.
                values[i] = converter.ReadLatestRowGroupValues(rowGroup, i, optional);
                continue;
            }

            values[i] = column.PhysicalType switch
            {
                ParquetPhysicalType.Boolean => optional
                    ? ReadFixed<bool?>(rowGroup, i)
                    : ReadFixed<bool>(rowGroup, i),
                ParquetPhysicalType.Int32 => optional
                    ? ReadFixed<int?>(rowGroup, i)
                    : ReadFixed<int>(rowGroup, i),
                ParquetPhysicalType.Int64 => optional
                    ? ReadFixed<long?>(rowGroup, i)
                    : ReadFixed<long>(rowGroup, i),
                ParquetPhysicalType.Float => optional
                    ? ReadFixed<float?>(rowGroup, i)
                    : ReadFixed<float>(rowGroup, i),
                ParquetPhysicalType.Double => optional
                    ? ReadFixed<double?>(rowGroup, i)
                    : ReadFixed<double>(rowGroup, i),
                ParquetPhysicalType.ByteArray or ParquetPhysicalType.FixedLenByteArray or ParquetPhysicalType.Int96
                    => ReadBinary(rowGroup, i),
                _ => throw new NotSupportedException(
                    $"Appending to the latest row group is not supported for physical type '{column.PhysicalType}'.")
            };
        }

        return new LatestRowGroupValues(columns, values);
    }

    internal Array GetValues<T>(int columnOrdinal)
    {
        var source = _values[columnOrdinal];
        var column = _columns[columnOrdinal];
        if (source is T[])
            return source;
        if (RetainRawNanoseconds<T>(column))
        {
            // Validate time of day without rounding the retained values to ticks.
            if (column.LogicalType is LogicalType.Time)
            {
                if (source is long[] times)
                {
                    foreach (var time in times)
                        ColumnChunkReader.DecodeTime(time, column.LogicalType);
                }
                else
                {
                    foreach (var time in (long?[])source)
                        if (time.HasValue)
                            ColumnChunkReader.DecodeTime(time.Value, column.LogicalType);
                }
            }
            return source;
        }

        if (source is byte[][] binary)
        {
            if (typeof(T) == typeof(ReadOnlyMemory<byte>))
            {
                var memories = new ReadOnlyMemory<byte>[binary.Length];
                for (var i = 0; i < memories.Length; i++)
                    memories[i] = binary[i];
                return (T[])(object)memories;
            }
            if (typeof(T) == typeof(ReadOnlyMemory<byte>?))
            {
                var memories = new ReadOnlyMemory<byte>?[binary.Length];
                for (var i = 0; i < memories.Length; i++)
                    if (binary[i] is { } payload)
                        memories[i] = new ReadOnlyMemory<byte>(payload);
                return (T[])(object)memories;
            }
        }

        var result = new T[source.Length];
        for (var i = 0; i < result.Length; i++)
            result[i] = ConvertValue<T>(source.GetValue(i), column);
        return result;
    }

    static bool RetainRawNanoseconds<T>(Column column)
    {
        if (column.Converter is not null)
            return false;
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return column.LogicalType switch
        {
            LogicalType.Time { Unit: TimeUnit.Nanos } => target == typeof(TimeOnly),
            LogicalType.Timestamp { Unit: TimeUnit.Nanos } =>
                target == typeof(DateTime) || target == typeof(DateTimeOffset),
            _ => false
        };
    }

    internal static T[] ReadFixed<T>(RowGroup rowGroup, int columnOrdinal)
    {
        var rowCount = checked((int)rowGroup.RowCount);
        var result = new T[Math.Min(rowCount, InitialRowCapacity)];
        var offset = 0;
        foreach (var buffer in rowGroup.Column<T>(columnOrdinal))
        {
            EnsureCapacity(ref result, checked(offset + buffer.Count), rowCount);
            buffer.Values.CopyTo(result.AsSpan(offset));
            offset += buffer.Count;
        }

        ValidateRowCount(columnOrdinal, offset, rowCount);
        return result;
    }

    static byte[][] ReadBinary(RowGroup rowGroup, int columnOrdinal)
    {
        var rowCount = checked((int)rowGroup.RowCount);
        var result = new byte[Math.Min(rowCount, InitialRowCapacity)][];
        var offset = 0;
        foreach (var buffer in rowGroup.Column<byte>(columnOrdinal))
        {
            EnsureCapacity(ref result, checked(offset + buffer.Count), rowCount);
            for (var i = 0; i < buffer.Count; i++)
                result[offset++] = buffer.IsNull(i) ? null! : buffer.GetValue(i).ToArray();
        }

        ValidateRowCount(columnOrdinal, offset, rowCount);
        return result;
    }

    // Grows towards the declared row count as values arrive, so the array ends with exactly that length.
    static void EnsureCapacity<T>(ref T[] values, int count, int rowCount)
    {
        if (count > rowCount)
            throw new CorruptParquetException($"Column data exceeds the {rowCount} rows of its row group.");
        if (count > values.Length)
            Array.Resize(ref values, (int)Math.Min(rowCount, Math.Max(count, 2L * values.Length)));
    }

    static void ValidateRowCount(int columnOrdinal, int count, int rowCount)
    {
        if (count != rowCount)
            throw new CorruptParquetException(
                $"Column {columnOrdinal} ended after {count} values; expected {rowCount}.");
    }

    static T ConvertValue<T>(object? value, Column column)
    {
        if (value is null)
            return default!;
        if (value is T typed)
            return typed;

        object converted = value switch
        {
            int number => ConvertInt32<T>(number, column),
            long number => ConvertInt64<T>(number, column),
            byte[] bytes => ConvertBinary<T>(bytes, column),
            _ => throw Unsupported<T>(column)
        };
        return (T)converted;
    }

    static object ConvertInt32<T>(int value, Column column)
    {
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (target == typeof(decimal))
            return ParquetDecimalConverter.FromInt32(value, column);
        if (target == typeof(byte))
            return (uint)value <= byte.MaxValue ? (byte)value :
                throw new CorruptParquetException($"Value {value} is outside the UINT_8 range.");
        if (target == typeof(ushort))
            return (uint)value <= ushort.MaxValue ? (ushort)value :
                throw new CorruptParquetException($"Value {value} is outside the UINT_16 range.");
        if (target == typeof(uint))
            return unchecked((uint)value);
        if (target == typeof(DateOnly))
            return ColumnChunkReader.DecodeDate(value);
        if (target == typeof(TimeOnly))
            return ColumnChunkReader.DecodeTime(value, column.LogicalType);
        throw Unsupported<T>(column);
    }

    static object ConvertInt64<T>(long value, Column column)
    {
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (target == typeof(decimal))
            return ParquetDecimalConverter.FromInt64(value, column);
        if (target == typeof(ulong))
            return unchecked((ulong)value);
        if (target == typeof(TimeOnly))
            return ColumnChunkReader.DecodeTime(value, column.LogicalType);
        if (target == typeof(DateTimeOffset))
            return DecodeTimestamp(value, column.LogicalType);
        if (target == typeof(DateTime))
        {
            var timestamp = DecodeTimestampValue(value, column.LogicalType).UtcDateTime;
            return column.LogicalType is LogicalType.Timestamp { IsAdjustedToUtc: false }
                ? DateTime.SpecifyKind(timestamp, DateTimeKind.Unspecified)
                : timestamp;
        }
        throw Unsupported<T>(column);
    }

    static object ConvertBinary<T>(byte[] value, Column column)
    {
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (target == typeof(decimal))
            return ParquetDecimalConverter.ReadBigEndian(value, column);
        if (target == typeof(string))
            return TextEncoding.UTF8.GetString(value);
        if (target == typeof(Guid))
            return new Guid(value, bigEndian: true);
        throw new NotSupportedException($"Cannot append binary values as '{typeof(T)}'.");
    }

    static DateTimeOffset DecodeTimestamp(long value, LogicalType? logicalType)
    {
        if (logicalType is LogicalType.Timestamp { IsAdjustedToUtc: false })
            throw new NotSupportedException(
                "DateTimeOffset append is not supported for timestamps with local semantics.");
        return DecodeTimestampValue(value, logicalType);
    }

    static DateTimeOffset DecodeTimestampValue(long value, LogicalType? logicalType)
        => new(ColumnChunkReader.DecodeTimestampTicks(value, logicalType), TimeSpan.Zero);

    static NotSupportedException Unsupported<T>(Column column)
        => new($"Column '{column.Name}' cannot append retained values as '{typeof(T)}'.");
}

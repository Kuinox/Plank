using System.Buffers.Binary;
using System.Collections.Immutable;
using Plank.Schema;
using Plank.Writing;

namespace Plank.Tests.Reader;

/// <summary>
/// A column chunk may exceed Int32.MaxValue bytes (its size and offset are i64 in the format); only pages are
/// bounded by i32. Arrow reads such chunks, and Plank's writer produces them.
/// </summary>
internal sealed class LargeColumnChunkTests
{
    // Small values keep the min/max statistics each page header and the column index carry small; the chunk is
    // above Int32.MaxValue bytes through the number of values.
    const int ValueLength = 32 * 1024;
    const int ValueCount = 70_000;

    // Writes and reads a 2.3 GB file; too heavy for the regular suite.
    [Test]
    [Explicit]
    public void ColumnChunkAboveInt32MaxValueRoundTrips()
    {
        var schema = new ParquetSchema([
            ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.ByteArray,
                new ColumnOptions(encodings: ImmutableArray.Create(EncodingKind.Plain)))
        ]);
        var path = Path.Combine(Path.GetTempPath(), $"plank-large-chunk-{Guid.NewGuid():N}.parquet");
        try
        {
            using (var stream = File.Create(path))
            {
                var writer = schema.CreateWriter(stream, new ParquetWriterOptions());
                var column = writer.CreateSerializedColumn<byte[]>(schema.LeafColumns[0]);
                var values = new byte[ValueCount][];
                for (var i = 0; i < ValueCount; i++)
                {
                    values[i] = new byte[ValueLength];
                    BinaryPrimitives.WriteInt32LittleEndian(values[i], i);
                    BinaryPrimitives.WriteInt32LittleEndian(values[i].AsSpan(ValueLength - 4), ~i);
                }
                column.Serialize(values);
                writer.StartRowGroup().Write(column);
                writer.CloseFile();
            }

            // One row group of one column: the chunk is the file but for its small header and footer.
            var fileLength = new FileInfo(path).Length;
            if (fileLength < (long)ValueCount * ValueLength || (long)ValueCount * ValueLength <= int.MaxValue)
                throw new InvalidOperationException($"The file is only {fileLength} bytes.");

            using var reader = schema.CreateReader(File.OpenRead(path));

            var read = 0;
            foreach (var buffer in reader.RowGroups[0].Column<byte>(0))
                for (var i = 0; i < buffer.Count; i++, read++)
                {
                    var value = buffer.GetValue(i);
                    if (value.Length != ValueLength ||
                        BinaryPrimitives.ReadInt32LittleEndian(value) != read ||
                        BinaryPrimitives.ReadInt32LittleEndian(value[(ValueLength - 4)..]) != ~read)
                        throw new InvalidOperationException($"Value {read} did not round trip.");
                }
            if (read != ValueCount)
                throw new InvalidOperationException($"Read {read} values instead of {ValueCount}.");
        }
        finally
        {
            File.Delete(path);
        }
    }
}

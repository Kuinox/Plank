using Plank.Schema;
using Plank.Writing;

namespace Plank.Tests.Writer;

/// <summary>
/// The reader cannot open a column chunk above <see cref="int.MaxValue"/> bytes, so the writer must not
/// produce one silently.
/// </summary>
internal sealed class ColumnChunkSizeLimitTests
{
    static readonly ParquetSchema Schema = new([ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.Int32)]);

    [Test]
    public void ChunkSizeLimitMatchesWhatTheReaderAccepts()
    {
        RowGroupWriter.ThrowIfColumnChunkTooLarge("value", int.MaxValue);
        try
        {
            RowGroupWriter.ThrowIfColumnChunkTooLarge("value", (long)int.MaxValue + 1);
        }
        catch (InvalidOperationException error) when (error.Message.Contains("'value'", StringComparison.Ordinal))
        {
            return;
        }

        throw new InvalidOperationException("A chunk above Int32.MaxValue bytes was accepted.");
    }

    [Test]
    public void OrdinaryChunksStillWriteAndRead()
    {
        using var stream = new MemoryStream();
        var writer = Schema.CreateWriter(stream, new ParquetWriterOptions());
        var column = writer.CreateSerializedColumn<int>(Schema.LeafColumns[0]);
        column.Serialize([1, 2, 3]);
        writer.StartRowGroup().Write(column);
        writer.CloseFile();

        using var reader = Schema.CreateReader(new MemoryStream(stream.ToArray(), writable: false));
        var values = new List<int>();
        foreach (var buffer in reader.RowGroups[0].Column<int>(0))
            values.AddRange(buffer.Values.ToArray());
        if (!values.SequenceEqual([1, 2, 3]))
            throw new InvalidOperationException("Values did not round trip.");
    }
}

using Plank.Reading;
using Plank.Schema;
using Plank.Writing;

namespace Plank.Tests.Writer;

/// <summary>
/// Columns created per row group (through <see cref="RowGroupWriter.CreateSerializedColumn{T}"/>) used to be kept by
/// the writer until it was disposed, so memory grew with row groups x columns.
/// </summary>
internal sealed class SerializedColumnRetentionTests
{
    [Test]
    public async Task ColumnsDroppedAfterTheirRowGroupAreNotRetainedByTheWriter()
    {
        var schema = new ParquetSchema([ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.Int32)]);
        using var stream = new MemoryStream();
        using var writer = schema.CreateWriter(stream, new ParquetWriterOptions { Compression = CompressionKind.None });
        for (var i = 0; i < 500; i++)
        {
            if (i % 100 == 99)
                GC.Collect();
            WriteRowGroup(writer, schema.LeafColumns[0], i);
        }

        GC.Collect();
        await Assert.That(writer.TrackedSerializedColumnCount).IsLessThan(200);
        writer.CloseFile();

        using var reader = schema.CreateReader(new MemoryReadSource(stream.ToArray()));
        await Assert.That(reader.RowGroups.Count).IsEqualTo(500);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void WriteRowGroup(ParquetWriter writer, LeafColumn column, int value)
    {
        var rowGroup = writer.StartRowGroup();
        var serialized = rowGroup.CreateSerializedColumn<int>(column);
        serialized.Serialize([value]);
        rowGroup.Write(serialized);
    }
}

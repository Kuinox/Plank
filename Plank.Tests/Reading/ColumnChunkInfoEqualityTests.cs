using System.Collections.Immutable;
using Plank.Reading.Physical;
using Plank.Schema;

namespace Plank.Tests.Reading;

internal sealed class ColumnChunkInfoEqualityTests
{
    // ParquetColumnChunkInfo is a record struct: its generated equality compares Encodings, whose inline-array
    // storage has no built-in Equals/GetHashCode.
    [Test]
    public async Task ColumnChunkInfoHasValueEquality()
    {
        var plain = new ColumnOptions(encodings: ImmutableArray.Create(EncodingKind.Plain));
        var delta = new ColumnOptions(encodings: ImmutableArray.Create(EncodingKind.DeltaBinaryPacked));
        var schema = new ParquetSchema([
            ColumnDefinition.RequiredLeaf("a", ParquetPhysicalType.Int32, plain),
            ColumnDefinition.RequiredLeaf("b", ParquetPhysicalType.Int32, delta)]);
        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream))
        {
            var group = writer.StartRowGroup();
            for (var i = 0; i < schema.LeafColumns.Length; i++)
            {
                var column = group.CreateSerializedColumn<int>(schema.LeafColumns[i]);
                column.Serialize([1, 2, 3]);
                group.Write(column);
            }
            writer.CloseFile();
        }

        using var reader = new ParquetFileReader();
        reader.Reset(new MemoryStream(stream.ToArray(), writable: false));
        var a = reader.Metadata.ColumnChunk(0, 0);
        var sameA = reader.Metadata.ColumnChunks[0];
        var b = reader.Metadata.ColumnChunk(0, 1);

        await Assert.That(a.Equals(sameA)).IsTrue();
        await Assert.That(((object)a).Equals(sameA)).IsTrue();
        await Assert.That(a == sameA).IsTrue();
        await Assert.That(a.GetHashCode()).IsEqualTo(sameA.GetHashCode());
        await Assert.That(a.Equals(b)).IsFalse();

        await Assert.That(a.Encodings.Equals(sameA.Encodings)).IsTrue();
                await Assert.That(a.Encodings.GetHashCode()).IsEqualTo(sameA.Encodings.GetHashCode());
        await Assert.That(a.Encodings.Equals(b.Encodings)).IsFalse();
        await Assert.That(a.Encodings.Equals((object)b.Encodings)).IsFalse();
        await Assert.That(default(ParquetColumnChunkEncodings).Equals(a.Encodings)).IsFalse();
        await Assert.That(default(ParquetColumnChunkEncodings).Equals(default)).IsTrue();
        await Assert.That(a.Encodings == sameA.Encodings).IsTrue();
        await Assert.That(a.Encodings != b.Encodings).IsTrue();
    }
}

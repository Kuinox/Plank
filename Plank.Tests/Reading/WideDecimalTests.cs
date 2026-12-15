using System.Buffers.Binary;
using Plank.Schema;
using Plank.Writing;

namespace Plank.Tests.Reading;

internal sealed class WideDecimalTests
{
    static readonly ParquetSchema Schema = new([
        ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.FixedLenByteArray,
            new ColumnOptions(typeLength: 16), logicalType: new LogicalType.Decimal(38, 18))
    ]);

    [Test]
    public async Task ExactlyRepresentableValuesRoundTrip()
    {
        decimal[] values = [-12345678901234567890.12345678m, 0m, 0.000000000000000001m];
        using var output = new MemoryStream();
        using (var writer = Schema.CreateWriter(output))
        {
            var column = writer.CreateSerializedColumn<decimal>(Schema.LeafColumns[0]);
            column.Serialize(values);
            writer.StartRowGroup().Write(column);
            writer.CloseFile();
        }

        using var reader = Schema.CreateReader(new MemoryStream(output.ToArray()));
        var actual = new List<decimal>();
        foreach (var buffer in reader.RowGroups[0].Column<decimal>(0))
            actual.AddRange(buffer.Values);
        await Assert.That(actual.ToArray()).IsEquivalentTo(values);
    }

    [Test]
    public void InexactValueIsNotRounded()
    {
        var payload = new byte[16];
        BinaryPrimitives.WriteInt128BigEndian(payload, (Int128)decimal.MaxValue + 1);
        Assert.Throws<CorruptParquetException>(() =>
            ParquetDecimalConverter.ReadBigEndian(payload, Schema.LeafColumns[0].Column));
    }
}

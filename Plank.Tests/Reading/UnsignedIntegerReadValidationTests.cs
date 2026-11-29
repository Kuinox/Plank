using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Schema;

namespace Plank.Tests.Reading;

internal sealed class UnsignedIntegerReadValidationTests
{
    // Unsigned CLR integers are decoded with an unchecked cast, so they are accepted only for columns annotated as
    // unsigned integers of at most their width; anything else would wrap (-300 read as byte was 212), like
    // sbyte and short, which are not accepted at all.
    [Test]
    [Arguments(null, null, "byte", false)]
    [Arguments(null, null, "ushort", false)]
    [Arguments(null, null, "uint", false)]
    [Arguments(null, null, "ulong", false)]
    [Arguments(8, false, "byte", true)]
    [Arguments(8, false, "ushort", true)]
    [Arguments(8, false, "uint", true)]
    [Arguments(16, false, "byte", false)]
    [Arguments(16, false, "ushort", true)]
    [Arguments(32, false, "ushort", false)]
    [Arguments(32, false, "uint", true)]
    [Arguments(64, false, "ulong", true)]
    [Arguments(8, true, "byte", false)]
    [Arguments(16, true, "ushort", false)]
    [Arguments(32, true, "uint", false)]
    [Arguments(64, true, "ulong", false)]
    public async Task UnsignedReadsRequireAnUnsignedAnnotationNoWiderThanTheClrType(int? bitWidth, bool? signed,
        string clrType, bool accepted)
    {
        var physical = bitWidth == 64 || bitWidth is null && clrType == "ulong"
            ? ParquetPhysicalType.Int64
            : ParquetPhysicalType.Int32;
        LogicalType? logicalType = bitWidth is { } width ? new LogicalType.Int((byte)width, signed!.Value) : null;
        var schema = new ParquetSchema([ColumnDefinition.RequiredLeaf("value", physical, logicalType: logicalType)]);
        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream))
        {
            var group = writer.StartRowGroup();
            if (physical == ParquetPhysicalType.Int64)
            {
                var column = group.CreateSerializedColumn<long>(schema.LeafColumns[0]);
                column.Serialize([1, 2, 100]);
                group.Write(column);
            }
            else
            {
                var column = group.CreateSerializedColumn<int>(schema.LeafColumns[0]);
                column.Serialize([1, 2, 100]);
                group.Write(column);
            }
            writer.CloseFile();
        }

        using var reader = schema.CreateReader(new MemoryReadSource(stream.ToArray()));
        var rowGroup = reader.RowGroups[0];
        switch (clrType)
        {
            case "byte":
                await Check<byte>(rowGroup, accepted, [1, 2, 100]);
                break;
            case "ushort":
                await Check<ushort>(rowGroup, accepted, [1, 2, 100]);
                break;
            case "uint":
                await Check<uint>(rowGroup, accepted, [1, 2, 100]);
                break;
            default:
                await Check<ulong>(rowGroup, accepted, [1, 2, 100]);
                break;
        }
    }

    static async Task Check<T>(RowGroup rowGroup, bool accepted, T[] expected)
        where T : struct
    {
        if (!accepted)
        {
            await Assert.That(() => rowGroup.Column<T>(0)).Throws<InvalidOperationException>();
            await Assert.That(() => rowGroup.Column<T?>(0)).Throws<InvalidOperationException>();
            await Assert.That(() => rowGroup.NestedColumn<T>(0))
                .Throws<InvalidOperationException>();
            return;
        }

        var values = new List<T>();
        foreach (var buffer in rowGroup.Column<T>(0))
            values.AddRange(buffer.Values);
        await Assert.That(values).IsEquivalentTo(expected);
    }
}

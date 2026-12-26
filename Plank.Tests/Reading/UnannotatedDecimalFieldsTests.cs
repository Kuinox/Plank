using System.Buffers.Binary;
using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Reading.Physical;
using Plank.Schema;

namespace Plank.Tests.Reading;

// SchemaElement.precision and scale only describe a DECIMAL annotation (logicalType or converted_type); on their own
// they do not make a column a decimal. Arrow and parquet-java ignore them.
internal sealed class UnannotatedDecimalFieldsTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void PrecisionAndScaleWithoutAnnotationAreIgnored(bool scaleFirst)
    {
        var file = CreateFile(convertedType: null, scaleFirst);
        using (var physical = new ParquetFileReader())
        {
            physical.Reset(new MemoryStream(file, writable: false));
            var kind = physical.Metadata.ColumnSchema(0).LogicalType.Kind;
            if (kind != LogicalTypeKind.None)
                throw new InvalidOperationException($"Expected no logical type, got {kind}.");
        }
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(file, writable: false));
        var logicalType = reader.Schema.LeafColumns[0].LogicalType;
        if (logicalType is not null)
            throw new InvalidOperationException($"Expected no logical type, got {logicalType}.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void ConvertedDecimalKeepsPrecisionAndScale(bool scaleFirst)
    {
        var file = CreateFile(convertedType: 5, scaleFirst);
        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(file, writable: false));
        if (reader.Schema.LeafColumns[0].LogicalType is not LogicalType.Decimal { Precision: 9, Scale: 2 } decimalType)
            throw new InvalidOperationException(
                $"Expected Decimal(9, 2), got {reader.Schema.LeafColumns[0].LogicalType}.");
        _ = decimalType;
    }

    // A file without row groups whose only column is a required INT32 "c" with scale 2 and precision 9.
    static byte[] CreateFile(int? convertedType, bool scaleFirst)
    {
        var leaf = new List<byte> { 0x15, 0x02, 0x25, 0x00, 0x18, 0x01, 0x63 }; // type INT32, REQUIRED, name "c"
        if (convertedType is { } converted)
            leaf.AddRange([0x25, checked((byte)(converted * 2))]); // field 6 converted_type
        // Explicit field ids (type byte 0x05 = i32, then the zigzag id) keep the order free of delta rules.
        byte[] scale = [0x05, 0x0e, 0x04]; // field 7 scale = 2
        byte[] precision = [0x05, 0x10, 0x12]; // field 8 precision = 9
        leaf.AddRange(scaleFirst ? [.. scale, .. precision] : [.. precision, .. scale]);
        leaf.Add(0x00);

        var footer = new List<byte> { 0x15, 0x02 }; // version 1
        footer.AddRange([0x19, 0x2c, 0x48, 0x06, .. "schema"u8, 0x15, 0x02, 0x00]); // schema: root with one child
        footer.AddRange(leaf);
        footer.AddRange([0x16, 0x00, 0x19, 0x0c, 0x00]); // num_rows 0, no row groups
        var file = new byte[4 + footer.Count + 8];
        "PAR1"u8.CopyTo(file);
        footer.CopyTo(file, 4);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4 + footer.Count), footer.Count);
        "PAR1"u8.CopyTo(file.AsSpan(file.Length - 4));
        return file;
    }
}

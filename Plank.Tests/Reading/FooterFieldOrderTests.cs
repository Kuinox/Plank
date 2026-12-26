using System.Buffers.Binary;
using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Schema;

namespace Plank.Tests.Reading;

// The Thrift compact protocol lets the fields of a struct come in any order.
internal sealed class FooterFieldOrderTests
{
    static readonly int[] Values = [100, 250, -375];

    // The argument is the path of field ids leading to the structs whose fields are reversed.
    [Test]
    [Arguments("FileMetaData", "")]
    [Arguments("SchemaElement", "/2")]
    [Arguments("RowGroup", "/4")]
    [Arguments("ColumnChunk", "/4/1")]
    [Arguments("ColumnMetaData", "/4/1/3")]
    [Arguments("every struct", null)]
    public void ReadsReversedFields(string name, string? path)
    {
        var schema = new ParquetSchema([
            ColumnDefinition.RequiredLeaf("d", ParquetPhysicalType.Int32, logicalType: new LogicalType.Decimal(5, 2)),
            ColumnDefinition.RequiredLeaf("e", ParquetPhysicalType.Int32)
        ]);
        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream))
        {
            for (var i = 0; i < 2; i++)
            {
                var rowGroup = writer.StartRowGroup();
                foreach (var leaf in schema.LeafColumns)
                {
                    var column = writer.CreateSerializedColumn<int>(leaf);
                    column.Serialize(Values);
                    rowGroup.Write(column);
                }
            }
            writer.CloseFile();
        }

        using var reader = new ParquetReader();
        reader.Reset(new MemoryStream(ReverseFooterFields(stream.ToArray(), path), writable: false));
        if (reader.Schema.LeafColumns[0].LogicalType is not LogicalType.Decimal { Precision: 5, Scale: 2 })
            throw new InvalidOperationException(
                $"{name}: expected Decimal(5, 2), got {reader.Schema.LeafColumns[0].LogicalType}.");
        if (reader.RowGroups.Count != 2)
            throw new InvalidOperationException($"{name}: expected 2 row groups, got {reader.RowGroups.Count}.");
        foreach (var rowGroup in reader.RowGroups)
            foreach (var leaf in reader.Schema.LeafColumns)
            {
                var values = new List<int>();
                foreach (var buffer in rowGroup.Column<int>(leaf))
                    values.AddRange(buffer.Values);
                if (!values.SequenceEqual(Values))
                    throw new InvalidOperationException($"{name}: '{leaf.Path}' read {string.Join(", ", values)}.");
            }
    }

    static byte[] ReverseFooterFields(byte[] file, string? path)
    {
        var length = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(file.Length - 8));
        var start = file.Length - 8 - length;
        var footer = file.AsSpan(start, length);
        var reader = new CompactProtocolReader(footer);
        reader.BeginRootStruct();
        var reordered = CopyStruct(ref reader, footer, "", path);
        var trailer = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(trailer, reordered.Length);
        return [.. file.AsSpan(0, start), .. reordered, .. trailer, .. "PAR1"u8];
    }

    // Copies a struct whose start has already been read, with explicit field ids so that any order can be written.
    static byte[] CopyStruct(ref CompactProtocolReader reader, ReadOnlySpan<byte> source, string path, string? reversed)
    {
        var fields = new List<byte[]>();
        while (reader.TryReadFieldHeader(out var id, out var type, out var inlineBool))
        {
            var fieldPath = $"{path}/{id}";
            var valueStart = reader.Offset;
            byte[] value;
            if (type == CompactProtocolType.Struct)
            {
                reader.BeginStruct(type);
                value = CopyStruct(ref reader, source, fieldPath, reversed);
            }
            else if (type == CompactProtocolType.List && source[valueStart] % 16 == (int)CompactProtocolType.Struct)
            {
                var (count, elementType) = reader.ReadListHeader(type);
                var list = new List<byte>(source[valueStart..reader.Offset].ToArray());
                for (var i = 0U; i < count; i++)
                {
                    reader.BeginStruct(elementType);
                    list.AddRange(CopyStruct(ref reader, source, fieldPath, reversed));
                }
                value = [.. list];
            }
            else
            {
                reader.Skip(type, inlineBool);
                value = source[valueStart..reader.Offset].ToArray();
            }
            fields.Add([(byte)type, checked((byte)(id * 2)), .. value]);
        }
        if (reversed is null || path == reversed)
            fields.Reverse();
        return [.. fields.SelectMany(static field => field), 0];
    }
}

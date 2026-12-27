using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Numerics;
using System.Text;
using Plank.Reading;
using Plank.Reading.Internal;
using Plank.Reading.Logical.Internal;
using Plank.Reading.Physical;
using Plank.Schema;
using TextEncoding = System.Text.Encoding;

namespace Plank.Writing.Thrift;

static class ParquetMetadataThriftWriter
{
    static readonly TextEncoding _utf8 = new UTF8Encoding(false, true);

    internal static void WriteDataPageHeaderV2(ref BufferWriter destination, uint rowCount, uint valueCount, uint nullCount,
        uint repetitionLevelsByteLength, uint definitionLevelsByteLength, EncodingKind encoding, int uncompressedPageSize,
        int compressedPageSize, bool isCompressed, in ColumnStatistics statistics, uint? crc,
        Column? column = null)
    {
        var writer = new CompactWriter(ref destination);
        var previous = writer.BeginStruct();
        writer.WriteFieldI32(1, (int)PageType.DataPageV2);
        writer.WriteFieldI32(2, uncompressedPageSize);
        writer.WriteFieldI32(3, compressedPageSize);
        if (crc.HasValue)
            writer.WriteFieldI32(4, unchecked((int)crc.Value));
        writer.WriteFieldHeader(8, CompactType.Struct);

        var previousData = writer.BeginStruct();
        writer.WriteFieldI32(1, checked((int)valueCount));
        writer.WriteFieldI32(2, checked((int)nullCount));
        writer.WriteFieldI32(3, checked((int)rowCount));
        writer.WriteFieldI32(4, GetEncoding(encoding));
        writer.WriteFieldI32(5, checked((int)definitionLevelsByteLength));
        writer.WriteFieldI32(6, checked((int)repetitionLevelsByteLength));
        writer.WriteFieldBool(7, isCompressed);
        WriteStatistics(ref writer, 8, statistics, column);
        writer.EndStruct(previousData);

        writer.EndStruct(previous);
    }

    internal static void WriteDataPageHeaderV1(ref BufferWriter destination, uint valueCount, EncodingKind encoding,
        int uncompressedPageSize, int compressedPageSize, in ColumnStatistics statistics, uint? crc,
        Column? column = null)
    {
        var writer = new CompactWriter(ref destination);
        var previous = writer.BeginStruct();
        writer.WriteFieldI32(1, (int)PageType.DataPage);
        writer.WriteFieldI32(2, uncompressedPageSize);
        writer.WriteFieldI32(3, compressedPageSize);
        if (crc.HasValue)
            writer.WriteFieldI32(4, unchecked((int)crc.Value));
        writer.WriteFieldHeader(5, CompactType.Struct);

        var previousData = writer.BeginStruct();
        writer.WriteFieldI32(1, checked((int)valueCount));
        writer.WriteFieldI32(2, GetEncoding(encoding));
        writer.WriteFieldI32(3, GetEncoding(EncodingKind.Rle));
        writer.WriteFieldI32(4, GetEncoding(EncodingKind.Rle));
        WriteStatistics(ref writer, 5, statistics, column);
        writer.EndStruct(previousData);

        writer.EndStruct(previous);
    }

    internal static void WriteDictionaryPageHeader(ref BufferWriter destination, uint valueCount, int uncompressedPageSize,
        int compressedPageSize, uint? crc)
    {
        var writer = new CompactWriter(ref destination);
        var previous = writer.BeginStruct();
        writer.WriteFieldI32(1, (int)PageType.DictionaryPage);
        writer.WriteFieldI32(2, uncompressedPageSize);
        writer.WriteFieldI32(3, compressedPageSize);
        if (crc.HasValue)
            writer.WriteFieldI32(4, unchecked((int)crc.Value));
        writer.WriteFieldHeader(7, CompactType.Struct);

        var previousDictionary = writer.BeginStruct();
        writer.WriteFieldI32(1, checked((int)valueCount));
        writer.WriteFieldI32(2, GetEncoding(EncodingKind.Plain));
        writer.EndStruct(previousDictionary);

        writer.EndStruct(previous);
    }

    internal static void WriteColumnIndex(ref BufferWriter destination, ReadOnlySpan<ColumnStatistics> statistics,
        ReadOnlySpan<bool> nullPages, bool truncateBinary = false, bool utf8 = false)
    {
        if (statistics.Length != nullPages.Length)
            throw new ArgumentException("Statistics and null-page flags must have the same length.", nameof(nullPages));

        var writer = new CompactWriter(ref destination);
        var previous = writer.BeginStruct();
        writer.WriteFieldHeader(1, CompactType.List);
        writer.WriteListHeader(statistics.Length, CompactType.BooleanTrue);
        for (var i = 0; i < statistics.Length; i++)
            writer.WriteBool(nullPages[i]);

        writer.WriteFieldHeader(2, CompactType.List);
        writer.WriteListHeader(statistics.Length, CompactType.Binary);
        for (var i = 0; i < statistics.Length; i++)
            WriteStatisticsBinaryValue(ref writer, statistics[i], writeMax: false, truncateBinary, utf8);

        writer.WriteFieldHeader(3, CompactType.List);
        writer.WriteListHeader(statistics.Length, CompactType.Binary);
        for (var i = 0; i < statistics.Length; i++)
            WriteStatisticsBinaryValue(ref writer, statistics[i], writeMax: true, truncateBinary, utf8);

        writer.WriteFieldI32(4, (int)BoundaryOrder.Unordered);
        writer.WriteFieldHeader(5, CompactType.List);
        writer.WriteListHeader(statistics.Length, CompactType.I64);
        for (var i = 0; i < statistics.Length; i++)
            writer.WriteI64(statistics[i].NullCount);

        writer.EndStruct(previous);
    }

    internal static void WriteOffsetIndex(ref BufferWriter destination, ReadOnlySpan<PageLocation> locations)
    {
        var writer = new CompactWriter(ref destination);
        var previous = writer.BeginStruct();
        writer.WriteFieldHeader(1, CompactType.List);
        writer.WriteListHeader(locations.Length, CompactType.Struct);
        for (var i = 0; i < locations.Length; i++)
        {
            var previousLocation = writer.BeginStruct();
            writer.WriteFieldI64(1, locations[i].Offset);
            writer.WriteFieldI32(2, checked((int)locations[i].CompressedPageSize));
            writer.WriteFieldI64(3, locations[i].FirstRowIndex);
            writer.EndStruct(previousLocation);
        }
        writer.EndStruct(previous);
    }

    internal static void RelocateOffsetIndex(ref BufferWriter destination, ReadOnlySpan<byte> source,
        long relocation, IParquetBufferPool pool)
    {
        ParquetBuffer entries = default;
        try
        {
            var capacity = 0;
            var count = -1;
            PageMetadataReader.ParseOffsetIndex(source, pool, ref entries, ref capacity, ref count);
            var locations = PageMetadataReader.Entries(entries, count);
            var writer = new CompactWriter(ref destination);
            var previous = writer.BeginStruct();
            writer.WriteFieldHeader(1, CompactType.List);
            writer.WriteListHeader(count, CompactType.Struct);
            foreach (ref readonly var location in locations)
            {
                var offset = checked((long)location.Offset + relocation);
                var previousLocation = writer.BeginStruct();
                writer.WriteFieldI64(1, offset);
                writer.WriteFieldI32(2, (int)location.CompressedSize);
                writer.WriteFieldI64(3, (long)location.FirstRowIndex);
                writer.EndStruct(previousLocation);
            }
            writer.EndStruct(previous);
        }
        finally
        {
            entries.Dispose();
        }
    }

    internal static void WriteBloomFilterHeader(ref BufferWriter destination, int bitsetByteLength)
    {
        var writer = new CompactWriter(ref destination);
        var previous = writer.BeginStruct();
        writer.WriteFieldI32(1, bitsetByteLength);

        writer.WriteFieldHeader(2, CompactType.Struct);
        var previousAlgorithm = writer.BeginStruct();
        writer.WriteFieldHeader(1, CompactType.Struct);
        var previousSplitBlock = writer.BeginStruct();
        writer.EndStruct(previousSplitBlock);
        writer.EndStruct(previousAlgorithm);

        writer.WriteFieldHeader(3, CompactType.Struct);
        var previousHash = writer.BeginStruct();
        writer.WriteFieldHeader(1, CompactType.Struct);
        var previousXxHash = writer.BeginStruct();
        writer.EndStruct(previousXxHash);
        writer.EndStruct(previousHash);

        writer.WriteFieldHeader(4, CompactType.Struct);
        var previousCompression = writer.BeginStruct();
        writer.WriteFieldHeader(1, CompactType.Struct);
        var previousUncompressed = writer.BeginStruct();
        writer.EndStruct(previousUncompressed);
        writer.EndStruct(previousCompression);
        writer.EndStruct(previous);
    }

    internal static void WriteFileMetaData(ref BufferWriter destination, ParquetSchema schema,
        ParquetFileVersion fileVersion, int rowGroupCount, long totalRowCount, ref BufferWriter serializedRowGroups,
        string? createdBy,
        ReadOnlySpan<ParquetKeyValueMetadata> keyValueMetadata, ReadOnlySpan<bool> int96TimestampOrders)
    {
        var writer = new CompactWriter(ref destination);
        var previous = writer.BeginStruct();
        writer.WriteFieldI32(1, (int)fileVersion);
        WriteSchema(ref writer, schema);
        writer.WriteFieldI64(3, totalRowCount);
        writer.WriteFieldHeader(4, CompactType.List);
        writer.WriteListHeader(rowGroupCount, CompactType.Struct);
        writer.WriteRaw(ref serializedRowGroups);
        WriteKeyValueMetadata(ref writer, keyValueMetadata);
        if (createdBy is not null)
            writer.WriteFieldBinary(6, createdBy);
        WriteColumnOrders(ref writer, schema.Columns.Length, int96TimestampOrders);
        writer.EndStruct(previous);
    }

    static void WriteKeyValueMetadata(ref CompactWriter writer,
        ReadOnlySpan<ParquetKeyValueMetadata> keyValueMetadata)
    {
        if (keyValueMetadata.IsEmpty)
            return;

        writer.WriteFieldHeader(5, CompactType.List);
        writer.WriteListHeader(keyValueMetadata.Length, CompactType.Struct);
        for (var i = 0; i < keyValueMetadata.Length; i++)
        {
            var entry = keyValueMetadata[i];
            var previous = writer.BeginStruct();
            writer.WriteFieldBinary(1, entry.Key);
            if (entry.Value is not null)
                writer.WriteFieldBinary(2, entry.Value);
            writer.EndStruct(previous);
        }
    }

    static void WriteColumnOrders(ref CompactWriter writer, int columnCount, ReadOnlySpan<bool> int96TimestampOrders)
    {
        writer.WriteFieldHeader(7, CompactType.List);
        writer.WriteListHeader(columnCount, CompactType.Struct);
        for (var i = 0; i < columnCount; i++)
        {
            var previousOrder = writer.BeginStruct();
            var chronological = !int96TimestampOrders.IsEmpty && int96TimestampOrders[i];
            writer.WriteFieldHeader(chronological ? 3 : 1, CompactType.Struct);
            var previousTypeOrder = writer.BeginStruct();
            writer.EndStruct(previousTypeOrder);
            writer.EndStruct(previousOrder);
        }
    }

    internal static void WriteRowGroup(ref BufferWriter destination, ReadOnlySpan<Column> columns,
        ReadOnlySpan<ImmutableArray<string>> columnPaths, ReadOnlySpan<ColumnChunkMetadata> metadata,
        ReadOnlySpan<ParquetSortingColumn> sortingColumns, uint rowCount)
    {
        var writer = new CompactWriter(ref destination);
        var previous = writer.BeginStruct();
        writer.WriteFieldHeader(1, CompactType.List);
        writer.WriteListHeader(columns.Length, CompactType.Struct);

        long totalUncompressedSize = 0;
        long totalCompressedSize = 0;
        for (var i = 0; i < columns.Length; i++)
        {
            ref readonly var chunk = ref metadata[i];
            var path = columnPaths[i].AsSpan();
            WriteColumnChunk(ref writer, columns[i], path, chunk);
            totalUncompressedSize = checked(totalUncompressedSize + chunk.TotalUncompressedSize);
            totalCompressedSize = checked(totalCompressedSize + chunk.TotalCompressedSize);
        }

        WriteRowGroupFields(ref writer, totalUncompressedSize, rowCount, sortingColumns,
            columns.IsEmpty ? null : GetColumnChunkStartOffset(metadata[0]), totalCompressedSize);
        writer.EndStruct(previous);
    }

    static void WriteSortingColumns(ref CompactWriter writer, ReadOnlySpan<ParquetSortingColumn> sortingColumns)
    {
        writer.WriteFieldHeader(4, CompactType.List);
        writer.WriteListHeader(sortingColumns.Length, CompactType.Struct);
        for (var i = 0; i < sortingColumns.Length; i++)
        {
            ref readonly var sortingColumn = ref sortingColumns[i];
            var previous = writer.BeginStruct();
            writer.WriteFieldI32(1, sortingColumn.ColumnOrdinal);
            writer.WriteFieldBool(2, sortingColumn.Descending);
            writer.WriteFieldBool(3, sortingColumn.NullsFirst);
            writer.EndStruct(previous);
        }
    }

    internal static void WriteImportedRowGroup(ref BufferWriter destination, ReadOnlySpan<Column> columns,
        ReadOnlySpan<ImmutableArray<string>> columnPaths, ReadOnlySpan<ColumnChunkMetadata> relocatedMetadata,
        ParquetFileMetadata sourceMetadata, int sourceRowGroupOrdinal, ulong rowCount, bool[]? undefinedOrders)
    {
        var writer = new CompactWriter(ref destination);
        var previous = writer.BeginStruct();
        writer.WriteFieldHeader(1, CompactType.List);
        writer.WriteListHeader(columns.Length, CompactType.Struct);

        long totalUncompressedSize = 0;
        long totalCompressedSize = 0;
        for (var i = 0; i < columns.Length; i++)
        {
            ref readonly var relocated = ref relocatedMetadata[i];
            var source = sourceMetadata.ColumnChunk(sourceRowGroupOrdinal, i);
            var path = columnPaths[i].AsSpan();
            WriteImportedColumnChunk(ref writer, columns[i], path, relocated, source, sourceMetadata.FooterBytes,
                writeBounds: columns[i].PhysicalType != ParquetPhysicalType.Int96 && undefinedOrders?[i] != true);
            totalUncompressedSize = checked(totalUncompressedSize + relocated.TotalUncompressedSize);
            totalCompressedSize = checked(totalCompressedSize + relocated.TotalCompressedSize);
        }

        var signedRowCount = checked((long)rowCount);
        var sortingColumns = sourceMetadata.RowGroupSortingColumns(sourceRowGroupOrdinal);
        WriteRowGroupFields(ref writer, totalUncompressedSize, signedRowCount, sortingColumns,
            columns.IsEmpty ? null : GetColumnChunkStartOffset(relocatedMetadata[0]), totalCompressedSize);
        writer.EndStruct(previous);
    }

    static void WriteRowGroupFields(ref CompactWriter writer, long totalUncompressedSize, long rowCount,
        ReadOnlySpan<ParquetSortingColumn> sortingColumns, long? rowGroupOffset, long totalCompressedSize)
    {
        writer.WriteFieldI64(2, totalUncompressedSize);
        writer.WriteFieldI64(3, rowCount);
        if (!sortingColumns.IsEmpty)
            WriteSortingColumns(ref writer, sortingColumns);
        if (rowGroupOffset is { } offset)
            writer.WriteFieldI64(5, offset);
        writer.WriteFieldI64(6, totalCompressedSize);
    }

    static void WriteSchema(ref CompactWriter writer, ParquetSchema schema)
    {
        ImmutableArray<ColumnDefinition> definitions = schema.Definitions.IsDefault ? [] : schema.Definitions;
        writer.WriteFieldHeader(2, CompactType.List);
        writer.WriteListHeader(checked(CountSchemaNodes(definitions.AsSpan()) + 1), CompactType.Struct);

        var previousRoot = writer.BeginStruct();
        writer.WriteFieldBinary(4, "schema");
        writer.WriteFieldI32(5, definitions.Length);
        writer.EndStruct(previousRoot);

        for (var i = 0; i < definitions.Length; i++)
            WriteSchemaNode(ref writer, definitions[i]);
    }

    static int CountSchemaNodes(ReadOnlySpan<ColumnDefinition> definitions)
    {
        var count = 0;
        for (var i = 0; i < definitions.Length; i++)
            count = checked(count + CountSchemaNodes(definitions[i]));

        return count;
    }

    static int CountSchemaNodes(ColumnDefinition node)
        => node.Kind switch
        {
            NodeKind.Leaf => 1,
            NodeKind.Group => checked(1 + CountSchemaNodes(node.Children.AsSpan())),
            NodeKind.List => checked(2 + CountSchemaNodes(GetListElement(node))),
            NodeKind.Map => CountMapSchemaNodes(node),
            _ => throw new NotSupportedException($"Node kind '{node.Kind}' is not supported.")
        };

    static int CountMapSchemaNodes(ColumnDefinition node)
    {
        var count = checked(2 + CountSchemaNodes(GetMapKey(node)));
        return GetMapValue(node) is { } value
            ? checked(count + CountSchemaNodes(value))
            : count;
    }

    static void WriteSchemaNode(ref CompactWriter writer, ColumnDefinition node, string? nameOverride = null)
    {
        switch (node.Kind)
        {
            case NodeKind.Leaf:
                WriteLeafSchemaNode(ref writer, nameOverride ?? node.Name, node);
                return;
            case NodeKind.Group:
                WriteGroupSchemaNode(ref writer, nameOverride ?? node.Name, node);
                return;
            case NodeKind.List:
                WriteListSchemaNode(ref writer, nameOverride ?? node.Name, node);
                return;
            case NodeKind.Map:
                WriteMapSchemaNode(ref writer, nameOverride ?? node.Name, node);
                return;
            default:
                throw new NotSupportedException($"Node kind '{node.Kind}' is not supported.");
        }
    }

    static void WriteLeafSchemaNode(ref CompactWriter writer, string name, ColumnDefinition node)
    {
        if (node.PhysicalType is not { } physicalType)
            throw new InvalidOperationException($"LEAF node '{node.Name}' must define a physical type.");

        var previous = writer.BeginStruct();
        writer.WriteFieldI32(1, GetPhysicalType(physicalType));
        var options = node.Options ?? ColumnOptions.Default;
        if (physicalType == ParquetPhysicalType.FixedLenByteArray)
            writer.WriteFieldI32(2, checked((int)options.TypeLength));
        writer.WriteFieldI32(3, GetRepetition(node.Repetition));
        writer.WriteFieldBinary(4, name);
        if (node.LogicalType is not null)
            WriteLogicalType(ref writer, node.LogicalType, node.FieldId, node.PhysicalType);
        else
            WriteSchemaFieldId(ref writer, node.FieldId);
        writer.EndStruct(previous);
    }

    static void WriteGroupSchemaNode(ref CompactWriter writer, string name, ColumnDefinition node)
    {
        var previous = writer.BeginStruct();
        writer.WriteFieldI32(3, GetRepetition(node.Repetition));
        writer.WriteFieldBinary(4, name);
        writer.WriteFieldI32(5, node.Children.Length);
        if (node.LogicalType is not null)
            WriteLogicalType(ref writer, node.LogicalType, node.FieldId, node.PhysicalType);
        else
            WriteSchemaFieldId(ref writer, node.FieldId);
        writer.EndStruct(previous);

        for (var i = 0; i < node.Children.Length; i++)
            WriteSchemaNode(ref writer, node.Children[i]);
    }

    static void WriteListSchemaNode(ref CompactWriter writer, string name, ColumnDefinition node)
    {
        var element = GetListElement(node);

        var listGroup = writer.BeginStruct();
        writer.WriteFieldI32(3, GetRepetition(node.Repetition));
        writer.WriteFieldBinary(4, name);
        writer.WriteFieldI32(5, 1);
        writer.WriteFieldI32(6, (int)ConvertedType.List);
        if (node.FieldId is { } fieldId)
            writer.WriteFieldI32(9, fieldId);
        writer.WriteFieldHeader(10, CompactType.Struct);
        var previousLogicalType = writer.BeginStruct();
        writer.WriteFieldHeader(3, CompactType.Struct);
        var previousListType = writer.BeginStruct();
        writer.EndStruct(previousListType);
        writer.EndStruct(previousLogicalType);
        writer.EndStruct(listGroup);

        var repeatedList = writer.BeginStruct();
        writer.WriteFieldI32(3, GetRepetition(ParquetRepetition.Repeated));
        writer.WriteFieldBinary(4, "list");
        writer.WriteFieldI32(5, 1);
        writer.EndStruct(repeatedList);

        WriteSchemaNode(ref writer, element, "element");
    }

    static ColumnDefinition GetListElement(ColumnDefinition node)
    {
        if (node.Children.Length == 1)
            return node.Children[0];

        throw new InvalidOperationException($"LIST node '{node.Name}' must contain exactly one child element.");
    }

    static void WriteMapSchemaNode(ref CompactWriter writer, string name, ColumnDefinition node)
    {
        var key = GetMapKey(node);
        var value = GetMapValue(node);

        var mapGroup = writer.BeginStruct();
        writer.WriteFieldI32(3, GetRepetition(node.Repetition));
        writer.WriteFieldBinary(4, name);
        writer.WriteFieldI32(5, 1);
        writer.WriteFieldI32(6, (int)ConvertedType.Map);
        if (node.FieldId is { } fieldId)
            writer.WriteFieldI32(9, fieldId);
        writer.WriteFieldHeader(10, CompactType.Struct);
        var previousLogicalType = writer.BeginStruct();
        writer.WriteFieldHeader(2, CompactType.Struct);
        var previousMapType = writer.BeginStruct();
        writer.EndStruct(previousMapType);
        writer.EndStruct(previousLogicalType);
        writer.EndStruct(mapGroup);

        var keyValue = writer.BeginStruct();
        writer.WriteFieldI32(3, GetRepetition(ParquetRepetition.Repeated));
        writer.WriteFieldBinary(4, "key_value");
        writer.WriteFieldI32(5, value is null ? 1 : 2);
        writer.EndStruct(keyValue);

        WriteSchemaNode(ref writer, ForceRepetition(key, ParquetRepetition.Required), "key");
        if (value is not null)
            WriteSchemaNode(ref writer, value, "value");
    }

    static ColumnDefinition GetMapKey(ColumnDefinition node)
    {
        if (node.Children.Length is 1 or 2)
            return node.Children[0];

        throw new InvalidOperationException($"MAP node '{node.Name}' must contain a key and optional value.");
    }

    static ColumnDefinition? GetMapValue(ColumnDefinition node)
    {
        if (node.Children.Length == 1)
            return null;
        if (node.Children.Length == 2)
            return node.Children[1];

        throw new InvalidOperationException($"MAP node '{node.Name}' must contain a key and optional value.");
    }

    static ColumnDefinition ForceRepetition(ColumnDefinition node, ParquetRepetition repetition)
        => node with { Repetition = repetition };

    static void WriteLogicalType(ref CompactWriter writer, LogicalType logicalType, int? fieldId, ParquetPhysicalType? physicalType)
    {
        switch (logicalType)
        {
            case LogicalType.Date:
                writer.WriteFieldI32(6, (int)ConvertedType.Date);
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteEmptyLogicalType(ref writer, 6);
                return;
            case LogicalType.Time time:
                if (time.Unit == TimeUnit.Millis)
                    writer.WriteFieldI32(6, (int)ConvertedType.TimeMillis);
                else if (time.Unit == TimeUnit.Micros)
                    writer.WriteFieldI32(6, (int)ConvertedType.TimeMicros);
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteTemporalLogicalType(ref writer, 7, time.IsAdjustedToUtc, time.Unit);
                return;
            case LogicalType.Timestamp timestamp:
                if (physicalType == ParquetPhysicalType.Int64 && timestamp.Unit == TimeUnit.Millis)
                    writer.WriteFieldI32(6, (int)ConvertedType.TimestampMillis);
                else if (physicalType == ParquetPhysicalType.Int64 && timestamp.Unit == TimeUnit.Micros)
                    writer.WriteFieldI32(6, (int)ConvertedType.TimestampMicros);
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteTemporalLogicalType(ref writer, 8, timestamp.IsAdjustedToUtc, timestamp.Unit);
                return;
            case LogicalType.Int integer:
                writer.WriteFieldI32(6, GetConvertedType(integer));
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteIntegerLogicalType(ref writer, integer.BitWidth, integer.IsSigned);
                return;
            case LogicalType.String:
                writer.WriteFieldI32(6, (int)ConvertedType.Utf8);
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteEmptyLogicalType(ref writer, 1);
                return;
            case LogicalType.Json:
                writer.WriteFieldI32(6, (int)ConvertedType.Json);
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteEmptyLogicalType(ref writer, 12);
                return;
            case LogicalType.Bson:
                writer.WriteFieldI32(6, (int)ConvertedType.Bson);
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteEmptyLogicalType(ref writer, 13);
                return;
            case LogicalType.Enum:
                writer.WriteFieldI32(6, (int)ConvertedType.Enum);
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteEmptyLogicalType(ref writer, 4);
                return;
            case LogicalType.Uuid:
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteEmptyLogicalType(ref writer, 14);
                return;
            case LogicalType.Float16:
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteEmptyLogicalType(ref writer, 15);
                return;
            case LogicalType.Interval:
                writer.WriteFieldI32(6, (int)ConvertedType.Interval);
                WriteSchemaFieldId(ref writer, fieldId);
                return;
            case LogicalType.Unknown:
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteEmptyLogicalType(ref writer, 11);
                return;
            case LogicalType.Variant variant:
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteVariantLogicalType(ref writer, variant.SpecificationVersion);
                return;
            case LogicalType.Geometry geometry:
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteGeometryLogicalType(ref writer, geometry.Crs);
                return;
            case LogicalType.Geography geography:
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteGeographyLogicalType(ref writer, geography.Crs, geography.Algorithm);
                return;
            case LogicalType.Decimal decimalType:
                writer.WriteFieldI32(6, (int)ConvertedType.Decimal);
                writer.WriteFieldI32(7, decimalType.Scale);
                writer.WriteFieldI32(8, decimalType.Precision);
                WriteSchemaFieldId(ref writer, fieldId);
                writer.WriteFieldHeader(10, CompactType.Struct);
                WriteDecimalLogicalType(ref writer, decimalType.Scale, decimalType.Precision);
                return;
            default:
                throw new NotSupportedException($"Logical type '{logicalType.GetType()}' is not supported.");
        }
    }

    static void WriteSchemaFieldId(ref CompactWriter writer, int? fieldId)
    {
        if (fieldId is { } value)
            writer.WriteFieldI32(9, value);
    }

    static void WriteTemporalLogicalType(ref CompactWriter writer, int fieldId, bool isAdjustedToUtc, TimeUnit unit)
    {
        var previous = writer.BeginStruct();
        writer.WriteFieldHeader(fieldId, CompactType.Struct);
        var previousValue = writer.BeginStruct();
        writer.WriteFieldBool(1, isAdjustedToUtc);
        writer.WriteFieldHeader(2, CompactType.Struct);
        WriteTimeUnit(ref writer, unit);
        writer.EndStruct(previousValue);
        writer.EndStruct(previous);
    }

    static void WriteEmptyLogicalType(ref CompactWriter writer, int fieldId)
    {
        var previous = writer.BeginStruct();
        writer.WriteFieldHeader(fieldId, CompactType.Struct);
        var previousValue = writer.BeginStruct();
        writer.EndStruct(previousValue);
        writer.EndStruct(previous);
    }

    static void WriteVariantLogicalType(ref CompactWriter writer, sbyte? specificationVersion)
    {
        var previous = writer.BeginStruct();
        writer.WriteFieldHeader(16, CompactType.Struct);
        var previousVariant = writer.BeginStruct();
        if (specificationVersion.HasValue)
            writer.WriteFieldByte(1, unchecked((byte)specificationVersion.Value));
        writer.EndStruct(previousVariant);
        writer.EndStruct(previous);
    }

    static void WriteGeometryLogicalType(ref CompactWriter writer, string? crs)
    {
        var previous = writer.BeginStruct();
        writer.WriteFieldHeader(17, CompactType.Struct);
        var previousGeometry = writer.BeginStruct();
        if (crs is not null)
            writer.WriteFieldBinary(1, crs);
        writer.EndStruct(previousGeometry);
        writer.EndStruct(previous);
    }

    static void WriteGeographyLogicalType(ref CompactWriter writer, string? crs,
        EdgeInterpolationAlgorithm? algorithm)
    {
        var previous = writer.BeginStruct();
        writer.WriteFieldHeader(18, CompactType.Struct);
        var previousGeography = writer.BeginStruct();
        if (crs is not null)
            writer.WriteFieldBinary(1, crs);
        if (algorithm.HasValue)
            writer.WriteFieldI32(2, (int)algorithm.Value);
        writer.EndStruct(previousGeography);
        writer.EndStruct(previous);
    }

    static void WriteDecimalLogicalType(ref CompactWriter writer, int scale, int precision)
    {
        var previous = writer.BeginStruct();
        writer.WriteFieldHeader(5, CompactType.Struct);
        var previousDecimal = writer.BeginStruct();
        writer.WriteFieldI32(1, scale);
        writer.WriteFieldI32(2, precision);
        writer.EndStruct(previousDecimal);
        writer.EndStruct(previous);
    }

    static void WriteIntegerLogicalType(ref CompactWriter writer, byte bitWidth, bool isSigned)
    {
        var previous = writer.BeginStruct();
        writer.WriteFieldHeader(10, CompactType.Struct);
        var previousInteger = writer.BeginStruct();
        writer.WriteFieldByte(1, bitWidth);
        writer.WriteFieldBool(2, isSigned);
        writer.EndStruct(previousInteger);
        writer.EndStruct(previous);
    }

    static void WriteTimeUnit(ref CompactWriter writer, TimeUnit unit)
    {
        var previous = writer.BeginStruct();
        switch (unit)
        {
            case TimeUnit.Millis:
                writer.WriteFieldHeader(1, CompactType.Struct);
                break;
            case TimeUnit.Micros:
                writer.WriteFieldHeader(2, CompactType.Struct);
                break;
            case TimeUnit.Nanos:
                writer.WriteFieldHeader(3, CompactType.Struct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(unit), unit, "Time unit must be a defined TimeUnit value.");
        }
        var previousUnit = writer.BeginStruct();
        writer.EndStruct(previousUnit);
        writer.EndStruct(previous);
    }

    static void WriteColumnChunk(ref CompactWriter writer, Column column, ReadOnlySpan<string> path,
        in ColumnChunkMetadata metadata)
    {
        var previousChunk = writer.BeginStruct();
        writer.WriteFieldI64(2, 0);
        writer.WriteFieldHeader(3, CompactType.Struct);

        var previousMetadata = writer.BeginStruct();
        writer.WriteFieldI32(1, GetPhysicalType(column.PhysicalType));
        WriteEncodings(ref writer, metadata.Encodings);
        WritePath(ref writer, path);
        writer.WriteFieldI32(4, GetCompression(metadata.Compression));
        writer.WriteFieldI64(5, metadata.ValueCount);
        writer.WriteFieldI64(6, metadata.TotalUncompressedSize);
        writer.WriteFieldI64(7, metadata.TotalCompressedSize);
        writer.WriteFieldI64(9, metadata.DataPageOffset);
        if (metadata.HasDictionaryPage)
            writer.WriteFieldI64(11, metadata.DictionaryPageOffset);
        WriteStatistics(ref writer, 12, metadata.Statistics, column);
        if (metadata.BloomFilterLength > 0)
        {
            writer.WriteFieldI64(14, metadata.BloomFilterOffset);
            writer.WriteFieldI32(15, checked((int)metadata.BloomFilterLength));
        }
        writer.EndStruct(previousMetadata);

        if (metadata.OffsetIndexLength > 0)
        {
            writer.WriteFieldI64(4, metadata.OffsetIndexOffset);
            writer.WriteFieldI32(5, checked((int)metadata.OffsetIndexLength));
        }
        if (metadata.ColumnIndexLength > 0)
        {
            writer.WriteFieldI64(6, metadata.ColumnIndexOffset);
            writer.WriteFieldI32(7, checked((int)metadata.ColumnIndexLength));
        }
        writer.EndStruct(previousChunk);
    }

    /// <summary>
    /// Copies an encoded RowGroup, leaving out min_value, max_value, their exactness flags and the ColumnIndex of
    /// the columns whose order is undefined.
    /// </summary>
    internal static void WriteRowGroupWithoutBounds(ref BufferWriter destination, ReadOnlySpan<byte> rowGroup,
        bool[] undefinedOrders)
    {
        scoped var writer = new CompactWriter(ref destination);
        scoped var reader = new CompactProtocolReader(rowGroup);
        var previous = writer.BeginStruct();
        reader.BeginRootStruct();
        while (reader.TryReadFieldHeader(out var id, out var type, out var inlineBool))
        {
            if (id != 1) // RowGroup.columns
            {
                CopyField(ref writer, ref reader, rowGroup, id, type, inlineBool);
                continue;
            }

            var (count, elementType) = reader.ReadListHeader(type);
            writer.WriteFieldHeader(id, CompactType.List);
            writer.WriteListHeader(checked((int)count), CompactType.Struct);
            for (var i = 0; i < (int)count; i++)
            {
                if (undefinedOrders[i])
                {
                    reader.BeginStruct(elementType);
                    CopyStructWithoutBounds(ref writer, ref reader, rowGroup, BoundsOwner.ColumnChunk);
                    continue;
                }

                var start = reader.Offset;
                reader.SkipStruct(elementType);
                writer.WriteRaw(rowGroup[start..reader.Offset]);
            }
        }
        writer.EndStruct(previous);
    }

    enum BoundsOwner
    {
        ColumnChunk,
        ColumnMetaData,
        Statistics
    }

    static void CopyStructWithoutBounds(ref CompactWriter writer, ref CompactProtocolReader reader,
        ReadOnlySpan<byte> source, BoundsOwner owner)
    {
        var previous = writer.BeginStruct();
        while (reader.TryReadFieldHeader(out var id, out var type, out var inlineBool))
            switch (owner, id)
            {
                case (BoundsOwner.ColumnChunk, 6 or 7): // column_index_offset, column_index_length
                case (BoundsOwner.Statistics, >= 5 and <= 8): // max_value, min_value and their exactness flags
                    reader.Skip(type, inlineBool);
                    break;
                case (BoundsOwner.ColumnChunk, 3): // meta_data
                case (BoundsOwner.ColumnMetaData, 12): // statistics
                    reader.BeginStruct(type);
                    writer.WriteFieldHeader(id, CompactType.Struct);
                    CopyStructWithoutBounds(ref writer, ref reader, source, owner + 1);
                    break;
                default:
                    CopyField(ref writer, ref reader, source, id, type, inlineBool);
                    break;
            }
        writer.EndStruct(previous);
    }

    static void CopyField(ref CompactWriter writer, ref CompactProtocolReader reader, ReadOnlySpan<byte> source,
        int id, CompactProtocolType type, bool? inlineBool)
    {
        writer.WriteFieldHeader(id, (CompactType)type);
        var start = reader.Offset;
        reader.Skip(type, inlineBool);
        writer.WriteRaw(source[start..reader.Offset]);
    }

    static void WriteImportedColumnChunk(ref CompactWriter writer, Column column, ReadOnlySpan<string> path,
        in ColumnChunkMetadata relocated, in ParquetColumnChunkInfo source, ReadOnlySpan<byte> sourceFooter,
        bool writeBounds)
    {
        var previousChunk = writer.BeginStruct();
        writer.WriteFieldI64(2, GetColumnChunkStartOffset(relocated));
        writer.WriteFieldHeader(3, CompactType.Struct);

        var previousMetadata = writer.BeginStruct();
        writer.WriteFieldI32(1, GetPhysicalType(column.PhysicalType));
        WriteEncodings(ref writer, source.Encodings);
        WritePath(ref writer, path);
        writer.WriteFieldI32(4, GetCompression(source.Compression));
        writer.WriteFieldI64(5, checked((long)source.ValueCount));
        writer.WriteFieldI64(6, relocated.TotalUncompressedSize);
        writer.WriteFieldI64(7, relocated.TotalCompressedSize);
        writer.WriteFieldI64(9, relocated.DataPageOffset);
        if (relocated.HasDictionaryPage)
            writer.WriteFieldI64(11, relocated.DictionaryPageOffset);
        WriteImportedStatistics(ref writer, source.Statistics, sourceFooter, writeBounds);
        if (relocated.BloomFilterLength > 0)
        {
            writer.WriteFieldI64(14, relocated.BloomFilterOffset);
            writer.WriteFieldI32(15, checked((int)relocated.BloomFilterLength));
        }
        if (source.GeospatialStatisticsLength > 0)
        {
            writer.WriteFieldHeader(17, CompactType.Struct);
            writer.WriteRaw(sourceFooter.Slice(source.GeospatialStatisticsOffset,
                source.GeospatialStatisticsLength));
        }
        writer.EndStruct(previousMetadata);

        if (relocated.OffsetIndexLength > 0)
        {
            writer.WriteFieldI64(4, relocated.OffsetIndexOffset);
            writer.WriteFieldI32(5, checked((int)relocated.OffsetIndexLength));
        }
        if (relocated.ColumnIndexLength > 0)
        {
            writer.WriteFieldI64(6, relocated.ColumnIndexOffset);
            writer.WriteFieldI32(7, checked((int)relocated.ColumnIndexLength));
        }
        writer.EndStruct(previousChunk);
    }

    static long GetColumnChunkStartOffset(in ColumnChunkMetadata metadata)
        => metadata.HasDictionaryPage ? metadata.DictionaryPageOffset : metadata.DataPageOffset;

    // Fixed-length statistics must have type_length bytes. DECIMAL uses signed rather than bytewise order.
    internal static bool CanTruncateBinaryBounds(Column? column)
        => column?.PhysicalType == ParquetPhysicalType.ByteArray && column.LogicalType is not LogicalType.Decimal;

    // A shortened bound must still be a valid value of the logical type, so UTF-8 text is cut between code points.
    internal static bool HasUtf8Bounds(Column? column)
        => column?.LogicalType is LogicalType.String or LogicalType.Enum or LogicalType.Json;

    static void WriteStatistics(ref CompactWriter writer, int fieldId, in ColumnStatistics statistics, Column? column)
    {
        if (!statistics.HasStatistics)
            return;

        writer.WriteFieldHeader(fieldId, CompactType.Struct);
        var previous = writer.BeginStruct();
        var writeLegacyMinMax = statistics.ValueKind switch
        {
            ColumnStatistics.ColumnStatisticsValueKind.None or ColumnStatistics.ColumnStatisticsValueKind.UInt32
                or ColumnStatistics.ColumnStatisticsValueKind.UInt64 => false,
            ColumnStatistics.ColumnStatisticsValueKind.Binary => column?.LogicalType is LogicalType.Decimal,
            _ => true
        };
        if (writeLegacyMinMax)
        {
            WriteStatisticsValue(ref writer, 1, statistics, writeMax: true);
            WriteStatisticsValue(ref writer, 2, statistics, writeMax: false);
        }
        writer.WriteFieldI64(3, statistics.NullCount);
        if (statistics.DistinctCount >= 0)
            writer.WriteFieldI64(4, statistics.DistinctCount);
        if (statistics.ValueKind == ColumnStatistics.ColumnStatisticsValueKind.Binary && CanTruncateBinaryBounds(column))
        {
            Span<byte> scratch = stackalloc byte[ColumnStatistics.MaxBinaryBoundLength];
            statistics.GetTruncatedBinaryBounds(scratch, HasUtf8Bounds(column),
                out var min, out var max, out var minExact, out var maxExact);
            writer.WriteFieldBinary(5, max);
            writer.WriteFieldBinary(6, min);
            writer.WriteFieldBool(7, maxExact);
            writer.WriteFieldBool(8, minExact);
        }
        else if (statistics.ValueKind != ColumnStatistics.ColumnStatisticsValueKind.None)
        {
            WriteStatisticsValue(ref writer, 5, statistics, writeMax: true);
            WriteStatisticsValue(ref writer, 6, statistics, writeMax: false);
            writer.WriteFieldBool(7, true);
            writer.WriteFieldBool(8, true);
        }
        if (statistics.NanCount >= 0)
            writer.WriteFieldI64(9, statistics.NanCount);
        writer.EndStruct(previous);
    }

    static void WriteImportedStatistics(ref CompactWriter writer, in EncodedStatistics statistics,
        ReadOnlySpan<byte> sourceFooter, bool writeBounds)
    {
        if (!statistics.HasValues || !writeBounds && !statistics.HasNullCount && !statistics.HasDistinctCount)
            return;

        writer.WriteFieldHeader(12, CompactType.Struct);
        var previous = writer.BeginStruct();
        if (statistics.HasNullCount)
            writer.WriteFieldI64(3, statistics.NullCount);
        if (statistics.HasDistinctCount)
            writer.WriteFieldI64(4, statistics.DistinctCount);
        if (writeBounds && statistics.HasMaximum)
            writer.WriteFieldBinary(5,
                sourceFooter.Slice(statistics.MaximumOffset, statistics.MaximumLength));
        if (writeBounds && statistics.HasMinimum)
            writer.WriteFieldBinary(6,
                sourceFooter.Slice(statistics.MinimumOffset, statistics.MinimumLength));
        if (writeBounds && statistics.HasMaximum)
            writer.WriteFieldBool(7, statistics.IsMaximumExact);
        if (writeBounds && statistics.HasMinimum)
            writer.WriteFieldBool(8, statistics.IsMinimumExact);
        writer.EndStruct(previous);
    }

    static void WriteStatisticsValue(ref CompactWriter writer, int fieldId, in ColumnStatistics statistics, bool writeMax)
    {
        writer.WriteFieldHeader(fieldId, CompactType.Binary);
        WriteStatisticsBinaryValue(ref writer, statistics, writeMax);
    }

    static void WriteStatisticsBinaryValue(ref CompactWriter writer, in ColumnStatistics statistics, bool writeMax,
        bool truncateBinary = false, bool utf8 = false)
    {
        var bits = writeMax ? statistics.MaxBits : statistics.MinBits;
        switch (statistics.ValueKind)
        {
            case ColumnStatistics.ColumnStatisticsValueKind.Boolean:
            {
                Span<byte> value = [(byte)(bits == 0 ? 0 : 1)];
                writer.WriteBinary(value);
                return;
            }
            case ColumnStatistics.ColumnStatisticsValueKind.Int32:
            {
                Span<byte> value = stackalloc byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(value, checked((int)bits));
                writer.WriteBinary(value);
                return;
            }
            case ColumnStatistics.ColumnStatisticsValueKind.UInt32:
            {
                Span<byte> value = stackalloc byte[sizeof(uint)];
                BinaryPrimitives.WriteUInt32LittleEndian(value, checked((uint)bits));
                writer.WriteBinary(value);
                return;
            }
            case ColumnStatistics.ColumnStatisticsValueKind.Int64:
            {
                Span<byte> value = stackalloc byte[sizeof(long)];
                BinaryPrimitives.WriteInt64LittleEndian(value, bits);
                writer.WriteBinary(value);
                return;
            }
            case ColumnStatistics.ColumnStatisticsValueKind.UInt64:
            {
                Span<byte> value = stackalloc byte[sizeof(ulong)];
                BinaryPrimitives.WriteUInt64LittleEndian(value, unchecked((ulong)bits));
                writer.WriteBinary(value);
                return;
            }
            case ColumnStatistics.ColumnStatisticsValueKind.Float16:
            {
                Span<byte> value = stackalloc byte[sizeof(ushort)];
                BinaryPrimitives.WriteUInt16LittleEndian(value, checked((ushort)bits));
                writer.WriteBinary(value);
                return;
            }
            case ColumnStatistics.ColumnStatisticsValueKind.Float:
            {
                Span<byte> value = stackalloc byte[sizeof(float)];
                BinaryPrimitives.WriteInt32LittleEndian(value, checked((int)bits));
                writer.WriteBinary(value);
                return;
            }
            case ColumnStatistics.ColumnStatisticsValueKind.Double:
            {
                Span<byte> value = stackalloc byte[sizeof(double)];
                BinaryPrimitives.WriteInt64LittleEndian(value, bits);
                writer.WriteBinary(value);
                return;
            }
            case ColumnStatistics.ColumnStatisticsValueKind.Binary:
            {
                if (truncateBinary)
                {
                    Span<byte> scratch = stackalloc byte[ColumnStatistics.MaxBinaryBoundLength];
                    statistics.GetTruncatedBinaryBounds(scratch, utf8, out var min, out var max, out _, out _);
                    writer.WriteBinary(writeMax ? max : min);
                    return;
                }

                writer.WriteBinary(writeMax ? statistics.GetMaxValue() : statistics.GetMinValue());
                return;
            }
            case ColumnStatistics.ColumnStatisticsValueKind.None:
                writer.WriteBinary([]);
                return;
            default:
                throw new InvalidOperationException($"Unknown statistics value kind '{statistics.ValueKind}'.");
        }
    }

    static void WriteEncodings(ref CompactWriter writer, uint encodings)
    {
        writer.WriteFieldHeader(2, CompactType.List);
        writer.WriteListHeader(BitOperations.PopCount(encodings), CompactType.I32);
        while (encodings != 0)
        {
            writer.WriteI32(BitOperations.TrailingZeroCount(encodings));
            encodings &= encodings - 1;
        }
    }

    static void WriteEncodings(ref CompactWriter writer, ParquetColumnChunkEncodings encodings)
    {
        writer.WriteFieldHeader(2, CompactType.List);
        writer.WriteListHeader(encodings.Count, CompactType.I32);
        for (var i = 0; i < encodings.Count; i++)
            writer.WriteI32(GetEncoding(encodings[i]));
    }

    static void WritePath(ref CompactWriter writer, ReadOnlySpan<string> path)
    {
        writer.WriteFieldHeader(3, CompactType.List);
        writer.WriteListHeader(path.Length, CompactType.Binary);
        for (var i = 0; i < path.Length; i++)
            writer.WriteBinary(path[i]);
    }

    static int GetPhysicalType(ParquetPhysicalType type)
        => type switch
        {
            ParquetPhysicalType.Boolean => (int)ParquetType.Boolean,
            ParquetPhysicalType.Int32 => (int)ParquetType.Int32,
            ParquetPhysicalType.Int64 => (int)ParquetType.Int64,
            ParquetPhysicalType.Int96 => (int)ParquetType.Int96,
            ParquetPhysicalType.Float => (int)ParquetType.Float,
            ParquetPhysicalType.Double => (int)ParquetType.Double,
            ParquetPhysicalType.ByteArray => (int)ParquetType.ByteArray,
            ParquetPhysicalType.FixedLenByteArray => (int)ParquetType.FixedLenByteArray,
            _ => throw new NotSupportedException($"Physical type '{type}' is not supported.")
        };

    static int GetRepetition(ParquetRepetition repetition)
        => repetition switch
        {
            ParquetRepetition.Required => (int)FieldRepetitionType.Required,
            ParquetRepetition.Optional => (int)FieldRepetitionType.Optional,
            ParquetRepetition.Repeated => (int)FieldRepetitionType.Repeated,
            ParquetRepetition.Unspecified => (int)FieldRepetitionType.Required,
            _ => throw new NotSupportedException($"Repetition '{repetition}' is not supported.")
        };

    // EncodingKind carries the Parquet wire values, so writing is a validity check plus a cast.
    static int GetEncoding(EncodingKind encoding)
        => (int)encoding is 0 or (>= 2 and <= 10)
            ? (int)encoding
            : throw new NotSupportedException($"Encoding '{encoding}' is not supported.");

    static int GetCompression(CompressionKind compression)
        => compression switch
        {
            CompressionKind.None => (int)CompressionCodec.Uncompressed,
            CompressionKind.Snappy => (int)CompressionCodec.Snappy,
            CompressionKind.Gzip => (int)CompressionCodec.Gzip,
            CompressionKind.Brotli => (int)CompressionCodec.Brotli,
            CompressionKind.Lz4 => (int)CompressionCodec.Lz4Raw,
            CompressionKind.Zstd => (int)CompressionCodec.Zstd,
            _ => throw new NotSupportedException($"Compression '{compression}' is not supported.")
        };

    static int GetConvertedType(LogicalType.Int integer)
        => (integer.BitWidth, integer.IsSigned) switch
        {
            (8, true) => (int)ConvertedType.Int8,
            (16, true) => (int)ConvertedType.Int16,
            (32, true) => (int)ConvertedType.Int32,
            (64, true) => (int)ConvertedType.Int64,
            (8, false) => (int)ConvertedType.Uint8,
            (16, false) => (int)ConvertedType.Uint16,
            (32, false) => (int)ConvertedType.Uint32,
            (64, false) => (int)ConvertedType.Uint64,
            _ => throw new NotSupportedException(
                $"Integer logical type with bit width '{integer.BitWidth}' and signed='{integer.IsSigned}' is not supported.")
        };

    enum ParquetType
    {
        Boolean = 0,
        Int32 = 1,
        Int64 = 2,
        Int96 = 3,
        Float = 4,
        Double = 5,
        ByteArray = 6,
        FixedLenByteArray = 7
    }

    enum FieldRepetitionType
    {
        Required = 0,
        Optional = 1,
        Repeated = 2
    }

    enum CompressionCodec
    {
        Uncompressed = 0,
        Snappy = 1,
        Gzip = 2,
        Brotli = 4,
        Zstd = 6,
        Lz4Raw = 7
    }

    enum PageType
    {
        DataPage = 0,
        IndexPage = 1,
        DictionaryPage = 2,
        DataPageV2 = 3
    }

    enum BoundaryOrder
    {
        Unordered = 0
    }

    enum ConvertedType
    {
        Utf8 = 0,
        Map = 1,
        List = 3,
        Enum = 4,
        Decimal = 5,
        Date = 6,
        TimeMillis = 7,
        TimeMicros = 8,
        TimestampMillis = 9,
        TimestampMicros = 10,
        Uint8 = 11,
        Uint16 = 12,
        Uint32 = 13,
        Uint64 = 14,
        Int8 = 15,
        Int16 = 16,
        Int32 = 17,
        Int64 = 18,
        Json = 19,
        Bson = 20,
        Interval = 21
    }

    enum CompactType : byte
    {
        Stop = 0,
        BooleanTrue = 1,
        BooleanFalse = 2,
        Byte = 3,
        I16 = 4,
        I32 = 5,
        I64 = 6,
        Double = 7,
        Binary = 8,
        List = 9,
        Set = 10,
        Map = 11,
        Struct = 12
    }

    ref struct CompactWriter
    {
        ref BufferWriter _buffer;
        int _lastFieldId;

        internal CompactWriter(ref BufferWriter buffer)
        {
            _buffer = ref buffer;
            _lastFieldId = 0;
        }

        internal int BeginStruct()
        {
            var previous = _lastFieldId;
            _lastFieldId = 0;
            return previous;
        }

        internal void EndStruct(int previousFieldId)
        {
            WriteByte((byte)CompactType.Stop);
            _lastFieldId = previousFieldId;
        }

        internal void WriteFieldHeader(int fieldId, CompactType type)
        {
            var delta = fieldId - _lastFieldId;
            if (delta > 0 && delta <= 15)
                WriteByte((byte)((delta << 4) | (int)type));
            else
            {
                WriteByte((byte)type);
                WriteI16(fieldId);
            }

            _lastFieldId = fieldId;
        }

        internal void WriteFieldI32(int fieldId, int value)
        {
            WriteFieldHeader(fieldId, CompactType.I32);
            WriteI32(value);
        }

        internal void WriteFieldI64(int fieldId, long value)
        {
            WriteFieldHeader(fieldId, CompactType.I64);
            WriteI64(value);
        }

        internal void WriteFieldBinary(int fieldId, string value)
        {
            WriteFieldHeader(fieldId, CompactType.Binary);
            WriteBinary(value);
        }

        internal void WriteFieldBinary(int fieldId, scoped ReadOnlySpan<byte> value)
        {
            WriteFieldHeader(fieldId, CompactType.Binary);
            WriteBinary(value);
        }

        internal void WriteFieldBool(int fieldId, bool value)
            => WriteFieldHeader(fieldId, value ? CompactType.BooleanTrue : CompactType.BooleanFalse);

        internal void WriteFieldByte(int fieldId, byte value)
        {
            WriteFieldHeader(fieldId, CompactType.Byte);
            WriteByte(value);
        }

        internal void WriteListHeader(int count, CompactType elementType)
        {
            if (count < 15)
                WriteByte((byte)((count << 4) | (int)elementType));
            else
            {
                WriteByte((byte)(0xF0 | (int)elementType));
                WriteVarInt32((uint)count);
            }
        }

        internal void WriteI32(int value)
            => WriteVarInt32(EncodeZigZag32(value));

        internal void WriteI64(long value)
            => WriteVarInt64(EncodeZigZag64(value));

        internal void WriteRaw(ref BufferWriter source)
            => _buffer.CopyFrom(ref source);

        internal void WriteRaw(scoped ReadOnlySpan<byte> source)
            => _buffer.Write(source);

        void WriteI16(int value)
            => WriteVarInt32(EncodeZigZag32(value));

        internal void WriteBinary(string value)
        {
            var byteCount = _utf8.GetByteCount(value);
            WriteVarInt32((uint)byteCount);
            if (byteCount == 0)
                return;

            var destination = _buffer.GetSpan(byteCount);
            _utf8.GetBytes(value.AsSpan(), destination[..byteCount]);
            _buffer.Advance(byteCount);
        }

        internal void WriteBinary(scoped ReadOnlySpan<byte> value)
        {
            WriteVarInt32((uint)value.Length);
            _buffer.Write(value);
        }

        internal void WriteBool(bool value)
            => WriteByte(value ? (byte)CompactType.BooleanTrue : (byte)CompactType.BooleanFalse);

        void WriteByte(byte value)
        {
            var destination = _buffer.GetSpan(1);
            destination[0] = value;
            _buffer.Advance(1);
        }

        void WriteVarInt32(uint value)
        {
            while (value >= 0x80)
            {
                WriteByte((byte)((value & 0x7F) | 0x80));
                value >>= 7;
            }

            WriteByte((byte)value);
        }

        void WriteVarInt64(ulong value)
        {
            while (value >= 0x80)
            {
                WriteByte((byte)((value & 0x7F) | 0x80));
                value >>= 7;
            }

            WriteByte((byte)value);
        }

        static uint EncodeZigZag32(int value)
            => (uint)((value << 1) ^ (value >> 31));

        static ulong EncodeZigZag64(long value)
            => (ulong)((value << 1) ^ (value >> 63));
    }
}

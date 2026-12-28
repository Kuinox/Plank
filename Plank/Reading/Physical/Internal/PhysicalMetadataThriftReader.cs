using System.Runtime.CompilerServices;
using Plank.Reading.Internal;
using Plank.Schema;

namespace Plank.Reading.Physical.Internal;

static class PhysicalMetadataThriftReader
{
    internal static void Read(ParquetFileMetadata metadata, IParquetBufferPool bufferPool)
    {
        var reader = new CompactProtocolReader(metadata.FooterBytes);
        reader.BeginRootStruct();
        var required = new RequiredFields();
        var rowGroupsReader = default(CompactProtocolReader);
        CompactProtocolType? deferredRowGroupsType = null;
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
        {
            // Repeated fields could re-rent metadata buffers over previous rentals, leaking them,
            // while counters like ColumnCount accumulated, making a second ReadSchema index out of bounds.
            // Reject duplicate known fields; unknown field ids remain skippable.
            if (fieldId is >= 1 and <= 6)
            {
                if ((required.Seen & (1u << fieldId)) != 0)
                    throw new CorruptParquetException($"File metadata repeats field {fieldId}.");
                required.Add(fieldId);
            }

            switch (fieldId)
            {
                case 1:
                    metadata.FileVersion = reader.ReadI32(type);
                    break;
                case 2:
                    ReadSchema(ref reader, type, metadata, bufferPool);
                    break;
                case 3:
                    if (reader.ReadI64(type) < 0)
                        throw new CorruptParquetException("FileMetaData.num_rows cannot be negative.");
                    break;
                // Row groups are read against the schema. Thrift does not order fields, so the schema may come later.
                case 4 when (required.Seen & (1u << 2)) == 0:
                    rowGroupsReader = reader;
                    deferredRowGroupsType = type;
                    reader.Skip(type, inlineBool);
                    break;
                case 4:
                    ReadRowGroups(ref reader, type, metadata, bufferPool);
                    break;
                case 5:
                    ReadKeyValueMetadata(ref reader, type, metadata, bufferPool);
                    break;
                case 6:
                {
                    var createdBy = reader.ReadBinary(type);
                    metadata.CreatedByOffset = reader.Offset - createdBy.Length;
                    metadata.CreatedByLength = createdBy.Length;
                    metadata.HasCreatedBy = true;
                    break;
                }
                default:
                    reader.Skip(type, inlineBool);
                    break;
            }
        }
        required.Validate(ParquetRequiredFields.FileMetaData);
        if (deferredRowGroupsType is { } rowGroupsType)
            ReadRowGroups(ref rowGroupsReader, rowGroupsType, metadata, bufferPool);
    }

    static void ReadKeyValueMetadata(ref CompactProtocolReader reader, CompactProtocolType wireType,
        ParquetFileMetadata metadata,
        IParquetBufferPool bufferPool)
    {
        var (count, elementType) = reader.ReadListHeader(wireType);
        if (elementType != CompactProtocolType.Struct)
            throw new CorruptParquetException("Expected key-value metadata to be encoded as a list of structs.");
        if (count > reader.Remaining)
            throw new CorruptParquetException($"Key-value metadata count {count} exceeds remaining input bytes.");

        var entryCount = checked((int)count);
        metadata.KeyValueMetadataBuffer = Rent<ParquetKeyValueMetadataInfo>(bufferPool, entryCount);
        var entries = metadata.KeyValueMetadataStorage;
        for (var i = 0; i < entryCount; i++)
            entries[i] = ReadKeyValueMetadataEntry(ref reader, elementType);
        metadata.KeyValueMetadataCount = entryCount;
    }

    static ParquetKeyValueMetadataInfo ReadKeyValueMetadataEntry(ref CompactProtocolReader reader,
        CompactProtocolType wireType)
    {
        var keyOffset = 0;
        var keyLength = 0;
        var valueOffset = 0;
        var valueLength = 0;
        var required = new RequiredFields();
        var hasValue = false;

        reader.BeginStruct(wireType);
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
        {
            switch (fieldId)
            {
                case 1:
                {
                    var key = reader.ReadBinary(type);
                    keyOffset = reader.Offset - key.Length;
                    keyLength = key.Length;
                    required.Add(1);
                    break;
                }
                case 2:
                {
                    var value = reader.ReadBinary(type);
                    valueOffset = reader.Offset - value.Length;
                    valueLength = value.Length;
                    hasValue = true;
                    break;
                }
                default:
                    reader.Skip(type, inlineBool);
                    break;
            }
        }

        required.Validate(ParquetRequiredFields.KeyValue);
        return new ParquetKeyValueMetadataInfo(keyOffset, keyLength, valueOffset, valueLength, hasValue);
    }

    static void ReadSchema(ref CompactProtocolReader reader, CompactProtocolType wireType,
        ParquetFileMetadata metadata,
        IParquetBufferPool bufferPool)
    {
        var (count, elementType) = reader.ReadListHeader(wireType);
        if (elementType != CompactProtocolType.Struct)
            throw new CorruptParquetException("Expected schema to be encoded as a list of structs.");
        if (count > reader.Remaining)
            throw new CorruptParquetException($"Schema node count {count} exceeds remaining input bytes.");

        var nodeCount = checked((int)count);
        metadata.SchemaNodeBuffer = Rent<ParquetSchemaNodeInfo>(bufferPool, nodeCount);
        metadata.ColumnBuffer = Rent<ParquetColumnSchemaInfo>(bufferPool, nodeCount);
        using var parentStackBuffer = Rent<OpenSchemaGroup>(bufferPool, nodeCount);
        var parentStack = ParquetBuffer.AsSpan<OpenSchemaGroup>(parentStackBuffer, nodeCount);
        var schemaNodes = metadata.SchemaNodeStorage;
        var columns = metadata.ColumnStorage;
        var depth = 0;
        for (var ordinal = 0; ordinal < nodeCount; ordinal++)
        {
            while (depth > 0 && parentStack[depth - 1].RemainingChildren == 0)
                depth--;

            var parentOrdinal = depth == 0 ? -1 : parentStack[depth - 1].Ordinal;
            var node = ReadSchemaNode(ref reader, elementType, ordinal, parentOrdinal);
            schemaNodes[ordinal] = node;

            // Levels add up from the root, which has none of its own.
            var maxRepetitionLevel = 0;
            var maxDefinitionLevel = 0;
            if (depth > 0)
            {
                ref var parent = ref parentStack[depth - 1];
                parent.RemainingChildren--;
                maxRepetitionLevel = parent.MaxRepetitionLevel + (node.Repetition == ParquetRepetition.Repeated ? 1 : 0);
                maxDefinitionLevel = parent.MaxDefinitionLevel + (node.Repetition != ParquetRepetition.Required ? 1 : 0);
            }

            if (node.PhysicalType.HasValue)
            {
                var columnOrdinal = metadata.ColumnCount++;
                columns[columnOrdinal] = new ParquetColumnSchemaInfo(columnOrdinal, ordinal, depth,
                    node.PhysicalType.Value, node.TypeLength, node.LogicalType, maxRepetitionLevel, maxDefinitionLevel);
            }

            if (node.ChildCount <= 0)
                continue;

            parentStack[depth++] = new OpenSchemaGroup
            {
                Ordinal = ordinal,
                RemainingChildren = node.ChildCount,
                MaxRepetitionLevel = maxRepetitionLevel,
                MaxDefinitionLevel = maxDefinitionLevel
            };
        }

        while (depth > 0 && parentStack[depth - 1].RemainingChildren == 0)
            depth--;
        if (depth != 0)
            throw new CorruptParquetException("Schema node list ended before all declared child nodes were read.");

        metadata.SchemaNodeCount = nodeCount;
    }

    // A group whose children are being read, with the levels of a value inside it.
    struct OpenSchemaGroup
    {
        internal int Ordinal;
        internal int RemainingChildren;
        internal int MaxRepetitionLevel;
        internal int MaxDefinitionLevel;
    }

    static ParquetSchemaNodeInfo ReadSchemaNode(ref CompactProtocolReader reader, CompactProtocolType wireType,
        int ordinal, int parentOrdinal)
    {
        ParquetPhysicalType? physicalType = null;
        var typeLength = 0U;
        var repetition = ParquetRepetition.Unspecified;
        var nameOffset = 0;
        var nameLength = 0;
        var childCount = 0;
        var convertedType = -1;
        var scale = 0;
        var precision = 0;
        var logicalType = default(LogicalTypeInfo);
        var hasLogicalType = false;
        var annotation = NodeKind.Group;
        int? schemaFieldId = null;
        var required = new RequiredFields();

        reader.BeginStruct(wireType);

        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
        {
            switch (fieldId)
            {
                case 1:
                    physicalType = ReadPhysicalType(reader.ReadI32(type));
                    break;
                case 2:
                    typeLength = reader.ReadI32AsU32(type);
                    break;
                case 3:
                    repetition = ReadRepetition(reader.ReadI32(type));
                    break;
                case 4:
                {
                    var name = reader.ReadBinary(type);
                    required.Add(4);
                    nameOffset = reader.Offset - name.Length;
                    nameLength = name.Length;
                    break;
                }
                case 5:
                    childCount = checked((int)reader.ReadI32AsU32(type));
                    break;
                case 6:
                    convertedType = reader.ReadI32(type);
                    break;
                case 7:
                    scale = reader.ReadI32(type);
                    break;
                case 8:
                    precision = reader.ReadI32(type);
                    break;
                case 9:
                    schemaFieldId = reader.ReadI32(type);
                    break;
                case 10:
                    (logicalType, annotation) = ReadLogicalType(ref reader, type);
                    hasLogicalType = true;
                    break;
                default:
                    reader.Skip(type, inlineBool);
                    break;
            }
        }

        required.Validate(ParquetRequiredFields.SchemaElement);
        if (!hasLogicalType)
            (logicalType, annotation) = ReadConvertedType(convertedType, precision, scale);

        var kind = physicalType.HasValue
            ? NodeKind.Leaf
            : annotation is NodeKind.List or NodeKind.Map ? annotation : NodeKind.Group;

        return new ParquetSchemaNodeInfo(ordinal, parentOrdinal, kind, repetition, physicalType, typeLength, logicalType,
            nameOffset, nameLength, childCount, schemaFieldId);
    }

    static (LogicalTypeInfo LogicalType, NodeKind Annotation) ReadLogicalType(ref CompactProtocolReader reader,
        CompactProtocolType wireType)
    {
        var logicalType = default(LogicalTypeInfo);
        var annotation = NodeKind.Group;
        reader.BeginStruct(wireType);
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
        {
            switch (fieldId)
            {
                case 1:
                    reader.SkipStruct(type);
                    logicalType = new LogicalTypeInfo(LogicalTypeKind.String);
                    break;
                case 2:
                    reader.SkipStruct(type);
                    annotation = NodeKind.Map;
                    break;
                case 3:
                    reader.SkipStruct(type);
                    annotation = NodeKind.List;
                    break;
                case 4:
                    reader.SkipStruct(type);
                    logicalType = new LogicalTypeInfo(LogicalTypeKind.Enum);
                    break;
                case 5:
                    logicalType = ReadDecimalLogicalType(ref reader, type);
                    break;
                case 6:
                    reader.SkipStruct(type);
                    logicalType = new LogicalTypeInfo(LogicalTypeKind.Date);
                    break;
                case 7:
                    logicalType = ReadTemporalLogicalType(ref reader, type, LogicalTypeKind.Time);
                    break;
                case 8:
                    logicalType = ReadTemporalLogicalType(ref reader, type, LogicalTypeKind.Timestamp);
                    break;
                case 10:
                    logicalType = ReadIntegerLogicalType(ref reader, type);
                    break;
                case 11:
                    reader.SkipStruct(type);
                    logicalType = new LogicalTypeInfo(LogicalTypeKind.Unknown);
                    break;
                case 12:
                    reader.SkipStruct(type);
                    logicalType = new LogicalTypeInfo(LogicalTypeKind.Json);
                    break;
                case 13:
                    reader.SkipStruct(type);
                    logicalType = new LogicalTypeInfo(LogicalTypeKind.Bson);
                    break;
                case 14:
                    reader.SkipStruct(type);
                    logicalType = new LogicalTypeInfo(LogicalTypeKind.Uuid);
                    break;
                case 15:
                    reader.SkipStruct(type);
                    logicalType = new LogicalTypeInfo(LogicalTypeKind.Float16);
                    break;
                case 16:
                    logicalType = ReadVariantLogicalType(ref reader, type);
                    break;
                case 17:
                    logicalType = ReadGeospatialLogicalType(ref reader, type, LogicalTypeKind.Geometry);
                    break;
                case 18:
                    logicalType = ReadGeospatialLogicalType(ref reader, type, LogicalTypeKind.Geography);
                    break;
                default:
                    reader.Skip(type, inlineBool);
                    break;
            }
        }

        return (logicalType, annotation);
    }

    static LogicalTypeInfo ReadDecimalLogicalType(ref CompactProtocolReader reader,
        CompactProtocolType wireType)
    {
        var scale = 0;
        var precision = 0;
        reader.BeginStruct(wireType);
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
            if (fieldId == 1)
                scale = reader.ReadI32(type);
            else if (fieldId == 2)
                precision = reader.ReadI32(type);
            else
                reader.Skip(type, inlineBool);

        return new LogicalTypeInfo(LogicalTypeKind.Decimal, precision, scale);
    }

    static LogicalTypeInfo ReadIntegerLogicalType(ref CompactProtocolReader reader,
        CompactProtocolType wireType)
    {
        byte bitWidth = 0;
        var isSigned = false;
        reader.BeginStruct(wireType);
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
            if (fieldId == 1)
                bitWidth = reader.ReadByte(type);
            else if (fieldId == 2)
                isSigned = reader.ReadBool(type, inlineBool);
            else
                reader.Skip(type, inlineBool);

        return new LogicalTypeInfo(LogicalTypeKind.Integer, BitWidth: bitWidth, IsSigned: isSigned);
    }

    static LogicalTypeInfo ReadTemporalLogicalType(ref CompactProtocolReader reader, CompactProtocolType wireType,
        LogicalTypeKind kind)
    {
        bool? isAdjustedToUtc = null;
        TimeUnit? unit = null;
        reader.BeginStruct(wireType);
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
            if (fieldId == 1)
            {
                if (isAdjustedToUtc.HasValue)
                    throw new CorruptParquetException(
                        $"{kind} logical type contains more than one isAdjustedToUTC value.");
                isAdjustedToUtc = reader.ReadBool(type, inlineBool);
            }
            else if (fieldId == 2)
            {
                if (unit.HasValue)
                    throw new CorruptParquetException($"{kind} logical type contains more than one time unit.");
                unit = ReadTimeUnit(ref reader, type);
            }
            else
                reader.Skip(type, inlineBool);

        var required = new RequiredFields();
        if (isAdjustedToUtc.HasValue) required.Add(1);
        if (unit.HasValue) required.Add(2);
        required.Validate(kind == LogicalTypeKind.Time ? ParquetRequiredFields.TimeType : ParquetRequiredFields.TimestampType);

        return new LogicalTypeInfo(kind, Unit: unit.GetValueOrDefault(), IsAdjustedToUtc: isAdjustedToUtc.GetValueOrDefault());
    }

    static LogicalTypeInfo ReadVariantLogicalType(ref CompactProtocolReader reader,
        CompactProtocolType wireType)
    {
        sbyte? specificationVersion = null;
        reader.BeginStruct(wireType);
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
            if (fieldId == 1)
            {
                if (specificationVersion.HasValue)
                    throw new CorruptParquetException(
                        "Variant logical type contains more than one specification version.");
                specificationVersion = unchecked((sbyte)reader.ReadByte(type));
            }
            else
                reader.Skip(type, inlineBool);

        return new LogicalTypeInfo(LogicalTypeKind.Variant)
        {
            SpecificationVersion = specificationVersion
        };
    }

    static LogicalTypeInfo ReadGeospatialLogicalType(ref CompactProtocolReader reader, CompactProtocolType wireType,
        LogicalTypeKind kind)
    {
        var hasCrs = false;
        var crsOffset = 0;
        var crsLength = 0;
        EdgeInterpolationAlgorithm? algorithm = null;
        reader.BeginStruct(wireType);
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
            if (fieldId == 1)
            {
                if (hasCrs)
                    throw new CorruptParquetException($"{kind} logical type contains more than one CRS.");
                var crs = reader.ReadBinary(type);
                hasCrs = true;
                crsOffset = reader.Offset - crs.Length;
                crsLength = crs.Length;
            }
            else if (fieldId == 2 && kind == LogicalTypeKind.Geography)
            {
                if (algorithm.HasValue)
                    throw new CorruptParquetException(
                        "Geography logical type contains more than one edge interpolation algorithm.");
                algorithm = (EdgeInterpolationAlgorithm)reader.ReadI32(type);
            }
            else
                reader.Skip(type, inlineBool);

        return new LogicalTypeInfo(kind)
        {
            Algorithm = algorithm,
            HasCrs = hasCrs,
            CrsOffset = crsOffset,
            CrsLength = crsLength
        };
    }

    static TimeUnit ReadTimeUnit(ref CompactProtocolReader reader,
        CompactProtocolType wireType)
    {
        TimeUnit? unit = null;
        reader.BeginStruct(wireType);
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
        {
            var current = fieldId switch
            {
                1 => (TimeUnit?)TimeUnit.Millis,
                2 => TimeUnit.Micros,
                3 => TimeUnit.Nanos,
                _ => null
            };
            if (current.HasValue)
                reader.SkipStruct(type);
            else
                reader.Skip(type, inlineBool);
            if (!current.HasValue)
                throw new NotSupportedException($"Time unit variant {fieldId} is not supported.");
            if (unit.HasValue)
                throw new CorruptParquetException("Time unit contains more than one variant.");
            unit = current;
        }

        return unit ?? throw new CorruptParquetException("Time unit does not contain a variant.");
    }

    static (LogicalTypeInfo LogicalType, NodeKind Annotation) ReadConvertedType(int convertedType,
        int precision, int scale)
        => convertedType switch
        {
            0 => (new LogicalTypeInfo(LogicalTypeKind.String), NodeKind.Group),
            1 or 2 => (default, NodeKind.Map),
            3 => (default, NodeKind.List),
            4 => (new LogicalTypeInfo(LogicalTypeKind.Enum), NodeKind.Group),
            5 => (new LogicalTypeInfo(LogicalTypeKind.Decimal, precision, scale), NodeKind.Group),
            6 => (new LogicalTypeInfo(LogicalTypeKind.Date), NodeKind.Group),
            7 => (new LogicalTypeInfo(LogicalTypeKind.Time, Unit: TimeUnit.Millis, IsAdjustedToUtc: true), NodeKind.Group),
            8 => (new LogicalTypeInfo(LogicalTypeKind.Time, Unit: TimeUnit.Micros, IsAdjustedToUtc: true), NodeKind.Group),
            9 => (new LogicalTypeInfo(LogicalTypeKind.Timestamp, Unit: TimeUnit.Millis, IsAdjustedToUtc: true), NodeKind.Group),
            10 => (new LogicalTypeInfo(LogicalTypeKind.Timestamp, Unit: TimeUnit.Micros, IsAdjustedToUtc: true), NodeKind.Group),
            11 => (new LogicalTypeInfo(LogicalTypeKind.Integer, BitWidth: 8), NodeKind.Group),
            12 => (new LogicalTypeInfo(LogicalTypeKind.Integer, BitWidth: 16), NodeKind.Group),
            13 => (new LogicalTypeInfo(LogicalTypeKind.Integer, BitWidth: 32), NodeKind.Group),
            14 => (new LogicalTypeInfo(LogicalTypeKind.Integer, BitWidth: 64), NodeKind.Group),
            15 => (new LogicalTypeInfo(LogicalTypeKind.Integer, BitWidth: 8, IsSigned: true), NodeKind.Group),
            16 => (new LogicalTypeInfo(LogicalTypeKind.Integer, BitWidth: 16, IsSigned: true), NodeKind.Group),
            17 => (new LogicalTypeInfo(LogicalTypeKind.Integer, BitWidth: 32, IsSigned: true), NodeKind.Group),
            18 => (new LogicalTypeInfo(LogicalTypeKind.Integer, BitWidth: 64, IsSigned: true), NodeKind.Group),
            19 => (new LogicalTypeInfo(LogicalTypeKind.Json), NodeKind.Group),
            20 => (new LogicalTypeInfo(LogicalTypeKind.Bson), NodeKind.Group),
            21 => (new LogicalTypeInfo(LogicalTypeKind.Interval), NodeKind.Group),
            // precision and scale only qualify a DECIMAL annotation; without one they do not make a decimal.
            _ => (default, NodeKind.Group)
        };

    static void ReadRowGroups(ref CompactProtocolReader reader, CompactProtocolType wireType,
        ParquetFileMetadata metadata,
        IParquetBufferPool bufferPool)
    {
        var (count, elementType) = reader.ReadListHeader(wireType);
        if (elementType != CompactProtocolType.Struct)
            throw new CorruptParquetException("Expected row_groups to be encoded as a list of structs.");
        if (count > reader.Remaining)
            throw new CorruptParquetException($"Row group count {count} exceeds remaining input bytes.");

        var rowGroupCount = checked((int)count);
        metadata.RowGroupBuffer = Rent<ParquetRowGroupInfo>(bufferPool, rowGroupCount);
        metadata.ColumnChunkBuffer = Rent<ParquetColumnChunkInfo>(bufferPool, checked(rowGroupCount * metadata.ColumnCount));
        metadata.SortingColumnBuffer = Rent<ParquetSortingColumn>(bufferPool,
            checked(rowGroupCount * metadata.ColumnCount));
        var rowGroups = metadata.RowGroupStorage;
        for (var ordinal = 0; ordinal < rowGroupCount; ordinal++)
        {
            var metadataStart = reader.Offset;
            rowGroups[ordinal] = ReadRowGroup(ref reader, elementType, metadata, ordinal,
                metadata.FooterOffset + (ulong)metadataStart, metadataStart, bufferPool);
        }
        metadata.RowGroupCount = rowGroupCount;
    }

    static ParquetRowGroupInfo ReadRowGroup(ref CompactProtocolReader reader, CompactProtocolType wireType,
        ParquetFileMetadata metadata,
        int ordinal, ulong metadataOffset, int metadataStart, IParquetBufferPool bufferPool)
    {
        var columnChunkOffset = 0UL;
        var rowCount = 0UL;
        var columnStart = metadata.ColumnChunkCount;
        var columnCount = 0;
        var sortingColumnStart = metadata.SortingColumnCount;
        var sortingColumnCount = 0;
        var hasSortingColumns = false;
        var requiredFields = new RequiredFields();
        reader.BeginStruct(wireType);
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
        {
            requiredFields.Add(fieldId);
            switch (fieldId)
            {
                case 1:
                    columnCount = ReadColumns(ref reader, type, metadata, ordinal, bufferPool);
                    break;
                case 2:
                    _ = reader.ReadI64(type);
                    break;
                case 3:
                    rowCount = reader.ReadI64AsU64(type);
                    break;
                case 4:
                    if (hasSortingColumns)
                        throw new CorruptParquetException("Row group contains more than one sorting_columns field.");
                    hasSortingColumns = true;
                    sortingColumnCount = ReadSortingColumns(ref reader, type, metadata);
                    break;
                case 5:
                    columnChunkOffset = reader.ReadI64AsU64(type);
                    break;
                default:
                    reader.Skip(type, inlineBool);
                    break;
            }
        }

        requiredFields.Validate(ParquetRequiredFields.RowGroup);

        for (var i = 0; i < columnCount; i++)
        {
            var valueCount = metadata.ColumnChunkStorage[columnStart + i].ValueCount;
            var repeated = metadata.ColumnStorage[i].IsRepeated;
            if (repeated ? valueCount < rowCount : valueCount != rowCount)
                throw new CorruptParquetException(
                    $"{(repeated ? "Repeated" : "Non-repeated")} column {i} has {valueCount} values but row group {ordinal} has {rowCount} rows.");
        }

        if (columnChunkOffset == 0 && columnCount != 0)
            columnChunkOffset = metadata.ColumnChunkStorage[columnStart].ChunkOffset;
        var sortingColumns = metadata.SortingColumnStorage.Slice(sortingColumnStart, sortingColumnCount);
        for (var i = 0; i < sortingColumns.Length; i++)
            if ((uint)sortingColumns[i].ColumnOrdinal >= (uint)columnCount)
                throw new CorruptParquetException(
                    $"Sorting column ordinal {sortingColumns[i].ColumnOrdinal} exceeds row group column count {columnCount}.");

        return new ParquetRowGroupInfo(ordinal, metadataOffset, columnChunkOffset, rowCount, columnStart, columnCount,
            sortingColumnStart, sortingColumnCount, reader.Offset - metadataStart);
    }

    static int ReadSortingColumns(ref CompactProtocolReader reader, CompactProtocolType wireType,
        ParquetFileMetadata metadata)
    {
        var (count, elementType) = reader.ReadListHeader(wireType);
        if (elementType != CompactProtocolType.Struct)
            throw new CorruptParquetException("Expected sorting columns to be encoded as a list of structs.");
        if (count > (uint)metadata.ColumnCount)
            throw new CorruptParquetException(
                $"Sorting column count {count} exceeds file schema column count {metadata.ColumnCount}.");

        var sortingColumnCount = checked((int)count);
        var destination = metadata.SortingColumnStorage;
        if (sortingColumnCount > destination.Length - metadata.SortingColumnCount)
            throw new CorruptParquetException("Sorting column metadata exceeds allocated row group capacity.");

        var start = metadata.SortingColumnCount;
        for (var i = 0; i < sortingColumnCount; i++)
        {
            var sortingColumn = ReadSortingColumn(ref reader, elementType, metadata.ColumnCount);
            for (var previous = start; previous < metadata.SortingColumnCount; previous++)
                if (destination[previous].ColumnOrdinal == sortingColumn.ColumnOrdinal)
                    throw new CorruptParquetException(
                        $"Sorting column ordinal {sortingColumn.ColumnOrdinal} is declared more than once in a row group.");
            destination[metadata.SortingColumnCount++] = sortingColumn;
        }
        return sortingColumnCount;
    }

    static ParquetSortingColumn ReadSortingColumn(ref CompactProtocolReader reader, CompactProtocolType wireType,
        int columnCount)
    {
        int? columnOrdinal = null;
        bool? descending = null;
        bool? nullsFirst = null;
        reader.BeginStruct(wireType);
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
        {
            switch (fieldId)
            {
                case 1:
                    columnOrdinal = checked((int)reader.ReadI32AsU32(type, checked((uint)(columnCount - 1))));
                    break;
                case 2:
                    descending = reader.ReadBool(type, inlineBool);
                    break;
                case 3:
                    nullsFirst = reader.ReadBool(type, inlineBool);
                    break;
                default:
                    reader.Skip(type, inlineBool);
                    break;
            }
        }

        var required = new RequiredFields();
        if (columnOrdinal.HasValue) required.Add(1);
        if (descending.HasValue) required.Add(2);
        if (nullsFirst.HasValue) required.Add(3);
        required.Validate(ParquetRequiredFields.SortingColumn);
        return new ParquetSortingColumn(columnOrdinal.GetValueOrDefault(), descending.GetValueOrDefault(), nullsFirst.GetValueOrDefault());
    }

    static int ReadColumns(ref CompactProtocolReader reader, CompactProtocolType wireType,
        ParquetFileMetadata metadata, int rowGroupOrdinal, IParquetBufferPool bufferPool)
    {
        var (count, elementType) = reader.ReadListHeader(wireType);
        if (elementType != CompactProtocolType.Struct)
            throw new CorruptParquetException("Expected row group columns to be encoded as a list of structs.");
        if (count > reader.Remaining)
            throw new CorruptParquetException($"Column count {count} exceeds remaining input bytes.");
        if (count > (uint)metadata.ColumnCount)
            throw new CorruptParquetException(
                $"Column count {count} exceeds file schema column count {metadata.ColumnCount}.");

        var columnCount = checked((int)count);
        var columnChunks = metadata.ColumnChunkStorage;
        if (columnCount > columnChunks.Length - metadata.ColumnChunkCount)
            throw new CorruptParquetException("Column chunk metadata exceeds allocated row group capacity.");

        for (var i = 0; i < columnCount; i++)
            columnChunks[metadata.ColumnChunkCount++] = ReadColumn(ref reader, elementType, metadata, rowGroupOrdinal, i,
                bufferPool);

        return columnCount;
    }

    static ParquetColumnChunkInfo ReadColumn(ref CompactProtocolReader reader, CompactProtocolType wireType,
        ParquetFileMetadata metadata,
        int rowGroupOrdinal, int expectedColumnOrdinal, IParquetBufferPool bufferPool)
    {
        var dataPageOffset = 0UL;
        var dictionaryPageOffset = 0UL;
        var totalCompressedSize = 0UL;
        var totalUncompressedSize = 0UL;
        var valueCount = 0UL;
        var columnIndexOffset = 0UL;
        var columnIndexLength = 0U;
        var offsetIndexOffset = 0UL;
        var offsetIndexLength = 0U;
        var bloomFilterOffset = 0UL;
        var bloomFilterLength = 0U;
        var compression = CompressionKind.None;
        var physicalType = (ParquetPhysicalType?)null;
        var encodings = default(ParquetColumnChunkEncodings);
        var statistics = default(EncodedStatistics);
        var geospatialOffset = 0;
        var geospatialLength = 0;

        reader.BeginStruct(wireType);

        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
        {
            switch (fieldId)
            {
                case 2:
                    // The deprecated file_offset; the pages are located by the column metadata.
                    _ = reader.ReadI64AsU64(type);
                    break;
                case 3:
                    ReadColumnMetadata(ref reader, type, metadata, ref physicalType, ref compression, ref dataPageOffset,
                        ref dictionaryPageOffset, ref totalCompressedSize, ref totalUncompressedSize, ref valueCount,
                        ref encodings, ref statistics, ref geospatialOffset, ref geospatialLength, ref bloomFilterOffset, ref bloomFilterLength,
                        expectedColumnOrdinal, bufferPool);
                    break;
                case 4:
                    offsetIndexOffset = reader.ReadI64AsU64(type);
                    break;
                case 5:
                    offsetIndexLength = reader.ReadI32AsU32(type);
                    break;
                case 6:
                    columnIndexOffset = reader.ReadI64AsU64(type);
                    break;
                case 7:
                    columnIndexLength = reader.ReadI32AsU32(type);
                    break;
                default:
                    reader.Skip(type, inlineBool);
                    break;
            }
        }

        if (!physicalType.HasValue)
            new RequiredFields().Validate(ParquetRequiredFields.ColumnMetaData);

        return new ParquetColumnChunkInfo(rowGroupOrdinal, expectedColumnOrdinal, physicalType.GetValueOrDefault(), compression,
            valueCount, dataPageOffset, dictionaryPageOffset, totalCompressedSize, totalUncompressedSize,
            columnIndexOffset, columnIndexLength, offsetIndexOffset, offsetIndexLength, bloomFilterOffset,
            bloomFilterLength, encodings, statistics)
        { GeospatialStatisticsOffset = geospatialOffset, GeospatialStatisticsLength = geospatialLength };
    }

    static void ReadColumnMetadata(ref CompactProtocolReader reader, CompactProtocolType wireType,
        ParquetFileMetadata metadata,
        ref ParquetPhysicalType? physicalType, ref CompressionKind compression, ref ulong dataPageOffset,
        ref ulong dictionaryPageOffset, ref ulong totalCompressedSize, ref ulong totalUncompressedSize,
        ref ulong valueCount, ref ParquetColumnChunkEncodings encodings, ref EncodedStatistics statistics,
        ref int geospatialOffset, ref int geospatialLength,
        ref ulong bloomFilterOffset, ref uint bloomFilterLength, int expectedColumnOrdinal, IParquetBufferPool bufferPool)
    {
        var requiredFields = new RequiredFields();
        var sizeStatistics = default(SizeStatistics);
        reader.BeginStruct(wireType);
        while (reader.TryReadFieldHeader(out var fieldId, out var type, out var inlineBool))
        {
            requiredFields.Add(fieldId);
            switch (fieldId)
            {
                case 1:
                    physicalType = ReadPhysicalType(reader.ReadI32(type));
                    break;
                case 2:
                    encodings = ReadEncodings(ref reader, type);
                    break;
                case 3:
                    ReadAndValidatePath(ref reader, type, metadata, expectedColumnOrdinal, bufferPool);
                    break;
                case 4:
                    compression = ParquetThriftConversions.ReadCompression(reader.ReadI32(type));
                    break;
                case 5:
                    valueCount = reader.ReadI64AsU64(type);
                    break;
                case 6:
                    totalUncompressedSize = reader.ReadI64AsU64(type);
                    break;
                case 7:
                    totalCompressedSize = reader.ReadI64AsU64(type);
                    break;
                case 9:
                    dataPageOffset = reader.ReadI64AsU64(type);
                    break;
                case 11:
                    dictionaryPageOffset = reader.ReadI64AsU64(type);
                    break;
                case 12:
                    statistics = StatisticsThriftReader.Read(ref reader, type);
                    break;
                case 14:
                    bloomFilterOffset = reader.ReadI64AsU64(type);
                    break;
                case 15:
                    bloomFilterLength = reader.ReadI32AsU32(type);
                    break;
                case 16 when type == CompactProtocolType.Struct:
                    sizeStatistics = ReadSizeStatistics(ref reader, type);
                    break;
                case 17:
                    geospatialOffset = reader.Offset;
                    reader.SkipStruct(type);
                    geospatialLength = reader.Offset - geospatialOffset;
                    break;
                default:
                    reader.Skip(type, inlineBool);
                    break;
            }
        }
        requiredFields.Validate(ParquetRequiredFields.ColumnMetaData);
        var column = metadata.ColumnStorage[expectedColumnOrdinal];
        if (physicalType != column.PhysicalType)
            throw new CorruptParquetException(
                $"Column chunk physical type {physicalType} does not match schema column {expectedColumnOrdinal} physical type {column.PhysicalType}.");
        if (sizeStatistics.IsSet)
            sizeStatistics.Validate(column.MaxRepetitionLevel, column.MaxDefinitionLevel, column.PhysicalType);
    }

    // Values are consumed but not retained: only their presence and lengths matter here.
    static SizeStatistics ReadSizeStatistics(ref CompactProtocolReader reader, CompactProtocolType type)
    {
        var statistics = default(SizeStatistics);
        reader.BeginStruct(type);
        while (reader.TryReadFieldHeader(out var fieldId, out var fieldType, out var inlineBool))
        {
            if (fieldId == 1 && fieldType == CompactProtocolType.I64)
            {
                _ = reader.ReadI64(fieldType);
                statistics.HasUnencodedBytes = true;
            }
            else if (fieldId is 2 or 3 && fieldType == CompactProtocolType.List)
            {
                var (count, _) = reader.ReadListHeader(fieldType);
                if (count > reader.Remaining)
                    throw new CorruptParquetException("Size statistics histogram exceeds remaining input bytes.");
                // Thrift's generated list reader reads i64 elements regardless of the list element tag.
                for (var i = 0U; i < count; i++)
                    _ = reader.ReadI64(CompactProtocolType.I64);
                if (fieldId == 2) statistics.RepetitionCount = count;
                else statistics.DefinitionCount = count;
            }
            else
                reader.Skip(fieldType, inlineBool);
        }
        return statistics;
    }

    struct SizeStatistics
    {
        internal uint RepetitionCount;
        internal uint DefinitionCount;
        internal bool HasUnencodedBytes;
        internal readonly bool IsSet => RepetitionCount != 0 || DefinitionCount != 0 || HasUnencodedBytes;

        internal readonly void Validate(int repetition, int definition, ParquetPhysicalType physicalType)
        {
            ValidateHistogram(RepetitionCount, repetition, "Repetition");
            ValidateHistogram(DefinitionCount, definition, "Definition");
            if (HasUnencodedBytes && physicalType != ParquetPhysicalType.ByteArray)
                throw new CorruptParquetException($"Unencoded byte array data bytes does not support {physicalType}.");
        }

        static void ValidateHistogram(uint count, int maxLevel, string name)
        {
            if (count != 0 && count != (uint)maxLevel + 1)
                throw new CorruptParquetException(
                    $"{name} level histogram size mismatch, size: {count}, expected: {maxLevel + 1}.");
        }
    }

    static ParquetColumnChunkEncodings ReadEncodings(ref CompactProtocolReader reader,
        CompactProtocolType wireType)
    {
        var (count, elementType) = reader.ReadListHeader(wireType);
        if (elementType != CompactProtocolType.I32)
            throw new CorruptParquetException("Expected encoding ids to be encoded as I32 list elements.");
        if (count > reader.Remaining)
            throw new CorruptParquetException($"Encoding count {count} exceeds remaining input bytes.");
        if (count > ParquetColumnChunkEncodings.MaxCount)
            throw new CorruptParquetException(
                $"Encoding count {count} exceeds the supported maximum of {ParquetColumnChunkEncodings.MaxCount}.");

        var encodingCount = checked((int)count);
        var encodings = default(ParquetColumnChunkEncodings.EncodingBuffer);
        for (var i = 0; i < encodingCount; i++)
            encodings[i] = ParquetThriftConversions.ReadEncoding(reader.ReadI32(elementType));

        return new ParquetColumnChunkEncodings(encodings, encodingCount);
    }

    static void ReadAndValidatePath(ref CompactProtocolReader reader, CompactProtocolType wireType,
        ParquetFileMetadata metadata,
        int expectedColumnOrdinal, IParquetBufferPool bufferPool)
    {
        var (count, elementType) = reader.ReadListHeader(wireType);
        if (elementType != CompactProtocolType.Binary)
            throw new CorruptParquetException("Expected path_in_schema to be encoded as binary list elements.");
        if (count > reader.Remaining)
            throw new CorruptParquetException($"Path segment count {count} exceeds remaining input bytes.");
        if ((uint)expectedColumnOrdinal >= (uint)metadata.ColumnCount)
            throw new CorruptParquetException(
                $"Column chunk ordinal {expectedColumnOrdinal} is outside the file schema column count ({metadata.ColumnCount}).");

        var column = metadata.ColumnStorage[expectedColumnOrdinal];
        if (count != (uint)column.PathSegmentCount)
            throw new CorruptParquetException(
                $"Column chunk path has {count} segments, but schema column {expectedColumnOrdinal} has {column.PathSegmentCount}.");

        // Nodes only link to their parent, so list the path once instead of climbing from the leaf for each segment.
        ParquetBuffer rentedOrdinals = default;
        try
        {
            Span<int> pathOrdinals = column.PathSegmentCount <= 64
                ? stackalloc int[column.PathSegmentCount]
                : ParquetBuffer.AsSpan<int>(rentedOrdinals = Rent<int>(bufferPool, column.PathSegmentCount),
                    column.PathSegmentCount);
            var schemaNodes = metadata.SchemaNodeStorage;
            var nodeOrdinal = column.NodeOrdinal;
            for (var i = pathOrdinals.Length - 1; i >= 0; i--)
            {
                pathOrdinals[i] = nodeOrdinal;
                nodeOrdinal = schemaNodes[nodeOrdinal].ParentOrdinal;
            }

            foreach (var ordinal in pathOrdinals)
            {
                var actual = reader.ReadBinary(elementType);
                var node = schemaNodes[ordinal];
                var expected = metadata.FooterBytes.Slice(node.NameOffset, node.NameLength);
                if (!actual.SequenceEqual(expected))
                    throw new CorruptParquetException(
                        $"Column chunk path does not match schema column {expectedColumnOrdinal}.");
            }
        }
        finally
        {
            rentedOrdinals.Dispose();
        }
    }

    internal static ParquetPhysicalType ReadPhysicalType(int type)
        => type switch
        {
            0 => ParquetPhysicalType.Boolean,
            1 => ParquetPhysicalType.Int32,
            2 => ParquetPhysicalType.Int64,
            3 => ParquetPhysicalType.Int96,
            4 => ParquetPhysicalType.Float,
            5 => ParquetPhysicalType.Double,
            6 => ParquetPhysicalType.ByteArray,
            7 => ParquetPhysicalType.FixedLenByteArray,
            < 0 => throw new CorruptParquetException($"Physical type '{type}' cannot be negative."),
            _ => throw new NotSupportedException($"Physical type '{type}' is not supported.")
        };

    static ParquetRepetition ReadRepetition(int repetition)
        => repetition switch
        {
            0 => ParquetRepetition.Required,
            1 => ParquetRepetition.Optional,
            2 => ParquetRepetition.Repeated,
            _ => throw new NotSupportedException($"Repetition type '{repetition}' is not supported.")
        };

    static ParquetBuffer Rent<T>(IParquetBufferPool bufferPool, int count) where T : unmanaged
        => count == 0 ? default : bufferPool.Rent(checked((uint)(count * Unsafe.SizeOf<T>())));
}

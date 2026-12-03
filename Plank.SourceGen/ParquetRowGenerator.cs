using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Plank.SourceGen;

[Generator]
public sealed class ParquetRowGenerator : IIncrementalGenerator
{
    static readonly SymbolDisplayFormat EscapedFullyQualifiedTypeNameFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
            SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    static readonly DiagnosticDescriptor InvalidTarget = new(
        id: "PLANKGEN001",
        title: "Invalid [ParquetSchema] target",
        messageFormat: "Type '{0}' must be a non-generic class with at least one supported non-static property",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor UnsupportedPropertyType = new(
        id: "PLANKGEN002",
        title: "Unsupported schema column mapping",
        messageFormat: "Column '{0}' on schema '{1}' has unsupported row mapping for repetition '{2}' and physical type '{3}'",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor UnsupportedSchemaDeclaration = new(
        id: "PLANKGEN003",
        title: "Unsupported schema declaration",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor InvalidTypeHint = new(
        id: "PLANKGEN004",
        title: "Invalid schema column mapping",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor DuplicateSchemaColumn = new(
        id: "PLANKGEN005",
        title: "Duplicate schema column",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor InvalidSchemaPhysicalType = new(
        id: "PLANKGEN006",
        title: "Invalid schema physical type",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor InvalidSchemaRepetition = new(
        id: "PLANKGEN007",
        title: "Invalid schema repetition",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor MissingDateLogicalType = new(
        id: "PLANKGEN008",
        title: "Missing date logical type",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor MissingTimeLogicalType = new(
        id: "PLANKGEN009",
        title: "Missing time logical type",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor MissingTimestampLogicalType = new(
        id: "PLANKGEN010",
        title: "Missing timestamp logical type",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor LogicalPhysicalMismatch = new(
        id: "PLANKGEN011",
        title: "Logical and physical type mismatch",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor LogicalClrMismatch = new(
        id: "PLANKGEN012",
        title: "Logical and CLR type mismatch",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor InvalidLogicalTimeUnit = new(
        id: "PLANKGEN013",
        title: "Invalid logical time unit",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor InvalidDecimalDefinition = new(
        id: "PLANKGEN014",
        title: "Invalid decimal definition",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor DecimalPhysicalMismatch = new(
        id: "PLANKGEN015",
        title: "Decimal physical type mismatch",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor AllocatingValueNotAllowed = new(
        id: "PLANKGEN016",
        title: "Allocating schema value requires opt-in",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    static readonly DiagnosticDescriptor InvalidEncoding = new(
        id: "PLANKGEN017",
        title: "Invalid schema column encoding",
        messageFormat: "{0}",
        category: "Plank.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var schemaResults = context.SyntaxProvider.ForAttributeWithMetadataName(
                fullyQualifiedMetadataName: "Plank.Schema.ParquetSchemaAttribute",
                predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                transform: static (ctx, _) => Generate(
                    (INamedTypeSymbol)ctx.TargetSymbol, ctx.SemanticModel.Compilation))
            .WithTrackingName("SchemaResults");

        context.RegisterSourceOutput(schemaResults, static (sourceContext, result) => result.Emit(sourceContext));
    }

    static GenerationResult Generate(INamedTypeSymbol schemaType, Compilation compilation)
    {
        var location = schemaType.Locations.FirstOrDefault();
        if (schemaType.TypeKind != TypeKind.Class || schemaType.Arity != 0 || schemaType.ContainingType is not null)
        {
            if (schemaType.TypeKind != TypeKind.Class || schemaType.Arity != 0)
                return GenerationResult.Diagnostic(InvalidTarget, location, schemaType.Name);
            else
                return GenerationResult.Diagnostic(UnsupportedSchemaDeclaration, location,
                    $"Schema type '{schemaType.ToDisplayString()}' is declared inside another type. " +
                    "Declare [ParquetSchema] classes directly in a namespace or the global namespace.");
        }

        if (schemaType.IsFileLocal || schemaType.DeclaringSyntaxReferences.Any(static reference =>
                reference.GetSyntax() is TypeDeclarationSyntax declaration &&
                !declaration.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PartialKeyword)))
        {
            var reason = schemaType.IsFileLocal ? "is file-local" : "is not partial";
            return GenerationResult.Diagnostic(UnsupportedSchemaDeclaration,
                schemaType.Locations.FirstOrDefault(),
                $"Schema type '{schemaType.Name}' {reason}. Declare a non-file-local partial class or record.");
        }

        if (compilation is Microsoft.CodeAnalysis.CSharp.CSharpCompilation csharp &&
            csharp.LanguageVersion < Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp12)
        {
            return GenerationResult.Diagnostic(UnsupportedSchemaDeclaration,
                schemaType.Locations.FirstOrDefault(),
                $"Schema type '{schemaType.Name}' requires C# 12 or later for generated APIs. Set LangVersion to 12.0 or later.");
        }

        if (!ValidateDtoInheritance(schemaType, out var inheritanceError))
        {
            return GenerationResult.Diagnostic(UnsupportedSchemaDeclaration, location, inheritanceError);
        }

        foreach (var property in schemaType.GetMembers().OfType<IPropertySymbol>())
        {
            if (property.IsStatic || property.IsIndexer || property.ExplicitInterfaceImplementations.IsEmpty)
                continue;

            return GenerationResult.Diagnostic(UnsupportedSchemaDeclaration,
                property.Locations.FirstOrDefault(),
                $"Schema property '{property.Name}' explicitly implements an interface and cannot be a column. " +
                "Use an implicitly implemented property or a separate schema DTO.");
        }

        if (NestedParquetRowEmitter.TryGenerate(schemaType, compilation, location, out var nestedResult))
            return nestedResult;

        foreach (var property in schemaType.GetMembers().OfType<IPropertySymbol>())
        {
            if (property.IsStatic || property.IsIndexer || property.IsImplicitlyDeclared || property.GetMethod is not null)
                continue;

            return GenerationResult.Diagnostic(UnsupportedSchemaDeclaration,
                property.Locations.FirstOrDefault(), MissingGetterMessage(property));
        }

        if (!TryExtractColumns(schemaType, out var columns, out var extractError))
        {
            if (extractError.Length == 0)
            {
                return GenerationResult.Diagnostic(UnsupportedSchemaDeclaration, location,
                    $"Schema type '{schemaType.Name}' does not declare any supported non-static properties.");
            }

            return GenerationResult.Diagnostic(InvalidTypeHint, location, extractError);
        }

        if (!AllowsAllocatingValues(schemaType))
        {
            foreach (var column in columns)
            {
                if (!IsStringClr(column.ClrTypeName))
                    continue;

                return GenerationResult.Diagnostic(AllocatingValueNotAllowed, location,
                    $"Column '{column.Name}' uses string, which allocates during UTF-8 conversion. " +
                    "Set [ParquetSchema(AllowAllocatingValues = true)] to opt in.");
            }
        }

        var schemaDiagnostics = ValidateSchemaColumns(columns);
        if (schemaDiagnostics.Length > 0)
            return GenerationResult.Diagnostics(schemaDiagnostics.Select(diagnostic =>
                GenerationDiagnostic.Create(diagnostic.Descriptor, location, diagnostic.Message)));

        var mappedColumns = ImmutableArray.CreateBuilder<MappedColumn>(columns.Length);
        foreach (var column in columns)
        {
            if (!TryMapColumn(column, out var mapped))
            {
                return GenerationResult.Diagnostic(
                    UnsupportedPropertyType,
                    location,
                    column.Name,
                    schemaType.Name,
                    column.Repetition,
                    column.PhysicalType);
            }
            mappedColumns.Add(mapped);
        }

        var source = BuildSource(schemaType, columns, mappedColumns.ToImmutable());
        return GenerationResult.Source(GetHintName(schemaType), source);
    }

    internal static bool ValidateDtoInheritance(INamedTypeSymbol type, out string error)
    {
        if (type.TypeKind == TypeKind.Class &&
            type.BaseType is { SpecialType: not SpecialType.System_Object } baseType)
        {
            error = $"Schema DTO type '{type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString()}' " +
                $"inherits from '{baseType.ToDisplayString()}'. " +
                "Schema DTOs must not inherit from a custom base class. " +
                "Declare the properties directly on a plain DTO instead.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    internal static string GetHintName(INamedTypeSymbol schemaType)
    {
        var typeName = schemaType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        using var sha256 = SHA256.Create();
        var hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(typeName));
        const string hex = "0123456789abcdef";
        var builder = new StringBuilder(hash.Length * 2 + ".SchemaApi.g.cs".Length);
        for (var i = 0; i < hash.Length; i++)
            builder.Append(hex[hash[i] >> 4]).Append(hex[hash[i] & 0xf]);
        return builder.Append(".SchemaApi.g.cs").ToString();
    }

    static string BuildSource(INamedTypeSymbol schemaType, ImmutableArray<SchemaColumn> schemaColumns,
        ImmutableArray<MappedColumn> columns)
    {
        var rowSizePlan = CreateRowSizePlan(schemaColumns.Select(static column =>
            new RowSizeColumn(column.PhysicalType, column.ClrTypeName, column.TypeLength, column.IsValueType)));
        var namespaceName = GetNamespaceName(schemaType.ContainingNamespace);
        var rowTypeName = namespaceName is null
            ? $"global::{EscapeIdentifier(schemaType.Name)}"
            : $"global::{namespaceName}.{EscapeIdentifier(schemaType.Name)}";
        var names = new GeneratedMemberNames(schemaType);
        var builder = SourceBuilder.Rent();
        builder.AppendLine("// <auto-generated />");
        builder.AppendLine("#nullable enable");
        if (namespaceName is not null)
        {
            builder.Append("namespace ").Append(namespaceName).AppendLine(";");
            builder.AppendLine();
        }

        builder.Append(GetAccessibilityKeyword(schemaType.DeclaredAccessibility))
            .Append(schemaType.IsRecord ? " partial record class " : " partial class ")
            .Append(EscapeIdentifier(schemaType.Name)).AppendLine();
        builder.AppendLine("{");
        builder.Append("    public static global::Plank.Schema.ParquetSchema ").Append(names.Root("Schema"))
            .AppendLine(" { get; } = new([");
        for (var i = 0; i < schemaColumns.Length; i++)
        {
            var schemaColumn = schemaColumns[i];
            builder.Append("        global::Plank.Schema.ColumnDefinition.Leaf(").Append(StringLiteral(schemaColumn.Name))
                .Append(", global::Plank.Schema.ParquetPhysicalType.").Append(schemaColumn.PhysicalType)
                .Append(", ").Append(GetColumnOptionsExpression(schemaColumn));
            if (schemaColumn.LogicalType is { } logicalType)
                builder.Append(", ").Append(GetLogicalTypeExpression(logicalType));
            if (schemaColumn.ConverterTypeName is { } converterTypeName)
                builder.Append(", converter: new ").Append(converterTypeName).Append("()");
            if (schemaColumn.FieldId is { } fieldId)
                builder.Append(") with { FieldId = ").Append(fieldId).Append(" },");
            else
                builder.Append("),");
            builder.AppendLine();
        }
        builder.AppendLine("    ]);");
        builder.AppendLine();
        builder.Append("    public delegate global::System.ReadOnlySpan<byte> ").Append(names.Root("Route")).Append('(')
            .Append(rowTypeName)
            .AppendLine(" row, global::Plank.IParquetBufferPool bufferPool, out global::Plank.ParquetBuffer? allocation);");
        builder.AppendLine();
        builder.Append("    public static ").Append(names.Root("DatasetWriter")).Append(" " + names.Root("CreateDatasetWriter") + "<TFile>(")
            .Append(names.Root("Route"))
            .AppendLine(" route, TFile[] files, global::Plank.Dataset.DatasetWriterOptions? options = null)");
        builder.AppendLine("        where TFile : class, global::Plank.Reading.IParquetReadSource, global::Plank.Writing.IParquetWriteSource");
        builder.AppendLine("        => new(route ?? throw new global::System.ArgumentNullException(nameof(route)),");
        builder.AppendLine("            files ?? throw new global::System.ArgumentNullException(nameof(files)),");
        builder.AppendLine("            options ?? global::Plank.Dataset.DatasetWriterOptions.Default);");
        builder.AppendLine();
        builder.Append("    public static ").Append(names.Root("DatasetWriter")).Append(" " + names.Root("CreateDatasetWriter") + "<TFile>(")
            .Append(names.Root("Route"))
            .AppendLine(" route, global::Plank.Dataset.DatasetFilePath filePath, TFile[] files, global::Plank.Dataset.DatasetWriterOptions? options = null)");
        builder.AppendLine("        where TFile : class, global::Plank.Writing.IParquetWriteSource");
        builder.AppendLine("        => new(route ?? throw new global::System.ArgumentNullException(nameof(route)),");
        builder.AppendLine("            filePath ?? throw new global::System.ArgumentNullException(nameof(filePath)),");
        builder.AppendLine("            files ?? throw new global::System.ArgumentNullException(nameof(files)),");
        builder.AppendLine("            options ?? global::Plank.Dataset.DatasetWriterOptions.Default);");
        builder.AppendLine();
        builder.Append("    public static ").Append(names.Root("Writer"))
            .AppendLine(" " + names.Root("CreateRowWriter") + "(global::Plank.Writing.RowGroupWriter rowGroupWriter, global::Plank.Writing.ParquetWriterOptions? options = null)");
        builder.AppendLine("        => new(rowGroupWriter, options ?? global::Plank.Writing.ParquetWriterOptions.Default);");
        builder.AppendLine();
        builder.AppendLine("    public static " + names.Root("PipelineWriter") + " " + names.Root("CreateRowWriter") + "(global::System.IO.Stream stream, global::Plank.Writing.ParquetWriterOptions? options = null)");
        builder.AppendLine("        => new(stream, options ?? global::Plank.Writing.ParquetWriterOptions.Default);");
        builder.AppendLine();
        builder.AppendLine("    public static " + names.Root("PipelineWriter") + " " + names.Root("CreateRowWriter") + "<TFile>(global::Plank.Writing.ParquetFilePath filePath, TFile file, global::Plank.Writing.ParquetWriterOptions? options = null)");
        builder.AppendLine("        where TFile : class, global::Plank.Writing.IParquetWriteSource");
        builder.AppendLine("        => new(file, filePath ?? throw new global::System.ArgumentNullException(nameof(filePath)), options ?? global::Plank.Writing.ParquetWriterOptions.Default);");
        builder.AppendLine();
        builder.AppendLine("    public static " + names.Root("PipelineWriter") + " " + names.Root("CreateRowWriter") + "(global::System.IO.Stream stream, global::System.Action<int>? onFlush, global::Plank.Writing.ParquetWriterOptions? options = null)");
        builder.AppendLine("        => new(stream, onFlush, options ?? global::Plank.Writing.ParquetWriterOptions.Default);");
        builder.AppendLine();
        builder.AppendLine("    public static " + names.Root("PipelineWriter") + " " + names.Root("CreateRowWriter") + "(global::System.IO.Stream stream, uint maxParallelism, global::Plank.Writing.ParquetWriterOptions? options = null)");
        builder.AppendLine("        => new(stream, maxParallelism, options ?? global::Plank.Writing.ParquetWriterOptions.Default);");
        builder.AppendLine();
        builder.AppendLine("    public static " + names.Root("PipelineWriter") + " " + names.Root("CreateRowWriter") + "(global::System.IO.Stream stream, uint maxParallelism, global::System.Action<int>? onFlush, global::Plank.Writing.ParquetWriterOptions? options = null)");
        builder.AppendLine("        => new(stream, maxParallelism, onFlush, options ?? global::Plank.Writing.ParquetWriterOptions.Default);");
        builder.AppendLine();
        builder.AppendLine("    public static " + names.Root("RowReader") + " " + names.Root("CreateRowReader") + "(global::System.IO.Stream stream, " + names.Root("Projection") + " projection = default, global::Plank.RowApi.RowReaderOptions? options = null, global::Plank.Reading.ParquetSchemaEvolutionOptions? schemaEvolution = null)");
        builder.AppendLine("        => new(stream, projection, options ?? global::Plank.RowApi.RowReaderOptions.Default, schemaEvolution);");
        builder.AppendLine();
        builder.AppendLine("    public static " + names.Root("RowReader") + " " + names.Root("CreateRowReader") + "(global::Plank.Reading.IParquetReadSource source, " + names.Root("Projection") + " projection = default, global::Plank.RowApi.RowReaderOptions? options = null, global::Plank.Reading.ParquetSchemaEvolutionOptions? schemaEvolution = null)");
        builder.AppendLine("        => new(source, projection, options ?? global::Plank.RowApi.RowReaderOptions.Default, schemaEvolution);");
        builder.AppendLine();
        builder.Append("    public static ").Append(names.Root("Reader"))
            .AppendLine(" " + names.Root("CreateReader") + "(global::System.IO.Stream stream, global::Plank.Reading.Logical.ParquetReaderOptions? options = null, global::Plank.Reading.Logical.ParquetPagePruner? pagePruner = null)");
        builder.Append("        => new(").Append(names.Root("Schema")).AppendLine(".CreateReader(stream, options, pagePruner));");
        builder.AppendLine();
        builder.Append("    public static ").Append(names.Root("Reader"))
            .AppendLine(" " + names.Root("CreateReader") + "(global::Plank.Reading.IParquetReadSource source, global::Plank.Reading.Logical.ParquetReaderOptions? options = null, global::Plank.Reading.Logical.ParquetPagePruner? pagePruner = null)");
        builder.Append("        => new(").Append(names.Root("Schema")).AppendLine(".CreateReader(source, options, pagePruner));");
        builder.AppendLine();
        AppendColumnReader(builder, names, columns, names.Root("Schema"), names.Root("Reader"));
        builder.AppendLine();
        AppendRowApiProjection(builder, names, columns);
        builder.AppendLine();
        AppendRowApiColumnDescriptors(builder, names, columns, names.Root("Schema"));
        builder.AppendLine();
        builder.AppendLine("    public static " + names.Root("SchemaWriter") + " " + names.Root("CreateWriter") + "(global::System.IO.Stream stream, global::Plank.Writing.ParquetWriterOptions? options = null)");
        builder.AppendLine("        => new(stream, options ?? global::Plank.Writing.ParquetWriterOptions.Default);");
        builder.AppendLine();
        builder.AppendLine("    public sealed class " + names.Root("SchemaWriter") + " : global::System.IDisposable");
        builder.AppendLine("    {");
        builder.AppendLine("        readonly global::Plank.Writing.ParquetWriter " + names.Helper("_writer") + ";");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("SchemaWriter") + "(global::System.IO.Stream stream, global::Plank.Writing.ParquetWriterOptions options)");
        builder.AppendLine("        {");
        builder.AppendLine("            _ = stream ?? throw new global::System.ArgumentNullException(nameof(stream));");
        builder.AppendLine("            _ = options ?? throw new global::System.ArgumentNullException(nameof(options));");
        builder.Append("            " + names.Helper("_writer") + " = ").Append(names.Root("Schema")).AppendLine(".CreateWriter(stream, options);");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        public " + names.Root("RowGroup") + " StartRowGroup()");
        builder.AppendLine("            => new(" + names.Helper("_writer") + ".StartRowGroup());");
        builder.AppendLine();
        builder.AppendLine("        public void Reset(global::System.IO.Stream stream)");
        builder.AppendLine("            => " + names.Helper("_writer") + ".Reset(stream);");
        builder.AppendLine();
        builder.AppendLine("        public void CloseFile()");
        builder.AppendLine("            => " + names.Helper("_writer") + ".CloseFile();");
        builder.AppendLine();
        builder.AppendLine("        public void Dispose()");
        builder.AppendLine("            => " + names.Helper("_writer") + ".Dispose();");
        builder.AppendLine("    }");
        builder.AppendLine();
        builder.AppendLine("    public sealed class " + names.Root("RowGroup"));
        builder.AppendLine("    {");
        builder.AppendLine("        readonly global::Plank.Writing.RowGroupWriter " + names.Helper("_rowGroupWriter") + ";");
        for (var i = 0; i < columns.Length; i++)
            builder.Append("        readonly global::Plank.Writing.SerializedColumn<")
                .Append(columns[i].ClrTypeName).Append("> ")
                .Append(names.Get("buffer:" + columns[i].PropertyName, "_" + columns[i].PropertyName)).AppendLine(";");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("RowGroup") + "(global::Plank.Writing.RowGroupWriter rowGroupWriter)");
        builder.AppendLine("        {");
        builder.AppendLine("            " + names.Helper("_rowGroupWriter") + " = rowGroupWriter ?? throw new global::System.ArgumentNullException(nameof(rowGroupWriter));");
        for (var i = 0; i < columns.Length; i++)
            builder.Append("            ").Append(names.Get("buffer:" + columns[i].PropertyName, "_" + columns[i].PropertyName)).Append(" = rowGroupWriter.CreateSerializedColumn<")
                .Append(columns[i].ClrTypeName).Append(">(").Append(names.Root("Schema")).Append(".LeafColumns[")
                .Append(i).Append("]);").AppendLine();
        builder.AppendLine("        }");
        builder.AppendLine();
        for (var i = 0; i < columns.Length; i++)
        {
            builder.Append("        public global::Plank.Writing.SerializedColumn<")
                .Append(columns[i].ClrTypeName).Append("> ")
                .Append(EscapeIdentifier(columns[i].PropertyName)).Append(" => ").Append(names.Get("buffer:" + columns[i].PropertyName, "_" + columns[i].PropertyName)).AppendLine(";");
            if (i < columns.Length - 1)
                builder.AppendLine();
        }
        builder.AppendLine();
        builder.AppendLine("        public void " + names.Get("row-group:Write", "Write") + "<T>(global::Plank.Writing.SerializedColumn<T> serialized)");
        builder.AppendLine("            => " + names.Helper("_rowGroupWriter") + ".Write(serialized);");
        builder.AppendLine("    }");
        builder.AppendLine();
        builder.Append("    public struct ").AppendLine(names.Root("Writer"));
        builder.AppendLine("    {");
        builder.AppendLine("        readonly global::Plank.RowApi.RowGroupWriterCore<" + names.Root("BufferSlot") + "> " + names.Helper("_core") + ";");

        builder.AppendLine();
        builder.Append("        internal ").Append(names.Root("Writer"))
            .AppendLine("(global::Plank.Writing.RowGroupWriter rowGroupWriter, global::Plank.Writing.ParquetWriterOptions options)");
        builder.AppendLine("        {");
        builder.AppendLine("            _ = options ?? throw new global::System.ArgumentNullException(nameof(options));");
        builder.AppendLine("            var slot = new " + names.Root("BufferSlot") + "(rowGroupWriter, options.RowApiInitialRowCapacity);");
        builder.AppendLine("            " + names.Helper("_core") + " = new global::Plank.RowApi.RowGroupWriterCore<" + names.Root("BufferSlot") + ">(rowGroupWriter, slot);");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        public " + names.Root("Row") + " GetRow()");
        builder.AppendLine("            => " + names.Helper("_core") + ".GetSlotForRow().GetRow();");
        builder.AppendLine();
        builder.AppendLine("        public void Write()");
        builder.AppendLine("            => " + names.Helper("_core") + ".Write();");
        builder.AppendLine("    }");
        builder.AppendLine();
        builder.AppendLine("    public sealed class " + names.Root("PipelineWriter") + " : global::Plank.RowApi.PipelineRowWriterBase<" + names.Root("BufferSlot") + ">");
        builder.AppendLine("    {");
        if (rowSizePlan.IsFixed)
            builder.AppendLine("        readonly int " + names.Helper("_rowsPerGroup") + ";");
        builder.AppendLine("        bool " + names.Helper("_rowPending") + ";");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("PipelineWriter") + "(global::System.IO.Stream stream, global::Plank.Writing.ParquetWriterOptions options)");
        builder.AppendLine("            : this(stream, options.RowApiMaxParallelism, null, options)");
        builder.AppendLine("        {");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("PipelineWriter") + "(global::Plank.Writing.IParquetWriteSource file, global::Plank.Writing.ParquetFilePath filePath, global::Plank.Writing.ParquetWriterOptions options)");
        builder.Append("            : base(file, filePath, ").Append(names.Root("Schema"))
            .Append(", options.RowApiMaxParallelism, null, options, options.RowApiInitialRowCapacity, ")
            .Append(StringLiteral($"Plank{schemaType.Name}RowApiWorker")).AppendLine(")");
        builder.AppendLine("        {");
        if (rowSizePlan.IsFixed)
            builder.Append("            " + names.Helper("_rowsPerGroup") + " = GetFixedRowsPerGroup(").Append(rowSizePlan.FixedSizeExpression).AppendLine(");");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("PipelineWriter") + "(global::System.IO.Stream stream, global::System.Action<int>? onFlush, global::Plank.Writing.ParquetWriterOptions options)");
        builder.AppendLine("            : this(stream, options.RowApiMaxParallelism, onFlush, options)");
        builder.AppendLine("        {");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("PipelineWriter") + "(global::System.IO.Stream stream, uint maxParallelism, global::Plank.Writing.ParquetWriterOptions options)");
        builder.AppendLine("            : this(stream, maxParallelism, null, options)");
        builder.AppendLine("        {");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("PipelineWriter") + "(global::System.IO.Stream stream, uint maxParallelism, global::System.Action<int>? onFlush, global::Plank.Writing.ParquetWriterOptions options)");
        builder.Append("            : base(stream, ").Append(names.Root("Schema"))
            .Append(", maxParallelism, onFlush, options, options.RowApiInitialRowCapacity, ")
            .Append(StringLiteral($"Plank{schemaType.Name}RowApiWorker")).AppendLine(")");
        builder.AppendLine("        {");
        if (rowSizePlan.IsFixed)
            builder.Append("            " + names.Helper("_rowsPerGroup") + " = GetFixedRowsPerGroup(").Append(rowSizePlan.FixedSizeExpression).AppendLine(");");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        protected override " + names.Root("BufferSlot") + " CreateSlot(global::Plank.Writing.ParquetWriter writer)");
        builder.AppendLine("            => new(writer, RowBatchSize);");
        builder.AppendLine();
        builder.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine("        public " + names.Root("Row") + " GetRow() => GetSlotForNextRow().GetRow();");
        RowCursorEmitter.AppendFactory(builder, names);
        builder.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine("        internal " + names.Root("BufferSlot") + " GetSlotForNextRow()");
        builder.AppendLine("        {");
        builder.AppendLine("            var slot = GetSlotForRow();");
        builder.AppendLine("            if (" + names.Helper("_rowPending") + ")");
        if (rowSizePlan.IsFixed)
            builder.AppendLine("                slot = CommitFixedRow(slot, " + names.Helper("_rowsPerGroup") + ");");
        else
            builder.Append("                slot = CommitVariableRow(slot, slot.GetRowSize(")
                .Append(rowSizePlan.FixedSizeExpression).AppendLine("));");
        builder.AppendLine("            else");
        builder.AppendLine("                " + names.Helper("_rowPending") + " = true;");
        builder.AppendLine("            return slot;");
        builder.AppendLine("        }");
        builder.AppendLine();
        RowAppendEmitter.AppendWriterMethod(builder, names, rowTypeName, rowSizePlan.IsFixed, rowSizePlan.FixedSizeExpression);
        builder.AppendLine();
        builder.AppendLine("        /// <summary>Writes the buffered rows and the Parquet footer.</summary>");
        builder.AppendLine("        /// <remarks>Do not call this after the writer or one of its row setters has thrown: a setter can fail part way through a row, so the file is dead. Dispose the writer instead; disposing never writes the footer.</remarks>");
        builder.AppendLine("        public void Complete()");
        builder.AppendLine("        {");
        builder.AppendLine("            if (" + names.Helper("_rowPending") + ")");
        builder.AppendLine("            {");
        builder.AppendLine("                var slot = GetSlotForRow();");
        if (rowSizePlan.IsFixed)
            builder.AppendLine("                CommitFixedRow(slot, " + names.Helper("_rowsPerGroup") + ");");
        else
            builder.Append("                CommitVariableRow(slot, slot.GetRowSize(")
                .Append(rowSizePlan.FixedSizeExpression).AppendLine("));");
        builder.AppendLine("                " + names.Helper("_rowPending") + " = false;");
        builder.AppendLine("            }");
        builder.AppendLine("            CompleteWriter();");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        public void Reset(global::System.IO.Stream stream)");
        builder.AppendLine("        {");
        builder.AppendLine("            ResetWriter(stream);");
        builder.AppendLine("            " + names.Helper("_rowPending") + " = false;");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine();
        builder.AppendLine("    /// <summary>Writes a partitioned dataset. After any exception, dispose this writer and discard the entire dataset; some files may still look valid.</summary>");
        builder.Append("    public sealed class ").Append(names.Root("DatasetWriter"))
            .Append(" : global::Plank.Dataset.DatasetWriterBase<").Append(rowTypeName)
            .AppendLine(">, global::System.IDisposable");
        builder.AppendLine("    {");
        builder.Append("        readonly ").Append(names.Root("Route")).AppendLine(" " + names.Helper("_route") + ";");
        builder.AppendLine();
        builder.Append("        internal ").Append(names.Root("DatasetWriter")).Append('(').Append(names.Root("Route"))
            .AppendLine(" route, global::Plank.Writing.IParquetWriteSource[] files, global::Plank.Dataset.DatasetWriterOptions options)");
        builder.Append("            : base(").Append(names.Root("Schema"))
            .AppendLine(", " + names.Root("s_rowApiColumns") + ", options.WriterOptions.RowApiInitialRowCapacity, files, options)");
        builder.AppendLine("        {");
        builder.AppendLine("            " + names.Helper("_route") + " = route;");
        builder.AppendLine("            InitializeSlots();");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.Append("        internal ").Append(names.Root("DatasetWriter")).Append('(').Append(names.Root("Route"))
            .AppendLine(" route, global::Plank.Dataset.DatasetFilePath filePath, global::Plank.Writing.IParquetWriteSource[] files, global::Plank.Dataset.DatasetWriterOptions options)");
        builder.Append("            : base(").Append(names.Root("Schema"))
            .AppendLine(", " + names.Root("s_rowApiColumns") + ", options.WriterOptions.RowApiInitialRowCapacity, files, filePath, options)");
        builder.AppendLine("        {");
        builder.AppendLine("            " + names.Helper("_route") + " = route;");
        builder.AppendLine("            InitializeSlots();");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.Append("        protected override void CopyRow(").Append(rowTypeName)
            .AppendLine(" row, int slotIndex, int rowIndex)");
        builder.AppendLine("        {");
        for (var i = 0; i < columns.Length; i++)
            builder.Append("            SetColumnValue<").Append(columns[i].ClrTypeName).Append(">(slotIndex, ")
                .Append(i).Append(", rowIndex, row.").Append(EscapeIdentifier(columns[i].PropertyName))
                .AppendLine(");");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.Append("        protected override global::System.ReadOnlySpan<byte> SelectPath(")
            .Append(rowTypeName)
            .AppendLine(" row, global::Plank.IParquetBufferPool bufferPool, out global::Plank.ParquetBuffer? allocation)");
        builder.AppendLine("            => " + names.Helper("_route") + "(row, bufferPool, out allocation);");
        builder.AppendLine();
        builder.AppendLine("        /// <summary>Queues a row. Any exception permanently faults the writer; dispose it and discard the dataset.</summary>");
        builder.AppendLine("        /// <param name=\"row\">The row to queue.</param>");
        builder.Append("        public void Queue(").Append(rowTypeName).AppendLine(" row)");
        builder.AppendLine("            => QueueRow(row);");
        builder.AppendLine();
        builder.AppendLine("        /// <summary>Completes the dataset, or after a fault releases resources without completing open parts or draining parked rows. Some files may still look valid; discard the entire dataset.</summary>");
        builder.AppendLine("        public void Dispose()");
        builder.AppendLine("            => DisposeDataset();");
        builder.AppendLine("    }");
        builder.AppendLine();
        AppendRowReader(builder, names, columns, names.Root("Schema"));
        builder.AppendLine();
        builder.AppendLine("    public sealed class " + names.Root("BufferSlot") + " : global::Plank.RowApi.RowBufferSlot");
        builder.AppendLine("    {");
        RowCursorEmitter.AppendSlotMembers(builder);
        for (var i = 0; i < columns.Length; i++)
            builder.Append("        internal ").Append(columns[i].ClrTypeName).Append("[] _column")
                .Append(i).AppendLine(" = null!;");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("BufferSlot") + "(global::Plank.Writing.RowGroupWriter rowGroupWriter, int rowCount)");
        builder.AppendLine("            : base(rowGroupWriter, " + names.Root("s_rowApiColumns") + ", rowCount)");
        builder.AppendLine("        {");
        builder.AppendLine("            RefreshBuffers();");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("BufferSlot") + "(global::Plank.Writing.ParquetWriter writer, int rowCount)");
        builder.AppendLine("            : base(writer, " + names.Root("s_rowApiColumns") + ", rowCount)");
        builder.AppendLine("        {");
        builder.AppendLine("            RefreshBuffers();");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine("        internal " + names.Root("Row") + " GetRow()");
        builder.AppendLine("        {");
        builder.AppendLine("            return new " + names.Root("Row") + "(Index, this);");
        builder.AppendLine("        }");
        if (!rowSizePlan.IsFixed)
        {
            builder.AppendLine();
            builder.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
            builder.AppendLine("        internal ulong GetRowSize(ulong fixedSizeBytes)");
            builder.AppendLine("            => GetRowSize(fixedSizeBytes, Index);");
            builder.AppendLine();
            builder.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
            builder.AppendLine("        internal ulong GetRowSize(ulong fixedSizeBytes, int index)");
            builder.AppendLine("        {");
            builder.AppendLine("            var size = fixedSizeBytes;");
            foreach (var columnIndex in rowSizePlan.VariableColumnIndices)
            {
                var column = schemaColumns[columnIndex];
                builder.Append("            size = checked(size + EstimateValueSize(")
                    .Append(UncheckedBufferElement($"_column{columnIndex}", "index"))
                    .Append(", global::Plank.Schema.ParquetPhysicalType.")
                    .Append(column.PhysicalType).Append(", ").Append(column.TypeLength).AppendLine("U));");
            }
            builder.AppendLine("            return size;");
            builder.AppendLine("        }");
        }
        RowAppendEmitter.AppendStoreRows(builder, rowTypeName, () =>
        {
            // One loop per column: each stores into a single array, reading that property from every row.
            for (var i = 0; i < columns.Length; i++)
            {
                var columnIndex = i;
                RowAppendEmitter.AppendLoop(builder, [$"_column{columnIndex}"], padding => builder.Append(padding)
                    .Append(RowAppendEmitter.StoreElement(0))
                    .Append(" = row.").Append(EscapeIdentifier(columns[columnIndex].PropertyName)).AppendLine(";"));
            }
        });
        builder.AppendLine();
        builder.AppendLine("        protected override void OnBuffersResized()");
        builder.AppendLine("            => RefreshBuffers();");
        builder.AppendLine();
        builder.AppendLine("        void RefreshBuffers()");
        builder.AppendLine("        {");
        for (var i = 0; i < columns.Length; i++)
            builder.Append("            _column").Append(i).Append(" = GetValues<")
                .Append(columns[i].ClrTypeName).Append(">(").Append(i).AppendLine(");");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine();
        AppendWriteRow(builder, names, columns);
        RowCursorEmitter.AppendCursor(builder, names,
            columns.Select(static column => column.ClrTypeName).ToArray(),
            () => AppendWriteProperties(builder, names, columns,
                i => $"global::System.Runtime.CompilerServices.Unsafe.Add(ref {names.Helper("_buffers")}._column{i}, {names.Helper("_index")})", names.Helper("_buffers") + "." + names.Helper("_ownerSlot")));
        builder.AppendLine("}");

        return SourceBuilder.Finish(builder);
    }

    static void AppendWriteRow(StringBuilder builder, GeneratedMemberNames names, ImmutableArray<MappedColumn> columns)
    {
        builder.AppendLine("    /// <summary>A writable view over the current row buffers.</summary>");
        builder.AppendLine("    /// <remarks>Use only until the writer advances, completes, resets, or is disposed.</remarks>");
        builder.AppendLine("    public readonly ref struct " + names.Root("Row"));
        builder.AppendLine("    {");
        builder.AppendLine("        readonly int " + names.Helper("_index") + ";");
        builder.AppendLine("        readonly " + names.Root("BufferSlot") + " " + names.Helper("_ownerSlot") + ";");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("Row") + "(int index, " + names.Root("BufferSlot") + " ownerSlot)");
        builder.AppendLine("        {");
        builder.AppendLine("            " + names.Helper("_index") + " = index;");
        builder.AppendLine("            " + names.Helper("_ownerSlot") + " = ownerSlot;");
        builder.AppendLine("        }");
        builder.AppendLine();
        AppendWriteProperties(builder, names, columns,
            i => UncheckedBufferElement($"{names.Helper("_ownerSlot")}._column{i}", names.Helper("_index")), names.Helper("_ownerSlot"));
        builder.AppendLine("    }");
    }

    static void AppendWriteProperties(
        StringBuilder builder,
        GeneratedMemberNames names,
        ImmutableArray<MappedColumn> columns,
        Func<int, string> element,
        string ownerSlot)
    {
        for (var i = 0; i < columns.Length; i++)
        {
            var bufferElement = element(i);
            builder.Append("        public ").Append(columns[i].ClrTypeName).Append(' ')
                .Append(EscapeIdentifier(columns[i].PropertyName)).AppendLine();
            builder.AppendLine("        {");
            builder.Append("            set => ").Append(bufferElement).AppendLine(" = value;");
            builder.AppendLine("        }");
            if (SupportsOwnerSetter(columns[i].ClrTypeName))
            {
                builder.AppendLine();
                if (columns[i].ClrTypeName.EndsWith("?", StringComparison.Ordinal))
                {
                    builder.Append("        public void ").Append(names.Get("setter:" + columns[i].PropertyName, "Set" + columns[i].PropertyName))
                        .Append("(global::System.Buffers.IMemoryOwner<byte>? owner)").AppendLine();
                    builder.AppendLine("        {");
                    builder.Append("            ").Append(bufferElement).Append(" = owner is null ? default(")
                        .Append(columns[i].ClrTypeName).Append(") : owner.Memory;").AppendLine();
                    builder.AppendLine("            if (owner is not null)");
                    builder.AppendLine("            {");
                    builder.Append("                ").Append(ownerSlot).AppendLine(".RegisterOwner(owner);");
                    builder.AppendLine("            }");
                    builder.AppendLine("        }");
                }
                else
                {
                    builder.Append("        public void ").Append(names.Get("setter:" + columns[i].PropertyName, "Set" + columns[i].PropertyName))
                        .Append("(global::System.Buffers.IMemoryOwner<byte> owner)").AppendLine();
                    builder.AppendLine("        {");
                    builder.AppendLine("            global::System.ArgumentNullException.ThrowIfNull(owner);");
                    builder.Append("            ").Append(bufferElement).AppendLine(" = owner.Memory;");
                    builder.Append("            ").Append(ownerSlot).AppendLine(".RegisterOwner(owner);");
                    builder.AppendLine("        }");
                }
            }
            if (i < columns.Length - 1)
                builder.AppendLine();
        }
    }

    static string UncheckedBufferElement(string bufferExpression, string indexExpression)
        => $"global::System.Runtime.CompilerServices.Unsafe.Add(ref global::System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference({bufferExpression}), {indexExpression})";

    static bool TryMapColumn(SchemaColumn column, out MappedColumn mapped)
    {
        if (column.Repetition == "Repeated")
        {
            mapped = default;
            return false;
        }

        if (!IsSupportedMapping(column, column.ClrTypeName))
        {
            mapped = default;
            return false;
        }

        // This is a source member name, already validated by the C# compiler. Sanitizing it
        // changes legal Unicode identifiers and makes generated row access target another member.
        mapped = new MappedColumn(column.Name, column.RowPropertyName, column.ClrTypeName, column.ConverterTypeName is not null);
        return true;
    }

    static void AppendRowApiColumnDescriptors(StringBuilder builder, GeneratedMemberNames names, ImmutableArray<MappedColumn> columns,
        string schemaMemberName)
    {
        for (var i = 0; i < columns.Length; i++)
        {
            builder.Append("    static readonly global::Plank.RowApi.RowApiColumnDescriptor<")
                .Append(columns[i].ClrTypeName).Append("> ")
                .Append(names.Helper(GetRowApiColumnFieldName(columns[i].PropertyName)))
                .Append(" = new(").Append(StringLiteral(columns[i].PropertyName))
                .Append(", ").Append(schemaMemberName).Append(".LeafColumns[").Append(i).AppendLine("]);");
        }
        builder.AppendLine();
        builder.AppendLine("    static readonly global::Plank.RowApi.RowApiColumnDescriptor[] " + names.Root("s_rowApiColumns") + " = [");
        for (var i = 0; i < columns.Length; i++)
            builder.Append("        ").Append(names.Helper(GetRowApiColumnFieldName(columns[i].PropertyName))).AppendLine(",");
        builder.AppendLine("    ];");
    }

    static void AppendColumnReader(StringBuilder builder, GeneratedMemberNames names, ImmutableArray<MappedColumn> columns,
        string schemaMemberName, string readerTypeName)
    {
        builder.Append("    public sealed class ").Append(readerTypeName)
            .AppendLine(" : global::System.IDisposable");
        builder.AppendLine("    {");
        builder.AppendLine("        readonly global::Plank.Reading.Logical.ParquetReader " + names.Helper("_reader") + ";");
        builder.AppendLine();
        builder.Append("        internal ").Append(readerTypeName)
            .AppendLine("(global::Plank.Reading.Logical.ParquetReader reader)");
        builder.AppendLine("            => " + names.Helper("_reader") + " = reader ?? throw new global::System.ArgumentNullException(nameof(reader));");
        builder.AppendLine();
        builder.AppendLine("        public global::Plank.Schema.ParquetSchema Schema => " + names.Helper("_reader") + ".Schema;");
        builder.AppendLine();
        builder.AppendLine("        public global::Plank.Reading.Logical.ParquetFileMetadata Metadata => " + names.Helper("_reader") + ".Metadata;");
        builder.AppendLine();
        builder.AppendLine("        public " + names.Root("ReadRowGroupCollection") + " RowGroups => new(" + names.Helper("_reader") + ".RowGroups);");
        builder.AppendLine();
        builder.AppendLine("        public void Reset(global::System.IO.Stream stream, global::Plank.Reading.Logical.ParquetPagePruner? pagePruner = null)");
        builder.AppendLine("            => " + names.Helper("_reader") + ".Reset(stream, pagePruner);");
        builder.AppendLine();
        builder.AppendLine("        public void Reset(global::Plank.Reading.IParquetReadSource source, global::Plank.Reading.Logical.ParquetPagePruner? pagePruner = null)");
        builder.AppendLine("            => " + names.Helper("_reader") + ".Reset(source, pagePruner);");
        builder.AppendLine();
        builder.AppendLine("        public void Dispose()");
        builder.AppendLine("            => " + names.Helper("_reader") + ".Dispose();");
        builder.AppendLine("    }");
        builder.AppendLine();
        builder.AppendLine("    public readonly struct " + names.Root("ReadRowGroupCollection"));
        builder.AppendLine("    {");
        builder.AppendLine("        readonly global::Plank.Reading.Logical.RowGroupCollection " + names.Helper("_rowGroups") + ";");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("ReadRowGroupCollection") + "(global::Plank.Reading.Logical.RowGroupCollection rowGroups)");
        builder.AppendLine("            => " + names.Helper("_rowGroups") + " = rowGroups;");
        builder.AppendLine();
        builder.AppendLine("        public int Count => " + names.Helper("_rowGroups") + ".Count;");
        builder.AppendLine();
        builder.AppendLine("        public " + names.Root("ReadRowGroup") + " this[int index] => new(" + names.Helper("_rowGroups") + "[index]);");
        builder.AppendLine();
        builder.AppendLine("        public Enumerator GetEnumerator()");
        builder.AppendLine("            => new(" + names.Helper("_rowGroups") + ".GetEnumerator());");
        builder.AppendLine();
        builder.AppendLine("        public struct Enumerator");
        builder.AppendLine("        {");
        builder.AppendLine("            global::Plank.Reading.Logical.RowGroupCollection.Enumerator _inner;");
        builder.AppendLine();
        builder.AppendLine("            internal Enumerator(global::Plank.Reading.Logical.RowGroupCollection.Enumerator inner)");
        builder.AppendLine("                => _inner = inner;");
        builder.AppendLine();
        builder.AppendLine("            public " + names.Root("ReadRowGroup") + " Current => new(_inner.Current);");
        builder.AppendLine();
        builder.AppendLine("            public bool MoveNext()");
        builder.AppendLine("                => _inner.MoveNext();");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine();
        builder.AppendLine("    public readonly struct " + names.Root("ReadRowGroup"));
        builder.AppendLine("    {");
        builder.AppendLine("        readonly global::Plank.Reading.Logical.RowGroup " + names.Helper("_rowGroup") + ";");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("ReadRowGroup") + "(global::Plank.Reading.Logical.RowGroup rowGroup)");
        builder.AppendLine("            => " + names.Helper("_rowGroup") + " = rowGroup;");
        builder.AppendLine();
        builder.AppendLine("        public int Index => " + names.Helper("_rowGroup") + ".Index;");
        builder.AppendLine();
        builder.AppendLine("        public ulong MetadataOffset => " + names.Helper("_rowGroup") + ".MetadataOffset;");
        builder.AppendLine();
        builder.AppendLine("        public ulong ColumnChunkOffset => " + names.Helper("_rowGroup") + ".ColumnChunkOffset;");
        builder.AppendLine();
        builder.AppendLine("        public ulong RowCount => " + names.Helper("_rowGroup") + ".RowCount;");
        for (var i = 0; i < columns.Length; i++)
        {
            builder.AppendLine();
            if (IsUtf8ByteArrayClr(columns[i].ClrTypeName) ||
                IsStringClr(columns[i].ClrTypeName) ||
                (IsGuidClr(columns[i].ClrTypeName) && !columns[i].HasConverter))
            {
                builder.Append("        public global::Plank.Reading.Logical.RowGroupColumn<byte> ")
                    .Append(columns[i].PropertyName)
                    .Append("Column => " + names.Helper("_rowGroup") + ".Column<byte>(").Append(schemaMemberName).Append(".LeafColumns[")
                    .Append(i).AppendLine("]);");
            }
            else
            {
                builder.Append("        public global::Plank.Reading.Logical.RowGroupColumn<")
                    .Append(columns[i].ClrTypeName).Append("> ").Append(columns[i].PropertyName)
                    .Append("Column => " + names.Helper("_rowGroup") + ".Column<").Append(columns[i].ClrTypeName)
                    .Append(">(").Append(schemaMemberName).Append(".LeafColumns[").Append(i).AppendLine("]);");
            }
        }
        builder.AppendLine("    }");
    }

    static void AppendRowApiProjection(StringBuilder builder, GeneratedMemberNames names, ImmutableArray<MappedColumn> columns)
    {
        builder.AppendLine("    public readonly struct " + names.Root("Projection"));
        builder.AppendLine("    {");
        builder.AppendLine("        readonly global::Plank.RowApi.RowApiColumnDescriptor[]? " + names.Helper("_columns") + ";");
        builder.AppendLine();
        builder.AppendLine("        " + names.Root("Projection") + "(global::Plank.RowApi.RowApiColumnDescriptor[] columns)");
        builder.AppendLine("            => " + names.Helper("_columns") + " = columns;");
        builder.AppendLine();
        builder.AppendLine("        internal global::Plank.RowApi.RowApiColumnDescriptor[]? " + names.Get("projection:Columns", "Columns") + " => " + names.Helper("_columns") + ";");
        builder.AppendLine();
        builder.AppendLine("        public static " + names.Root("Projection") + " " + names.Get("projection:All", "All") + " => default;");
        builder.AppendLine();
        builder.AppendLine("        public static " + names.Root("Projection") + " " + names.Get("projection:None", "None") + " { get; } = new([]);");
        for (var i = 0; i < columns.Length; i++)
        {
            builder.AppendLine();
            builder.Append("        public static " + names.Root("Projection") + " ").Append(EscapeIdentifier(columns[i].PropertyName))
                .Append(" { get; } = new([")
                .Append(names.Helper(GetRowApiColumnFieldName(columns[i].PropertyName))).AppendLine("]);");
        }
        builder.AppendLine();
        builder.AppendLine("        public static " + names.Root("Projection") + " operator |(" + names.Root("Projection") + " left, " + names.Root("Projection") + " right)");
        builder.AppendLine("        {");
        builder.AppendLine("            if (left." + names.Helper("_columns") + " is null || right." + names.Helper("_columns") + " is null)");
        builder.AppendLine("                return " + names.Get("projection:All", "All") + ";");
        builder.AppendLine("            if (left." + names.Helper("_columns") + ".Length == 0)");
        builder.AppendLine("                return right;");
        builder.AppendLine("            if (right." + names.Helper("_columns") + ".Length == 0)");
        builder.AppendLine("                return left;");
        builder.AppendLine();
        builder.AppendLine("            var combined = new global::Plank.RowApi.RowApiColumnDescriptor[left." + names.Helper("_columns") + ".Length + right." + names.Helper("_columns") + ".Length];");
        builder.AppendLine("            left." + names.Helper("_columns") + ".CopyTo(combined, 0);");
        builder.AppendLine("            right." + names.Helper("_columns") + ".CopyTo(combined, left." + names.Helper("_columns") + ".Length);");
        builder.AppendLine("            return new " + names.Root("Projection") + "(combined);");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
    }

    static void AppendRowReader(StringBuilder builder, GeneratedMemberNames names, ImmutableArray<MappedColumn> columns, string schemaMemberName)
    {
        builder.AppendLine("    public sealed class " + names.Root("RowReader") + " : global::System.IDisposable");
        builder.AppendLine("    {");
        builder.AppendLine("        readonly global::Plank.RowApi.RowReaderCore " + names.Helper("_core") + ";");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("RowReader") + "(global::System.IO.Stream stream, " + names.Root("Projection") + " projection, global::Plank.RowApi.RowReaderOptions options, global::Plank.Reading.ParquetSchemaEvolutionOptions? schemaEvolution)");
        builder.AppendLine("        {");
        builder.Append("            " + names.Helper("_core") + " = new global::Plank.RowApi.RowReaderCore(stream, ").Append(schemaMemberName)
            .AppendLine(", " + names.Root("s_rowApiColumns") + ", projection." + names.Get("projection:Columns", "Columns") + ", options, schemaEvolution);");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("RowReader") + "(global::Plank.Reading.IParquetReadSource source, " + names.Root("Projection") + " projection, global::Plank.RowApi.RowReaderOptions options, global::Plank.Reading.ParquetSchemaEvolutionOptions? schemaEvolution)");
        builder.AppendLine("        {");
        builder.Append("            " + names.Helper("_core") + " = new global::Plank.RowApi.RowReaderCore(source, ").Append(schemaMemberName)
            .AppendLine(", " + names.Root("s_rowApiColumns") + ", projection." + names.Get("projection:Columns", "Columns") + ", options, schemaEvolution);");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        public Enumerator GetEnumerator()");
        builder.AppendLine("            => new(this);");
        builder.AppendLine();
        builder.AppendLine("        public void Reset(global::System.IO.Stream stream, " + names.Root("Projection") + " projection = default, global::Plank.Reading.ParquetSchemaEvolutionOptions? schemaEvolution = null)");
        builder.AppendLine("            => " + names.Helper("_core") + ".Reset(stream, projection." + names.Get("projection:Columns", "Columns") + ", schemaEvolution);");
        builder.AppendLine();
        builder.AppendLine("        public void Reset(global::Plank.Reading.IParquetReadSource source, " + names.Root("Projection") + " projection = default, global::Plank.Reading.ParquetSchemaEvolutionOptions? schemaEvolution = null)");
        builder.AppendLine("            => " + names.Helper("_core") + ".Reset(source, projection." + names.Get("projection:Columns", "Columns") + ", schemaEvolution);");
        builder.AppendLine();
        builder.AppendLine("        public readonly struct Enumerator : global::System.IDisposable");
        builder.AppendLine("        {");
        builder.AppendLine("            readonly " + names.Root("RowReader") + " " + names.Helper("_reader") + ";");
        builder.AppendLine();
        builder.AppendLine("            internal Enumerator(" + names.Root("RowReader") + " reader)");
        builder.AppendLine("                => " + names.Helper("_reader") + " = reader ?? throw new global::System.ArgumentNullException(nameof(reader));");
        builder.AppendLine();
        builder.AppendLine("            public " + names.Root("ReadRow") + " Current => " + names.Helper("_reader") + ".Current;");
        builder.AppendLine();
        builder.AppendLine("            public bool MoveNext()");
        builder.AppendLine("                => " + names.Helper("_reader") + ".MoveNext();");
        builder.AppendLine();
        builder.AppendLine("            public void Dispose()");
        builder.AppendLine("            {");
        builder.AppendLine("            }");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        public " + names.Root("ReadRow") + " Current");
        builder.AppendLine("        {");
        builder.AppendLine("            get");
        builder.AppendLine("            {");
        builder.AppendLine("                " + names.Helper("_core") + ".ThrowIfNotPositioned();");
        builder.AppendLine("                return new " + names.Root("ReadRow") + "(" + names.Helper("_core") + ");");
        builder.AppendLine("            }");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        public bool MoveNext()");
        builder.AppendLine("            => " + names.Helper("_core") + ".MoveNext();");
        builder.AppendLine();
        builder.AppendLine("        public void Dispose()");
        builder.AppendLine("            => " + names.Helper("_core") + ".Dispose();");
        builder.AppendLine("    }");
        builder.AppendLine();
        AppendReadRow(builder, names, columns);
    }

    static void AppendReadRow(StringBuilder builder, GeneratedMemberNames names, ImmutableArray<MappedColumn> columns)
    {
        builder.AppendLine("    public readonly ref struct " + names.Root("ReadRow"));
        builder.AppendLine("    {");
        builder.AppendLine("        readonly global::Plank.RowApi.RowReaderCore " + names.Helper("_core") + ";");
        builder.AppendLine();
        builder.AppendLine("        internal " + names.Root("ReadRow") + "(global::Plank.RowApi.RowReaderCore core)");
        builder.AppendLine("            => " + names.Helper("_core") + " = core;");
        builder.AppendLine();
        for (var i = 0; i < columns.Length; i++)
        {
            var propertyName = columns[i].PropertyName;
            var descriptorName = names.Helper(GetRowApiColumnFieldName(propertyName));
            if (IsStringClr(columns[i].ClrTypeName))
            {
                builder.Append("        public ").Append(columns[i].ClrTypeName).Append(' ')
                    .Append(EscapeIdentifier(propertyName)).AppendLine();
                builder.AppendLine("        {");
                builder.AppendLine("            get");
                builder.AppendLine("            {");
                builder.Append("                var value = " + names.Helper("_core") + ".GetCurrentBinary(").Append(descriptorName)
                    .AppendLine(");");
                builder.AppendLine("                if (value.IsNull)");
                builder.AppendLine("                    return null!;");
                builder.AppendLine("                return global::System.Text.Encoding.UTF8.GetString(value.Value);");
                builder.AppendLine("            }");
                builder.AppendLine("        }");
            }
            else if (IsGuidClr(columns[i].ClrTypeName) && !columns[i].HasConverter)
            {
                builder.Append("        public ").Append(columns[i].ClrTypeName).Append(' ')
                    .Append(EscapeIdentifier(propertyName)).AppendLine();
                builder.AppendLine("        {");
                builder.AppendLine("            get");
                builder.AppendLine("            {");
                builder.Append("                var value = " + names.Helper("_core") + ".GetCurrentBinary(").Append(descriptorName)
                    .AppendLine(");");
                if (columns[i].ClrTypeName.EndsWith("?", StringComparison.Ordinal))
                    builder.AppendLine("                return value.IsNull ? null : new global::System.Guid(value.Value, bigEndian: true);");
                else
                    // A missing column materialized as its default has an empty value.
                    builder.AppendLine("                return value.Value.IsEmpty ? default : new global::System.Guid(value.Value, bigEndian: true);");
                builder.AppendLine("            }");
                builder.AppendLine("        }");
            }
            else if (IsUtf8ByteArrayClr(columns[i].ClrTypeName))
            {
                builder.Append("        public global::Plank.RowApi.RowReaderBinaryValue ")
                    .Append(EscapeIdentifier(propertyName)).AppendLine();
                builder.Append("            => " + names.Helper("_core") + ".GetCurrentBinary(").Append(descriptorName)
                    .AppendLine(");");
            }
            else
            {
                builder.Append("        public ref ").Append(columns[i].ClrTypeName).Append(' ')
                    .Append(EscapeIdentifier(propertyName)).AppendLine();
                builder.Append("            => ref " + names.Helper("_core") + ".GetCurrent<").Append(columns[i].ClrTypeName).Append(">(")
                    .Append(i).AppendLine(");");
            }
            if (i < columns.Length - 1)
                builder.AppendLine();
        }
        builder.AppendLine("    }");
    }

    internal static bool IsSupportedMapping(SchemaColumn column, string clrType)
    {
        if (column.ConverterTypeName is not null)
            return true;

        if (column.Repetition == "Optional")
            return column.PhysicalType switch
            {
                "Boolean" => clrType is "bool" or "bool?",
                "Int32" => clrType is
                    "byte" or "byte?"
                    or "ushort" or "ushort?"
                    or "int" or "int?"
                    or "uint" or "uint?"
                    or "global::System.DateOnly" or "global::System.DateOnly?"
                    or "decimal" or "decimal?",
                "Int64" => clrType is
                    "long" or "long?"
                    or "ulong" or "ulong?"
                    or "global::System.DateTime" or "global::System.DateTime?"
                    or "global::System.DateTimeOffset" or "global::System.DateTimeOffset?"
                    or "global::System.TimeOnly" or "global::System.TimeOnly?"
                    or "decimal" or "decimal?",
                "Float" => clrType is "float" or "float?",
                "Double" => clrType is "double" or "double?",
                "ByteArray" => clrType is
                    "byte[]" or "byte[]?"
                    or "string" or "string?"
                    or "global::System.ReadOnlyMemory<byte>" or "global::System.ReadOnlyMemory<byte>?"
                    or "decimal" or "decimal?",
                "FixedLenByteArray" => (clrType is "global::System.Guid" or "global::System.Guid?" or "decimal" or "decimal?") ||
                    IsAdditionalFixedBinaryMapping(column, clrType),
                _ => false
            };

        return column.PhysicalType switch
        {
            "Boolean" => clrType == "bool",
            "Int32" => clrType is "byte" or "ushort" or "int" or "uint" or "global::System.DateOnly" or "decimal",
            "Int64" => clrType is
                "long" or "ulong"
                or "global::System.DateTime" or "global::System.DateTimeOffset" or "global::System.TimeOnly"
                or "decimal",
            "Float" => clrType == "float",
            "Double" => clrType == "double",
            "ByteArray" => clrType is "byte[]" or "string" or "global::System.ReadOnlyMemory<byte>" or "decimal",
            "FixedLenByteArray" => (clrType is "global::System.Guid" or "decimal") ||
                IsAdditionalFixedBinaryMapping(column, clrType),
            _ => false
        };
    }

    static bool IsSupportedClrType(string clrTypeName)
        => clrTypeName is
            "bool" or "bool?" or
            "byte" or "byte?" or
            "ushort" or "ushort?" or
            "int" or "int?" or
            "uint" or "uint?" or
            "long" or "long?" or
            "ulong" or "ulong?" or
            "float" or "float?" or
            "double" or "double?" or
            "decimal" or "decimal?" or
            "string" or "string?" or
            "byte[]" or "byte[]?" or
            "global::System.ReadOnlyMemory<byte>" or "global::System.ReadOnlyMemory<byte>?" or
            "global::System.DateOnly" or "global::System.DateOnly?" or
            "global::System.DateTime" or "global::System.DateTime?" or
            "global::System.DateTimeOffset" or "global::System.DateTimeOffset?" or
            "global::System.TimeOnly" or "global::System.TimeOnly?" or
            "global::System.Guid" or "global::System.Guid?";

    static bool IsAdditionalFixedBinaryMapping(SchemaColumn column, string clrType)
        => column.LogicalType?.Kind is "Float16" or "Interval" && IsUtf8ByteArrayClr(clrType);

    internal static string StringLiteral(string value)
        => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, quote: true);

    static string EscapeIdentifier(string value)
        => Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(value) ==
               Microsoft.CodeAnalysis.CSharp.SyntaxKind.None &&
           Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetContextualKeywordKind(value) ==
               Microsoft.CodeAnalysis.CSharp.SyntaxKind.None
            ? value
            : $"@{value}";

    static string? GetNamespaceName(INamespaceSymbol namespaceSymbol)
    {
        if (namespaceSymbol.IsGlobalNamespace)
            return null;

        var segments = new Stack<string>();
        for (var current = namespaceSymbol; !current.IsGlobalNamespace; current = current.ContainingNamespace)
            segments.Push(EscapeIdentifier(current.Name));
        return string.Join(".", segments);
    }

    static string GetRowApiColumnFieldName(string propertyName)
        => $"s_{propertyName}RowApiColumn";

    static string GetAccessibilityKeyword(Accessibility accessibility)
        => accessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Private => "private",
            Accessibility.Protected => "protected",
            Accessibility.ProtectedOrInternal => "protected internal",
            Accessibility.ProtectedAndInternal => "private protected",
            _ => "internal"
        };

    static bool SupportsOwnerSetter(string clrTypeName)
        => clrTypeName is "global::System.ReadOnlyMemory<byte>" or "global::System.ReadOnlyMemory<byte>?";

    static bool AllowsAllocatingValues(INamedTypeSymbol schemaType)
    {
        var attribute = schemaType.GetAttributes().FirstOrDefault(static attribute =>
            attribute.AttributeClass?.ToDisplayString() == "Plank.Schema.ParquetSchemaAttribute");
        if (attribute is null)
            return false;

        foreach (var argument in attribute.NamedArguments)
            if (argument.Key == "AllowAllocatingValues" && argument.Value.Value is true)
                return true;
        return false;
    }

    internal static string MissingGetterMessage(IPropertySymbol property)
        => $"Schema property '{property.ContainingType.Name}.{property.Name}' must have a getter to write its value.";

    static bool TryExtractColumns(INamedTypeSymbol schemaType, out ImmutableArray<SchemaColumn> columns, out string error)
    {
        error = string.Empty;
        var properties = schemaType.GetMembers()
            .OfType<IPropertySymbol>()
            .Where(static p => !p.IsStatic && !p.IsIndexer && !p.IsImplicitlyDeclared)
            .OrderBy(static p => p.Locations.FirstOrDefault()?.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(static p => p.Locations.FirstOrDefault()?.SourceSpan.Start ?? int.MaxValue)
            .ThenBy(static p => p.Name, StringComparer.Ordinal)
            .ToImmutableArray();

        if (properties.IsDefaultOrEmpty)
        {
            columns = default;
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<SchemaColumn>(properties.Length);
        foreach (var property in properties)
        {
            if (!TryExtractColumn(property, out var column, out error))
            {
                columns = default;
                return false;
            }

            builder.Add(column);
        }

        columns = builder.ToImmutable();
        return true;
    }

    static bool TryExtractColumn(IPropertySymbol property, out SchemaColumn column, out string error)
        => TryExtractColumn(property.Type, property.NullableAnnotation, property, out column, out error);

    // Both emitters use the same scalar mapping, overrides and validation. Collection elements supply
    // their element type and the declaring property; map elements have no declaring attribute.
    internal static bool TryExtractColumn(ITypeSymbol type, NullableAnnotation nullableAnnotation,
        IPropertySymbol? property, out SchemaColumn column, out string error)
    {
        error = string.Empty;
        column = default;

        ConverterSpec? converter = null;
        AttributeData? columnAttribute = null;
        if (property is not null)
        {
            foreach (var attribute in property.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() != "Plank.Schema.ParquetColumnAttribute")
                    continue;
                if (columnAttribute is not null)
                {
                    error = $"Property '{property.Name}' has multiple [ParquetColumn] attributes.";
                    return false;
                }
                columnAttribute = attribute;
            }
            if (columnAttribute is not null && !TryGetConverterSpec(property, columnAttribute, out converter, out error))
                return false;
        }

        string clrTypeName;
        string inferredPhysicalType;
        LogicalTypeSpec? inferredLogicalType;
        if (converter is null)
        {
            if (!TryNormalizeClrType(type, nullableAnnotation, out clrTypeName))
            {
                error = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) is
                    "global::System.Half" or "global::System.Half?"
                    ? $"Schema property '{property?.Name ?? "element"}' cannot map System.Half directly. " +
                      "Use byte[] or ReadOnlyMemory<byte> with a FLOAT16 logical type on FIXED_LEN_BYTE_ARRAY."
                    : $"Unsupported CLR type '{type.ToDisplayString()}' for schema property '{property?.Name ?? "element"}'.";
                return false;
            }

            if (!TryInferDefaults(clrTypeName, out inferredPhysicalType, out inferredLogicalType))
            {
                error = $"Could not infer parquet mapping for CLR type '{type.ToDisplayString()}' on property '{property?.Name ?? "element"}'.";
                return false;
            }
        }
        else
        {
            clrTypeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (!TryInferDefaults(converter.Value.PhysicalClrTypeName, out inferredPhysicalType,
                    out inferredLogicalType))
            {
                error = $"Converter '{converter.Value.TypeName}' uses unsupported physical CLR type " +
                    $"'{converter.Value.PhysicalClrTypeName}'.";
                return false;
            }
        }

        var columnName = property?.Name ?? "element";
        var physicalType = inferredPhysicalType;
        var logicalType = inferredLogicalType;
        int? fieldId = null;
        ImmutableArray<string> encodings = [];
        string? compression = null;
        int? compressionLevel = null;
        var bloomFilter = false;
        var bloomFilterFalsePositiveProbability = 0.01;
        var bloomFilterExpectedDistinctValueCount = 0U;
        var bloomFilterMaximumBytes = 128U * 1024 * 1024;
        if (columnAttribute is not null && !TryReadColumnOverrides(property!, columnAttribute, ref columnName, ref physicalType, ref logicalType, ref fieldId,
                ref encodings, ref compression, ref compressionLevel, ref bloomFilter,
                ref bloomFilterFalsePositiveProbability, ref bloomFilterExpectedDistinctValueCount,
                ref bloomFilterMaximumBytes, out error))
            return false;
        if (converter is not null && physicalType != inferredPhysicalType)
        {
            error = $"Converter '{converter.Value.TypeName}' uses physical CLR type " +
                $"'{converter.Value.PhysicalClrTypeName}', which maps to '{inferredPhysicalType}', not " +
                $"declared physical type '{physicalType}'.";
            return false;
        }
        if (columnName.Length == 0)
        {
            error = $"Property '{property?.Name ?? "element"}' has an empty parquet column name.";
            return false;
        }

        var repetition = IsNullableClrType(clrTypeName) ? "Optional" : "Required";
        column = new SchemaColumn(columnName, physicalType, repetition, clrTypeName, type.IsValueType,
            logicalType, property?.Name ?? "element", encodings,
            GetTypeLength(physicalType, converter?.PhysicalClrTypeName ?? clrTypeName, logicalType), converter?.TypeName,
            fieldId, compression, compressionLevel, bloomFilter, bloomFilterFalsePositiveProbability,
            bloomFilterExpectedDistinctValueCount, bloomFilterMaximumBytes);
        return true;
    }

    static bool TryGetConverterSpec(IPropertySymbol property, AttributeData columnAttribute, out ConverterSpec? converter, out string error)
    {
        converter = null;
        error = string.Empty;
        ITypeSymbol? converterTypeSymbol = null;
        foreach (var argument in columnAttribute.NamedArguments)
            if (argument.Key == "Converter")
                converterTypeSymbol = argument.Value.Value as ITypeSymbol;
        if (converterTypeSymbol is null)
            return true;
        if (converterTypeSymbol is not INamedTypeSymbol converterType || converterType.IsAbstract ||
            converterType.IsUnboundGenericType)
        {
            error = $"Property '{property.Name}' converter must be a non-abstract, closed class type.";
            return false;
        }

        var converterBase = FindConverterBase(converterType);
        if (converterBase is null)
        {
            error = $"Converter '{converterType.ToDisplayString()}' must derive from " +
                "ParquetValueConverter<TValue, TPhysical>.";
            return false;
        }

        var propertyValueType = property.Type is INamedTypeSymbol
        { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : property.Type;
        if (!SymbolEqualityComparer.Default.Equals(propertyValueType, converterBase.TypeArguments[0]))
        {
            error = $"Converter '{converterType.ToDisplayString()}' maps " +
                $"'{converterBase.TypeArguments[0].ToDisplayString()}', not property type " +
                $"'{propertyValueType.ToDisplayString()}'.";
            return false;
        }

        var physicalType = converterBase.TypeArguments[1];
        if (physicalType is INamedTypeSymbol
            { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
        {
            error = $"Converter '{converterType.ToDisplayString()}' physical CLR type must be non-nullable.";
            return false;
        }
        if (!physicalType.IsUnmanagedType ||
            !TryNormalizeClrType(physicalType, NullableAnnotation.NotAnnotated, out var physicalClrTypeName))
        {
            error = $"Converter '{converterType.ToDisplayString()}' uses unsupported physical CLR type " +
                $"'{physicalType.ToDisplayString()}'.";
            return false;
        }

        var sameAssembly = SymbolEqualityComparer.Default.Equals(
            converterType.ContainingAssembly, property.ContainingAssembly);
        var hasParameterlessConstructor = converterType.InstanceConstructors.Any(static constructor =>
            constructor.Parameters.Length == 0 && constructor.DeclaredAccessibility == Accessibility.Public) ||
            sameAssembly && converterType.InstanceConstructors.Any(static constructor =>
                constructor.Parameters.Length == 0 &&
                constructor.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal);
        if (!hasParameterlessConstructor)
        {
            error = $"Converter '{converterType.ToDisplayString()}' must have an accessible parameterless constructor.";
            return false;
        }

        converter = new ConverterSpec(
            converterType.ToDisplayString(EscapedFullyQualifiedTypeNameFormat), physicalClrTypeName);
        return true;
    }

    static INamedTypeSymbol? FindConverterBase(INamedTypeSymbol converterType)
    {
        for (var candidate = converterType.BaseType; candidate is not null; candidate = candidate.BaseType)
            if (candidate.OriginalDefinition.Name == "ParquetValueConverter" &&
                candidate.OriginalDefinition.Arity == 2 &&
                candidate.OriginalDefinition.ContainingNamespace.ToDisplayString() == "Plank.Schema")
                return candidate;
        return null;
    }

    static uint GetTypeLength(string physicalType, string clrTypeName, LogicalTypeSpec? logicalType)
    {
        if (physicalType != "FixedLenByteArray")
            return 0;
        if (IsGuidClr(clrTypeName))
            return 16;
        return logicalType?.Kind switch
        {
            "Decimal" when logicalType.Value.Precision > 0 => GetDecimalTypeLength(logicalType.Value.Precision.Value),
            "Float16" => 2,
            "Interval" => 12,
            _ => 0
        };
    }

    static bool TryReadColumnOverrides(IPropertySymbol property, AttributeData attribute, ref string columnName, ref string physicalType,
        ref LogicalTypeSpec? logicalType, ref int? fieldId, ref ImmutableArray<string> encodings,
        ref string? compression, ref int? compressionLevel, ref bool bloomFilter,
        ref double bloomFilterFalsePositiveProbability, ref uint bloomFilterExpectedDistinctValueCount,
        ref uint bloomFilterMaximumBytes, out string error)
    {
        error = string.Empty;
        for (var i = 0; i < attribute.ConstructorArguments.Length; i++)
        {
            var parameter = attribute.AttributeConstructor?.Parameters[i];
            var argument = attribute.ConstructorArguments[i];
            if (parameter?.Type.SpecialType == SpecialType.System_String)
            {
                if (argument.Value is string name)
                    columnName = name;
                continue;
            }

            if (parameter?.Type.TypeKind == TypeKind.Enum &&
                parameter.Type.ToDisplayString() == "Plank.Schema.ParquetPhysicalType")
            {
                if (!TryGetPhysicalTypeName(argument, out physicalType))
                {
                    error = $"Property '{property.Name}' declares an invalid ParquetPhysicalType override.";
                    return false;
                }
            }
        }

        int? precision = logicalType?.Precision;
        int? scale = logicalType?.Scale;
        foreach (var namedArgument in attribute.NamedArguments)
        {
            if (namedArgument.Key == "Encodings")
            {
                if (!TryGetEncodingNames(namedArgument.Value, out encodings))
                {
                    error = $"Property '{property.Name}' declares an invalid EncodingKind override.";
                    return false;
                }
                continue;
            }

            if (namedArgument.Key == "Compression")
            {
                if (!TryGetCompressionName(namedArgument.Value, out compression))
                {
                    error = $"Property '{property.Name}' declares an invalid CompressionKind override.";
                    return false;
                }
                continue;
            }

            if (namedArgument.Key == "CompressionLevel")
            {
                if (namedArgument.Value.Value is not int value)
                {
                    error = $"Property '{property.Name}' declares an invalid compression level.";
                    return false;
                }
                compressionLevel = value;
                continue;
            }

            if (namedArgument.Key == "Precision")
            {
                if (namedArgument.Value.Value is not int value)
                {
                    error = $"Property '{property.Name}' declares an invalid decimal precision.";
                    return false;
                }
                precision = value;
                continue;
            }

            if (namedArgument.Key == "Scale")
            {
                if (namedArgument.Value.Value is not int value)
                {
                    error = $"Property '{property.Name}' declares an invalid decimal scale.";
                    return false;
                }
                scale = value;
                continue;
            }

            if (namedArgument.Key == "LogicalType")
            {
                if (!TryGetLogicalTypeSpec(namedArgument.Value, logicalType, out logicalType))
                {
                    error = $"Property '{property.Name}' declares an invalid LogicalTypeKind override.";
                    return false;
                }
                continue;
            }

            if (namedArgument.Key == "FieldId")
            {
                if (namedArgument.Value.Value is not int value)
                {
                    error = $"Property '{property.Name}' declares an invalid field ID.";
                    return false;
                }
                fieldId = value;
            }

            if (namedArgument.Key == "BloomFilter" && namedArgument.Value.Value is bool enabled)
                bloomFilter = enabled;
            else if (namedArgument.Key == "BloomFilterFalsePositiveProbability" &&
                     namedArgument.Value.Value is double probability)
                bloomFilterFalsePositiveProbability = probability;
            else if (namedArgument.Key == "BloomFilterExpectedDistinctValueCount" &&
                     namedArgument.Value.Value is uint expectedDistinctValueCount)
                bloomFilterExpectedDistinctValueCount = expectedDistinctValueCount;
            else if (namedArgument.Key == "BloomFilterMaximumBytes" && namedArgument.Value.Value is uint maximumBytes)
                bloomFilterMaximumBytes = maximumBytes;
        }

        if (logicalType is { Kind: "Decimal" })
            logicalType = new LogicalTypeSpec("Decimal", precision: precision, scale: scale ?? 0);

        return true;
    }

    static bool TryGetEncodingNames(TypedConstant constant, out ImmutableArray<string> encodings)
    {
        if (constant.IsNull)
        {
            encodings = [];
            return true;
        }
        if (constant.Kind != TypedConstantKind.Array)
        {
            encodings = [];
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<string>(constant.Values.Length);
        for (var i = 0; i < constant.Values.Length; i++)
        {
            if (!TryGetEncodingName(constant.Values[i], out var encoding))
            {
                encodings = [];
                return false;
            }

            builder.Add(encoding);
        }

        encodings = builder.ToImmutable();
        return true;
    }

    static bool TryGetEncodingName(TypedConstant constant, out string encoding)
    {
        encoding = string.Empty;
        if (!TryGetEnumValue(constant, out var enumValue))
            return false;

        // These are EncodingKind's values, which are the Parquet format's wire values; 1 is unused.
        encoding = enumValue switch
        {
            0 => "Plain",
            2 => "PlainDictionary",
            3 => "Rle",
            4 => "BitPacked",
            5 => "DeltaBinaryPacked",
            6 => "DeltaLengthByteArray",
            7 => "DeltaByteArray",
            8 => "RleDictionary",
            9 => "ByteStreamSplit",
            10 => "Alp",
            _ => string.Empty
        };
        return encoding.Length > 0;
    }

    static bool TryGetCompressionName(TypedConstant constant, out string? compression)
    {
        compression = null;
        if (!TryGetEnumValue(constant, out var enumValue))
            return false;

        compression = enumValue switch
        {
            0 => "None",
            1 => "Snappy",
            2 => "Gzip",
            3 => "Zstd",
            4 => "Lz4",
            5 => "Brotli",
            6 => "Lz4Legacy",
            _ => null
        };
        return compression is not null;
    }

    static bool TryGetPhysicalTypeName(TypedConstant constant, out string physicalType)
    {
        physicalType = string.Empty;
        if (!TryGetEnumValue(constant, out var enumValue))
            return false;

        physicalType = enumValue switch
        {
            0 => "Boolean",
            1 => "Int32",
            2 => "Int64",
            3 => "Int96",
            4 => "Float",
            5 => "Double",
            6 => "ByteArray",
            7 => "FixedLenByteArray",
            _ => string.Empty
        };

        return physicalType.Length > 0;
    }

    static bool TryGetLogicalTypeSpec(TypedConstant constant, LogicalTypeSpec? inferredLogicalType,
        out LogicalTypeSpec? logicalType)
    {
        logicalType = null;
        if (!TryGetEnumValue(constant, out var enumValue))
            return false;

        logicalType = enumValue switch
        {
            0 => null,
            1 => new LogicalTypeSpec("String"),
            2 => new LogicalTypeSpec("Json"),
            3 => new LogicalTypeSpec("Uuid"),
            4 => ReuseInferredLogicalType(inferredLogicalType, "Date"),
            5 => ReuseInferredLogicalType(inferredLogicalType, "Time"),
            6 => ReuseInferredLogicalType(inferredLogicalType, "Timestamp"),
            7 => ReuseInferredLogicalType(inferredLogicalType, "Int"),
            8 => ReuseInferredLogicalType(inferredLogicalType, "Decimal"),
            9 => new LogicalTypeSpec("Enum"),
            10 => new LogicalTypeSpec("Bson"),
            11 => new LogicalTypeSpec("Float16"),
            12 => new LogicalTypeSpec("Interval"),
            13 => new LogicalTypeSpec("Geography"),
            14 => new LogicalTypeSpec("Geometry"),
            15 => new LogicalTypeSpec("Variant"),
            16 => new LogicalTypeSpec("Unknown"),
            _ => null
        };

        return enumValue is >= 0 and <= 16;
    }

    static LogicalTypeSpec ReuseInferredLogicalType(LogicalTypeSpec? inferredLogicalType, string kind)
        => inferredLogicalType is { } inferred && inferred.Kind == kind
            ? inferred
            : new LogicalTypeSpec(kind);

    static bool TryGetEnumValue(TypedConstant constant, out int value)
    {
        switch (constant.Value)
        {
            case byte byteValue:
                value = byteValue;
                return true;
            case sbyte sbyteValue:
                value = sbyteValue;
                return true;
            case short shortValue:
                value = shortValue;
                return true;
            case ushort ushortValue:
                value = ushortValue;
                return true;
            case int intValue:
                value = intValue;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    static bool TryInferDefaults(string clrTypeName, out string physicalType, out LogicalTypeSpec? logicalType)
    {
        logicalType = null;
        var nonNullableType = clrTypeName.TrimEnd('?');
        physicalType = nonNullableType switch
        {
            "bool" => "Boolean",
            "byte" => "Int32",
            "ushort" => "Int32",
            "int" => "Int32",
            "uint" => "Int32",
            "long" => "Int64",
            "ulong" => "Int64",
            "float" => "Float",
            "double" => "Double",
            "decimal" => "FixedLenByteArray",
            "string" => "ByteArray",
            "byte[]" => "ByteArray",
            "global::System.ReadOnlyMemory<byte>" => "ByteArray",
            "global::System.DateOnly" => "Int32",
            "global::System.DateTime" => "Int64",
            "global::System.DateTimeOffset" => "Int64",
            "global::System.TimeOnly" => "Int64",
            "global::System.Guid" => "FixedLenByteArray",
            _ => string.Empty
        };

        if (physicalType.Length == 0)
            return false;

        logicalType = nonNullableType switch
        {
            "byte" => new LogicalTypeSpec("Int", bitWidth: 8, isSigned: false),
            "ushort" => new LogicalTypeSpec("Int", bitWidth: 16, isSigned: false),
            "uint" => new LogicalTypeSpec("Int", bitWidth: 32, isSigned: false),
            "ulong" => new LogicalTypeSpec("Int", bitWidth: 64, isSigned: false),
            "global::System.DateOnly" => new LogicalTypeSpec("Date"),
            "global::System.TimeOnly" => new LogicalTypeSpec("Time", unit: "Micros", isAdjustedToUtc: false),
            "global::System.DateTime" => new LogicalTypeSpec("Timestamp", unit: "Micros", isAdjustedToUtc: true),
            "global::System.DateTimeOffset" => new LogicalTypeSpec("Timestamp", unit: "Micros", isAdjustedToUtc: true),
            "string" => new LogicalTypeSpec("String"),
            "global::System.Guid" => new LogicalTypeSpec("Uuid"),
            "decimal" => new LogicalTypeSpec("Decimal", scale: 0),
            _ => null
        };
        return true;
    }

    internal static string GetLogicalTypeExpression(LogicalTypeSpec logicalType)
        => logicalType.Kind switch
        {
            "Int" => $"new global::Plank.Schema.LogicalType.Int({logicalType.BitWidth.GetValueOrDefault()}, {ToBoolLiteral(logicalType.IsSigned)})",
            "Date" => "new global::Plank.Schema.LogicalType.Date()",
            "Time" => $"new global::Plank.Schema.LogicalType.Time(global::Plank.Schema.TimeUnit.{logicalType.Unit}, {ToBoolLiteral(logicalType.IsAdjustedToUtc)})",
            "Timestamp" => $"new global::Plank.Schema.LogicalType.Timestamp(global::Plank.Schema.TimeUnit.{logicalType.Unit}, {ToBoolLiteral(logicalType.IsAdjustedToUtc)})",
            "String" => "new global::Plank.Schema.LogicalType.String()",
            "Json" => "new global::Plank.Schema.LogicalType.Json()",
            "Bson" => "new global::Plank.Schema.LogicalType.Bson()",
            "Enum" => "new global::Plank.Schema.LogicalType.Enum()",
            "Uuid" => "new global::Plank.Schema.LogicalType.Uuid()",
            "Float16" => "new global::Plank.Schema.LogicalType.Float16()",
            "Interval" => "new global::Plank.Schema.LogicalType.Interval()",
            "Unknown" => "new global::Plank.Schema.LogicalType.Unknown()",
            "Variant" => "new global::Plank.Schema.LogicalType.Variant()",
            "Geometry" => "new global::Plank.Schema.LogicalType.Geometry()",
            "Geography" => "new global::Plank.Schema.LogicalType.Geography()",
            "Decimal" => $"new global::Plank.Schema.LogicalType.Decimal({logicalType.Precision.GetValueOrDefault()}, {logicalType.Scale.GetValueOrDefault()})",
            _ => "null!"
        };

    static string ToBoolLiteral(bool? value)
        => value == true ? "true" : "false";

    static bool IsNullableClrType(string clrTypeName)
        => clrTypeName.EndsWith("?", StringComparison.Ordinal);

    internal static ImmutableArray<SchemaDiagnostic> ValidateSchemaColumns(ImmutableArray<SchemaColumn> columns)
    {
        var diagnostics = ImmutableArray.CreateBuilder<SchemaDiagnostic>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < columns.Length; i++)
        {
            var column = columns[i];
            if (!seen.Add(column.Name))
                diagnostics.Add(new SchemaDiagnostic(DuplicateSchemaColumn,
                    $"Duplicate column name '{column.Name}' is not allowed."));

            if (!IsSupportedPhysicalType(column.PhysicalType))
                diagnostics.Add(new SchemaDiagnostic(InvalidSchemaPhysicalType,
                    $"Column '{column.Name}' has unsupported physical type '{column.PhysicalType}'."));

            if (!IsSupportedRepetition(column.Repetition))
                diagnostics.Add(new SchemaDiagnostic(InvalidSchemaRepetition,
                    $"Column '{column.Name}' has unsupported repetition '{column.Repetition}'."));

            for (var encodingIndex = 0; encodingIndex < column.Encodings.Length; encodingIndex++)
            {
                var encoding = column.Encodings[encodingIndex];
                if (!IsEncodingSupported(column.PhysicalType, encoding))
                    diagnostics.Add(new SchemaDiagnostic(InvalidEncoding,
                        $"Encoding '{encoding}' does not support physical type '{column.PhysicalType}' for column '{column.Name}'."));
                else if (IsDecimalClr(column.ClrTypeName) && column.PhysicalType == "ByteArray" &&
                    encoding is "DeltaByteArray" or "DeltaLengthByteArray")
                    diagnostics.Add(new SchemaDiagnostic(InvalidEncoding,
                        $"Encoding '{encoding}' requires a binary CLR carrier and cannot encode decimal column '{column.Name}'."));
            }

            if (column.BloomFilter)
            {
                if (double.IsNaN(column.BloomFilterFalsePositiveProbability) ||
                    double.IsInfinity(column.BloomFilterFalsePositiveProbability) ||
                    column.BloomFilterFalsePositiveProbability is <= 0 or >= 1)
                    diagnostics.Add(new SchemaDiagnostic(InvalidTypeHint,
                        $"Column '{column.Name}' Bloom filter probability must be finite, greater than zero and less than one."));
                var maximumBytes = column.BloomFilterMaximumBytes;
                if (maximumBytes is < 32 or > 128U * 1024 * 1024 ||
                    (maximumBytes & (maximumBytes - 1)) != 0)
                    diagnostics.Add(new SchemaDiagnostic(InvalidTypeHint,
                        $"Column '{column.Name}' Bloom filter maximum bytes must be a power of two between 32 and 134217728."));
                if (column.PhysicalType == "Boolean")
                    diagnostics.Add(new SchemaDiagnostic(InvalidTypeHint,
                        $"Column '{column.Name}' cannot use a Bloom filter with physical type 'Boolean'."));
            }

            ValidateLogicalType(column, diagnostics);
        }

        return diagnostics.ToImmutable();
    }

    static bool IsSupportedPhysicalType(string physicalType)
        => physicalType is "Boolean" or "Int32" or "Int64" or "Float" or "Double" or "ByteArray" or "Int96" or "FixedLenByteArray";

    static bool IsSupportedRepetition(string repetition)
        => repetition is "Unspecified" or "Required" or "Optional" or "Repeated";

    static bool IsEncodingSupported(string physicalType, string encoding)
        => encoding switch
        {
            "Plain" or "PlainDictionary" or "RleDictionary" => true,
            "Rle" => physicalType == "Boolean",
            "BitPacked" => false,
            "DeltaBinaryPacked" => physicalType is "Int32" or "Int64",
            "DeltaLengthByteArray" or "DeltaByteArray" => physicalType == "ByteArray",
            "ByteStreamSplit" => physicalType is "Int32" or "Int64" or "Float" or "Double" or "FixedLenByteArray",
            "Alp" => physicalType is "Float" or "Double",
            _ => false
        };

    static void ValidateLogicalType(SchemaColumn column, ImmutableArray<SchemaDiagnostic>.Builder diagnostics)
    {
        var logicalType = column.LogicalType;
        if (logicalType is null)
        {
            if (column.ConverterTypeName is null &&
                IsUnsignedIntClr(column.ClrTypeName, GetUnsignedBitWidth(column.ClrTypeName)))
                diagnostics.Add(new SchemaDiagnostic(LogicalClrMismatch,
                    $"Column '{column.Name}' uses an unsigned CLR integer and must declare logical type 'Int' with IsSigned=false."));
            if (column.ConverterTypeName is null && IsDateOnly(column.ClrTypeName))
                diagnostics.Add(new SchemaDiagnostic(MissingDateLogicalType,
                    $"Column '{column.Name}' uses DateOnly and must declare logical type 'Date'."));
            if (column.ConverterTypeName is null && IsTimeOnly(column.ClrTypeName))
                diagnostics.Add(new SchemaDiagnostic(MissingTimeLogicalType,
                    $"Column '{column.Name}' uses TimeOnly and must declare logical type 'Time'."));
            if (column.ConverterTypeName is null && IsTimestampClr(column.ClrTypeName))
                diagnostics.Add(new SchemaDiagnostic(MissingTimestampLogicalType,
                    $"Column '{column.Name}' uses DateTime/DateTimeOffset and must declare logical type 'Timestamp'."));
            if (IsDecimalClr(column.ClrTypeName))
                diagnostics.Add(new SchemaDiagnostic(InvalidDecimalDefinition,
                    $"Column '{column.Name}' uses decimal and must declare a decimal precision."));
            return;
        }

        switch (logicalType.Value.Kind)
        {
            case "Int":
                if (logicalType.Value.BitWidth is not (8 or 16 or 32 or 64))
                    diagnostics.Add(new SchemaDiagnostic(InvalidTypeHint,
                        $"Column '{column.Name}' logical type 'Int' requires bit width 8, 16, 32, or 64."));
                if (logicalType.Value.IsSigned != false)
                    diagnostics.Add(new SchemaDiagnostic(LogicalClrMismatch,
                        $"Column '{column.Name}' unsigned CLR type requires logical type 'Int' with IsSigned=false."));
                if (logicalType.Value.BitWidth is 8 or 16 or 32)
                {
                    if (column.PhysicalType != "Int32")
                        diagnostics.Add(new SchemaDiagnostic(LogicalPhysicalMismatch,
                            $"Column '{column.Name}' logical type 'Int({logicalType.Value.BitWidth},false)' requires physical type 'Int32'."));
                }
                else if (column.PhysicalType != "Int64")
                    diagnostics.Add(new SchemaDiagnostic(LogicalPhysicalMismatch,
                        $"Column '{column.Name}' logical type 'Int(64,false)' requires physical type 'Int64'."));
                if (column.ConverterTypeName is null &&
                    !IsUnsignedIntClr(column.ClrTypeName, logicalType.Value.BitWidth))
                    diagnostics.Add(new SchemaDiagnostic(LogicalClrMismatch,
                        $"Column '{column.Name}' logical type 'Int({logicalType.Value.BitWidth},false)' requires matching unsigned CLR type."));
                break;
            case "Date":
                if (column.PhysicalType != "Int32")
                    diagnostics.Add(new SchemaDiagnostic(LogicalPhysicalMismatch,
                        $"Column '{column.Name}' logical type 'Date' requires physical type 'Int32'."));
                if (column.ConverterTypeName is null && !IsDateOnly(column.ClrTypeName))
                    diagnostics.Add(new SchemaDiagnostic(LogicalClrMismatch,
                        $"Column '{column.Name}' logical type 'Date' requires CLR type DateOnly/DateOnly?."));
                break;
            case "Time":
                if (logicalType.Value.Unit is null || !IsTimeUnit(logicalType.Value.Unit))
                    diagnostics.Add(new SchemaDiagnostic(InvalidLogicalTimeUnit,
                        $"Column '{column.Name}' logical type 'Time' requires a valid unit (Millis/Micros/Nanos)."));
                if (logicalType.Value.Unit == "Millis")
                {
                    if (column.PhysicalType != "Int32")
                        diagnostics.Add(new SchemaDiagnostic(LogicalPhysicalMismatch,
                            $"Column '{column.Name}' logical type 'Time(Millis)' requires physical type 'Int32'."));
                }
                else if (column.PhysicalType != "Int64")
                    diagnostics.Add(new SchemaDiagnostic(LogicalPhysicalMismatch,
                        $"Column '{column.Name}' logical type 'Time({logicalType.Value.Unit})' requires physical type 'Int64'."));
                if (column.ConverterTypeName is null && !IsTimeOnly(column.ClrTypeName))
                    diagnostics.Add(new SchemaDiagnostic(LogicalClrMismatch,
                        $"Column '{column.Name}' logical type 'Time' requires CLR type TimeOnly/TimeOnly?."));
                break;
            case "Timestamp":
                if (logicalType.Value.Unit is null || !IsTimeUnit(logicalType.Value.Unit))
                    diagnostics.Add(new SchemaDiagnostic(InvalidLogicalTimeUnit,
                        $"Column '{column.Name}' logical type 'Timestamp' requires a valid unit (Millis/Micros/Nanos)."));
                if (column.PhysicalType != "Int64")
                    diagnostics.Add(new SchemaDiagnostic(LogicalPhysicalMismatch,
                        $"Column '{column.Name}' logical type 'Timestamp' requires physical type 'Int64'."));
                if (column.ConverterTypeName is null && !IsTimestampClr(column.ClrTypeName))
                    diagnostics.Add(new SchemaDiagnostic(LogicalClrMismatch,
                        $"Column '{column.Name}' logical type 'Timestamp' requires CLR type DateTime/DateTimeOffset (nullable allowed)."));
                break;
            case "String":
            case "Json":
            case "Bson":
            case "Enum":
            case "Geometry":
            case "Geography":
                if (column.PhysicalType != "ByteArray")
                    diagnostics.Add(new SchemaDiagnostic(LogicalPhysicalMismatch,
                        $"Column '{column.Name}' logical type '{logicalType.Value.Kind}' requires physical type 'ByteArray'."));
                if (column.ConverterTypeName is null &&
                    !IsUtf8ByteArrayClr(column.ClrTypeName) && !IsStringClr(column.ClrTypeName))
                    diagnostics.Add(new SchemaDiagnostic(LogicalClrMismatch,
                        $"Column '{column.Name}' logical type '{logicalType.Value.Kind}' requires CLR type string/string?/ReadOnlyMemory<byte>/ReadOnlyMemory<byte>?/byte[]/byte[]?."));
                break;
            case "Float16":
            case "Interval":
                if (column.PhysicalType != "FixedLenByteArray")
                    diagnostics.Add(new SchemaDiagnostic(LogicalPhysicalMismatch,
                        $"Column '{column.Name}' logical type '{logicalType.Value.Kind}' requires physical type 'FixedLenByteArray'."));
                if (!IsUtf8ByteArrayClr(column.ClrTypeName))
                    diagnostics.Add(new SchemaDiagnostic(LogicalClrMismatch,
                        $"Column '{column.Name}' logical type '{logicalType.Value.Kind}' requires CLR type ReadOnlyMemory<byte>/ReadOnlyMemory<byte>?/byte[]/byte[]?."));
                break;
            case "Unknown":
                if (column.Repetition != "Optional")
                    diagnostics.Add(new SchemaDiagnostic(LogicalClrMismatch,
                        $"Column '{column.Name}' logical type 'Unknown' requires a nullable CLR type."));
                break;
            case "Variant":
                diagnostics.Add(new SchemaDiagnostic(LogicalPhysicalMismatch,
                    $"Column '{column.Name}' logical type 'Variant' requires a runtime group schema."));
                break;
            case "Uuid":
                if (column.PhysicalType != "FixedLenByteArray")
                    diagnostics.Add(new SchemaDiagnostic(LogicalPhysicalMismatch,
                        $"Column '{column.Name}' logical type 'Uuid' requires physical type 'FixedLenByteArray'."));
                if (column.ConverterTypeName is null &&
                    !IsUtf8ByteArrayClr(column.ClrTypeName) && !IsGuidClr(column.ClrTypeName))
                    diagnostics.Add(new SchemaDiagnostic(LogicalClrMismatch,
                        $"Column '{column.Name}' logical type 'Uuid' requires CLR type Guid/Guid?/ReadOnlyMemory<byte>/ReadOnlyMemory<byte>?/byte[]/byte[]?."));
                break;
            case "Decimal":
                if (logicalType.Value.Precision is not int precision || precision <= 0)
                    diagnostics.Add(new SchemaDiagnostic(InvalidDecimalDefinition,
                        $"Column '{column.Name}' decimal precision must be positive."));
                if (logicalType.Value.Scale is not int scale || scale < 0)
                    diagnostics.Add(new SchemaDiagnostic(InvalidDecimalDefinition,
                        $"Column '{column.Name}' decimal scale must be non-negative."));
                if (logicalType.Value.Precision is int p && logicalType.Value.Scale is int s && s > p)
                    diagnostics.Add(new SchemaDiagnostic(InvalidDecimalDefinition,
                        $"Column '{column.Name}' decimal scale ({s}) must be <= precision ({p})."));
                if (column.PhysicalType is not ("Int32" or "Int64" or "FixedLenByteArray" or "ByteArray"))
                    diagnostics.Add(new SchemaDiagnostic(DecimalPhysicalMismatch,
                        $"Column '{column.Name}' logical type 'Decimal' is incompatible with physical type '{column.PhysicalType}'."));
                if (logicalType.Value.Precision is int decimalPrecision)
                {
                    if (column.PhysicalType == "Int32" && decimalPrecision > 9)
                        diagnostics.Add(new SchemaDiagnostic(DecimalPhysicalMismatch,
                            $"Column '{column.Name}' decimal precision {decimalPrecision} exceeds the maximum 9 for physical type 'Int32'."));
                    if (column.PhysicalType == "Int64" && decimalPrecision > 18)
                        diagnostics.Add(new SchemaDiagnostic(DecimalPhysicalMismatch,
                            $"Column '{column.Name}' decimal precision {decimalPrecision} exceeds the maximum 18 for physical type 'Int64'."));
                    if (column.PhysicalType == "FixedLenByteArray" && column.TypeLength > 0 &&
                        decimalPrecision > GetMaximumDecimalPrecision(column.TypeLength))
                        diagnostics.Add(new SchemaDiagnostic(DecimalPhysicalMismatch,
                            $"Column '{column.Name}' decimal precision {decimalPrecision} exceeds the capacity of its {column.TypeLength}-byte physical type."));
                    if (IsDecimalClr(column.ClrTypeName) && decimalPrecision > 29)
                        diagnostics.Add(new SchemaDiagnostic(InvalidDecimalDefinition,
                            $"Column '{column.Name}' decimal precision {decimalPrecision} exceeds the System.Decimal maximum of 29."));
                }
                if (IsDecimalClr(column.ClrTypeName) && logicalType.Value.Scale is int decimalScale && decimalScale > 28)
                    diagnostics.Add(new SchemaDiagnostic(InvalidDecimalDefinition,
                        $"Column '{column.Name}' decimal scale {decimalScale} exceeds the System.Decimal maximum of 28."));
                if (!IsDecimalClr(column.ClrTypeName) && !IsUtf8ByteArrayClr(column.ClrTypeName))
                    diagnostics.Add(new SchemaDiagnostic(LogicalClrMismatch,
                        $"Column '{column.Name}' logical type 'Decimal' requires CLR type decimal/decimal? or a binary CLR carrier."));
                break;
        }
    }

    static bool IsDateOnly(string clrType)
        => clrType is "global::System.DateOnly" or "global::System.DateOnly?";

    static bool IsTimeOnly(string clrType)
        => clrType is "global::System.TimeOnly" or "global::System.TimeOnly?";

    static bool IsUnsignedIntClr(string clrType, int? bitWidth)
        => (clrType, bitWidth) switch
        {
            ("byte", 8) or ("byte?", 8) => true,
            ("ushort", 16) or ("ushort?", 16) => true,
            ("uint", 32) or ("uint?", 32) => true,
            ("ulong", 64) or ("ulong?", 64) => true,
            _ => false
        };

    static int? GetUnsignedBitWidth(string clrType)
        => clrType switch
        {
            "byte" or "byte?" => 8,
            "ushort" or "ushort?" => 16,
            "uint" or "uint?" => 32,
            "ulong" or "ulong?" => 64,
            _ => null
        };

    static bool IsTimestampClr(string clrType)
        => clrType is
            "global::System.DateTime" or "global::System.DateTime?"
            or "global::System.DateTimeOffset" or "global::System.DateTimeOffset?";

    static bool IsUtf8ByteArrayClr(string clrType)
        => clrType is
            "byte[]" or "byte[]?" or
            "global::System.ReadOnlyMemory<byte>" or "global::System.ReadOnlyMemory<byte>?";

    static bool IsStringClr(string clrType)
        => clrType is "string" or "string?";

    static bool IsGuidClr(string clrType)
        => clrType is "global::System.Guid" or "global::System.Guid?";

    static bool IsDecimalClr(string clrType)
        => clrType is "decimal" or "decimal?";

    static uint GetDecimalTypeLength(int precision)
    {
        var bytes = Math.Ceiling(((precision / Math.Log10(2)) + 1) / 8);
        return checked((uint)bytes);
    }

    static int GetMaximumDecimalPrecision(uint typeLength)
    {
        var precision = Math.Floor(((double)typeLength * 8 - 1) * Math.Log10(2));
        return precision >= int.MaxValue ? int.MaxValue : checked((int)precision);
    }

    static bool IsTimeUnit(string unit)
        => unit is "Millis" or "Micros" or "Nanos";

    static bool TryNormalizeClrType(ITypeSymbol typeSymbol, NullableAnnotation nullableAnnotation, out string clrTypeName)
    {
        var isNullable = false;
        if (typeSymbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableType)
        {
            isNullable = true;
            typeSymbol = nullableType.TypeArguments[0];
        }

        clrTypeName = typeSymbol.SpecialType switch
        {
            SpecialType.System_Boolean => isNullable ? "bool?" : "bool",
            SpecialType.System_Byte => isNullable ? "byte?" : "byte",
            SpecialType.System_UInt16 => isNullable ? "ushort?" : "ushort",
            SpecialType.System_Int32 => isNullable ? "int?" : "int",
            SpecialType.System_UInt32 => isNullable ? "uint?" : "uint",
            SpecialType.System_Int64 => isNullable ? "long?" : "long",
            SpecialType.System_UInt64 => isNullable ? "ulong?" : "ulong",
            SpecialType.System_Single => isNullable ? "float?" : "float",
            SpecialType.System_Double => isNullable ? "double?" : "double",
            SpecialType.System_Decimal => isNullable ? "decimal?" : "decimal",
            SpecialType.System_String => nullableAnnotation == NullableAnnotation.Annotated ? "string?" : "string",
            _ => string.Empty
        };
        if (clrTypeName.Length > 0)
            return IsSupportedClrType(clrTypeName);

        if (typeSymbol is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte, Rank: 1 })
        {
            clrTypeName = nullableAnnotation == NullableAnnotation.Annotated ? "byte[]?" : "byte[]";
            return IsSupportedClrType(clrTypeName);
        }

        if (typeSymbol is INamedTypeSymbol namedType &&
            namedType.ContainingNamespace.ToDisplayString() == "System" &&
            namedType.Name == "ReadOnlyMemory" &&
            namedType.TypeArguments.Length == 1 &&
            namedType.TypeArguments[0].SpecialType == SpecialType.System_Byte)
        {
            clrTypeName = isNullable ? "global::System.ReadOnlyMemory<byte>?" : "global::System.ReadOnlyMemory<byte>";
            return IsSupportedClrType(clrTypeName);
        }

        var displayName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        clrTypeName = displayName switch
        {
            "global::System.DateOnly" => isNullable ? "global::System.DateOnly?" : "global::System.DateOnly",
            "global::System.DateTime" => isNullable ? "global::System.DateTime?" : "global::System.DateTime",
            "global::System.DateTimeOffset" => isNullable ? "global::System.DateTimeOffset?" : "global::System.DateTimeOffset",
            "global::System.TimeOnly" => isNullable ? "global::System.TimeOnly?" : "global::System.TimeOnly",
            "global::System.Guid" => isNullable ? "global::System.Guid?" : "global::System.Guid",
            _ => string.Empty
        };

        return clrTypeName.Length > 0 && IsSupportedClrType(clrTypeName);
    }

    internal static string GetColumnOptionsExpression(SchemaColumn column)
    {
        var builder = new StringBuilder();
        builder.Append("new global::Plank.Schema.ColumnOptions(global::Plank.Schema.ParquetRepetition.")
            .Append(column.Repetition);
        if (!column.Encodings.IsDefaultOrEmpty)
        {
            builder.Append(", global::System.Collections.Immutable.ImmutableArray.Create(");
            for (var i = 0; i < column.Encodings.Length; i++)
            {
                if (i > 0)
                    builder.Append(", ");

                builder.Append("global::Plank.Schema.EncodingKind.")
                    .Append(column.Encodings[i]);
            }

            builder.Append(')');
        }

        if (column.TypeLength > 0)
        {
            if (column.Encodings.IsDefaultOrEmpty)
                builder.Append(", default");
            builder.Append(", ").Append(column.TypeLength);
        }

        if (column.BloomFilter && column.TypeLength == 0)
        {
            if (column.Encodings.IsDefaultOrEmpty)
                builder.Append(", default");
            builder.Append(", 0");
        }

        if (column.Compression is { } compression)
            builder.Append(", compression: global::Plank.Schema.CompressionKind.").Append(compression);
        if (column.CompressionLevel is { } compressionLevel)
            builder.Append(", compressionLevel: ").Append(compressionLevel);

        if (column.BloomFilter)
        {
            builder.Append(", bloomFilter: new global::Plank.Schema.ParquetBloomFilterOptions { FalsePositiveProbability = ")
                .Append(column.BloomFilterFalsePositiveProbability.ToString("R", CultureInfo.InvariantCulture));
            if (column.BloomFilterExpectedDistinctValueCount > 0)
                builder.Append(", ExpectedDistinctValueCount = ")
                    .Append(column.BloomFilterExpectedDistinctValueCount);
            if (column.BloomFilterMaximumBytes != 128U * 1024 * 1024)
                builder.Append(", MaximumBytes = ").Append(column.BloomFilterMaximumBytes);
            builder.Append(" }");
        }

        builder.Append(')');
        return builder.ToString();
    }

    internal static RowSizePlan CreateRowSizePlan(IEnumerable<RowSizeColumn> columns)
    {
        var fixedSizes = new List<string>();
        var variableColumns = ImmutableArray.CreateBuilder<int>();
        var index = 0;
        foreach (var column in columns)
        {
            if (TryGetFixedSizeExpression(column, out var sizeExpression))
                fixedSizes.Add(sizeExpression);
            else
                variableColumns.Add(index);
            index++;
        }

        return new RowSizePlan(
            fixedSizes.Count == 0 ? "0UL" : $"checked({string.Join(" + ", fixedSizes)})",
            variableColumns.ToImmutable());
    }

    static bool TryGetFixedSizeExpression(RowSizeColumn column, out string expression)
    {
        if (column.PhysicalType == "FixedLenByteArray" && IsBinaryBufferType(column.ClrTypeName))
        {
            expression = $"{column.TypeLength}UL";
            return true;
        }

        if (IsBinaryBufferType(column.ClrTypeName) || !column.IsValueType)
        {
            expression = string.Empty;
            return false;
        }

        expression = column.PhysicalType switch
        {
            "Boolean" => "1UL",
            "Int32" or "Float" => "4UL",
            "Int64" or "Double" => "8UL",
            "Int96" => "12UL",
            "FixedLenByteArray" => $"{column.TypeLength}UL",
            "ByteArray" => $"checked((ulong)global::System.Runtime.CompilerServices.Unsafe.SizeOf<{column.ClrTypeName}>())",
            _ => throw new InvalidOperationException($"Unknown Parquet physical type '{column.PhysicalType}'.")
        };
        return true;
    }

    static bool IsBinaryBufferType(string clrTypeName)
        => clrTypeName is "byte[]" or "byte[]?" or "global::System.Byte[]" or "global::System.Byte[]?" or
            "global::System.ReadOnlyMemory<byte>" or "global::System.ReadOnlyMemory<byte>?" or
            "global::System.Memory<byte>" or "global::System.Memory<byte>?";

    internal readonly struct RowSizeColumn(string physicalType, string clrTypeName, uint typeLength, bool isValueType)
    {
        internal string PhysicalType { get; } = physicalType;
        internal string ClrTypeName { get; } = clrTypeName;
        internal uint TypeLength { get; } = typeLength;
        internal bool IsValueType { get; } = isValueType;
    }

    internal readonly struct RowSizePlan(string fixedSizeExpression, ImmutableArray<int> variableColumnIndices)
    {
        internal string FixedSizeExpression { get; } = fixedSizeExpression;
        internal ImmutableArray<int> VariableColumnIndices { get; } = variableColumnIndices;
        internal bool IsFixed => VariableColumnIndices.IsEmpty;
    }

    internal readonly struct SchemaColumn
    {
        public SchemaColumn(string name, string physicalType, string repetition, string clrTypeName, bool isValueType,
            LogicalTypeSpec? logicalType, string rowPropertyName, ImmutableArray<string> encodings, uint typeLength,
            string? converterTypeName, int? fieldId, string? compression, int? compressionLevel,
            bool bloomFilter, double bloomFilterFalsePositiveProbability, uint bloomFilterExpectedDistinctValueCount,
            uint bloomFilterMaximumBytes)
        {
            Name = name;
            PhysicalType = physicalType;
            Repetition = repetition;
            ClrTypeName = clrTypeName;
            IsValueType = isValueType;
            LogicalType = logicalType;
            RowPropertyName = rowPropertyName;
            Encodings = encodings;
            TypeLength = typeLength;
            ConverterTypeName = converterTypeName;
            FieldId = fieldId;
            Compression = compression;
            CompressionLevel = compressionLevel;
            BloomFilter = bloomFilter;
            BloomFilterFalsePositiveProbability = bloomFilterFalsePositiveProbability;
            BloomFilterExpectedDistinctValueCount = bloomFilterExpectedDistinctValueCount;
            BloomFilterMaximumBytes = bloomFilterMaximumBytes;
        }

        public string Name { get; }

        public string PhysicalType { get; }

        public string Repetition { get; }

        public string ClrTypeName { get; }

        public bool IsValueType { get; }

        public LogicalTypeSpec? LogicalType { get; }

        public string RowPropertyName { get; }

        public ImmutableArray<string> Encodings { get; }

        public uint TypeLength { get; }

        public string? ConverterTypeName { get; }

        public int? FieldId { get; }

        public string? Compression { get; }

        public int? CompressionLevel { get; }

        public bool BloomFilter { get; }

        public double BloomFilterFalsePositiveProbability { get; }

        public uint BloomFilterExpectedDistinctValueCount { get; }

        public uint BloomFilterMaximumBytes { get; }
    }

    readonly struct ConverterSpec
    {
        public ConverterSpec(string typeName, string physicalClrTypeName)
        {
            TypeName = typeName;
            PhysicalClrTypeName = physicalClrTypeName;
        }

        public string TypeName { get; }

        public string PhysicalClrTypeName { get; }
    }

    internal readonly struct LogicalTypeSpec
    {
        public LogicalTypeSpec(string kind, string? unit = null, bool? isAdjustedToUtc = null, int? precision = null,
            int? scale = null, int? bitWidth = null, bool? isSigned = null)
        {
            Kind = kind;
            Unit = unit;
            IsAdjustedToUtc = isAdjustedToUtc;
            Precision = precision;
            Scale = scale;
            BitWidth = bitWidth;
            IsSigned = isSigned;
        }

        public string Kind { get; }

        public string? Unit { get; }

        public bool? IsAdjustedToUtc { get; }

        public int? Precision { get; }

        public int? Scale { get; }

        public int? BitWidth { get; }

        public bool? IsSigned { get; }
    }

    internal readonly struct SchemaDiagnostic
    {
        public SchemaDiagnostic(DiagnosticDescriptor descriptor, string message)
        {
            Descriptor = descriptor;
            Message = message;
        }

        public DiagnosticDescriptor Descriptor { get; }

        public string Message { get; }
    }

    readonly struct MappedColumn
    {
        public MappedColumn(string name, string propertyName, string clrTypeName, bool hasConverter)
        {
            Name = name;
            PropertyName = propertyName;
            ClrTypeName = clrTypeName;
            HasConverter = hasConverter;
        }

        public string Name { get; }

        public string PropertyName { get; }

        public string ClrTypeName { get; }

        public bool HasConverter { get; }
    }
}

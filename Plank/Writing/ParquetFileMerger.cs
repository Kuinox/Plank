using Plank.Reading;
using Plank.Reading.Logical;
using Plank.Schema;

namespace Plank.Writing;

public sealed class ParquetFileMerger
{
    readonly ParquetWriter _writer;
    readonly ParquetReader _reader;
    readonly bool _preserveFirstFileMetadata;
    readonly bool _firstSourceValidated;
    bool _closed;

    internal ParquetFileMerger(IParquetReadSource source, IParquetWriteSource destination, ParquetSchema schema,
        ParquetMergeOptions options)
        : this(ValidateDistinctDestination(source, destination), schema, options, existingSource: null, source)
    {
        try
        {
            AppendFile(source);
        }
        catch
        {
            AbortConstruction();
            throw;
        }
    }

    internal ParquetFileMerger(IParquetReadWriteSource destination, ParquetSchema schema,
        ParquetMergeOptions options)
        : this(destination, schema, options, destination)
    {
    }

    ParquetFileMerger(IParquetWriteSource destination, ParquetSchema schema, ParquetMergeOptions options,
        IParquetReadSource? existingSource, IParquetReadSource? firstSource = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _reader = new ParquetReader(schema, new ParquetReaderOptions
        {
            BufferPool = options.WriterOptions.BufferPool,
            Strict = true
        });
        try
        {
            if (existingSource is null)
            {
                // Only defer validation to AppendFile when there's nothing to truncate.
                // Then AbortConstruction can close a valid empty file if validation fails.
                if (destination is not IParquetReadSource { Length: 0 })
                {
                    _reader.Reset(firstSource ?? throw new ArgumentNullException(nameof(firstSource)));
                    MutationSchemaValidator.Validate(schema, _reader.PhysicalReader.Metadata);
                    _ = ParquetWriter.ValidateImport(_reader.PhysicalReader, schema.LeafColumns.Length);
                    _firstSourceValidated = true;
                }
                _writer = new ParquetWriter(destination, schema, options.WriterOptions, truncate: true);
            }
            else
            {
                _writer = new ParquetWriter(existingSource, destination, schema, new ParquetAppendOptions
                {
                    WriterOptions = options.WriterOptions,
                    PreserveExistingMetadata = options.PreserveFirstFileMetadata,
                    DeferFooterTruncation = true
                });
                SourceFileCount = 1;
                (RowGroupCount, RowCount) = _writer.CommittedCounts;
            }
        }
        catch
        {
            _reader.Dispose();
            throw;
        }
        _preserveFirstFileMetadata = existingSource is null && options.PreserveFirstFileMetadata;
    }

    public int SourceFileCount { get; private set; }

    public int RowGroupCount { get; private set; }

    public long RowCount { get; private set; }

    /// <summary>Imports a file with the same complete physical schema without reencoding its pages.</summary>
    /// <remarks>The source must remain stable and must not alias the destination storage, even through
    /// a separate custom adapter.</remarks>
    public void AppendFile(IParquetReadSource source)
    {
        if (_closed)
            throw new InvalidOperationException("The merged file is already closed.");

        var (rowGroupCount, rowCount) = _writer.ImportFile(source, _reader,
            preserveMetadata: SourceFileCount == 0 && _preserveFirstFileMetadata,
            rangesAlreadyValidated: SourceFileCount == 0 && _firstSourceValidated);
        SourceFileCount = checked(SourceFileCount + 1);
        RowGroupCount = checked(RowGroupCount + rowGroupCount);
        RowCount = checked(RowCount + rowCount);
    }

    public void CloseFile()
    {
        if (_closed)
            throw new InvalidOperationException("The merged file is already closed.");

        _writer.CloseFile();
        _reader.Dispose();
        _closed = true;
    }

    void AbortConstruction()
    {
        try
        {
            _writer.CloseFile();
        }
        catch
        {
        }
        _reader.Dispose();
        _closed = true;
    }

    static IParquetWriteSource ValidateDistinctDestination(IParquetReadSource source,
        IParquetWriteSource destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (ParquetSourceIdentity.AreSame(source, destination))
            throw new ArgumentException("The source and destination must be different for an out-of-place merge.",
                nameof(destination));
        return destination;
    }
}

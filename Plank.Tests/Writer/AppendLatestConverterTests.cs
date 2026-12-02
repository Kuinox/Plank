using Plank.Reading;
using Plank.Schema;
using Plank.Tests.E2E;
using Plank.Writing;

namespace Plank.Tests.Writer;

/// <summary>
/// Appending to the latest row group re-reads its values; a column with a value converter used to fail because the
/// values were read as the physical type instead of the converter's value type.
/// </summary>
internal sealed class AppendLatestConverterTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AppendToLatestRowGroupRoundTripsConverterColumn(bool optional)
    {
        var converter = new CustomMappedValueConverter();
        var schema = new ParquetSchema([
            optional
                ? ColumnDefinition.OptionalLeaf("value", ParquetPhysicalType.Int32, converter: converter)
                : ColumnDefinition.RequiredLeaf("value", ParquetPhysicalType.Int32, converter: converter)
        ]);
        var path = Path.Combine(Path.GetTempPath(), $"plank-append-converter-{Guid.NewGuid():N}.parquet");
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var writer = schema.CreateWriter(stream, new ParquetWriterOptions { Compression = CompressionKind.None });
                Write(writer, schema, [new(1), new(2)]);
                writer.CloseFile();
            }

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var appender = schema.CreateAppender(stream, new ParquetAppendOptions { AppendToLatestRowGroup = true });
                Write(appender, schema, [new(3), new(4), new(5)]);
                appender.CloseFile();
            }

            using var reader = schema.CreateReader(new MemoryReadSource(File.ReadAllBytes(path)));
            await Assert.That(reader.RowGroups.Count).IsEqualTo(1);
            var actual = new List<CustomMappedValue?>();
            foreach (var buffer in reader.RowGroups[0].Column<CustomMappedValue?>(0))
                actual.AddRange(buffer.Values);
            await Assert.That(actual.Select(static v => v!.Value.Value).ToArray())
                .IsEquivalentTo(new[] { 1, 2, 3, 4, 5 });
        }
        finally
        {
            File.Delete(path);
        }
    }

    static void Write(ParquetWriter writer, ParquetSchema schema, CustomMappedValue[] values)
    {
        var serialized = writer.CreateSerializedColumn<CustomMappedValue>(schema.LeafColumns[0]);
        serialized.Serialize(values);
        writer.StartRowGroup().Write(serialized);
    }
}

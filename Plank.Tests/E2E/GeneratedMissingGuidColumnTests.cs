using Plank.Reading;
using Plank.Schema;

namespace Plank.Tests.E2E;

internal sealed class GeneratedMissingGuidColumnTests
{
    [Test]
    public async Task MissingGuidColumnsMaterializeTheirDefault()
    {
        using var reader = MissingGuidRow.CreateRowReader(WriteIds(), schemaEvolution: MaterializeMissing);
        var rows = new List<(int Id, Guid Key, Guid? MaybeKey)>();
        while (reader.MoveNext())
            rows.Add((reader.Current.Id, reader.Current.Key, reader.Current.MaybeKey));
        await Assert.That(rows).IsEquivalentTo([(1, Guid.Empty, (Guid?)null), (2, Guid.Empty, (Guid?)null)]);
    }

    [Test]
    public async Task MissingNestedGuidColumnsMaterializeTheirDefault()
    {
        using var reader = MissingNestedGuidRow.CreateRowReader(WriteIds(), schemaEvolution: MaterializeMissing);
        var rows = new List<(int Id, Guid Key, Guid? MaybeKey)>();
        while (reader.MoveNext())
            rows.Add((reader.Current.Id, reader.Current.Group.Key, reader.Current.Group.MaybeKey));
        await Assert.That(rows).IsEquivalentTo([(1, Guid.Empty, (Guid?)null), (2, Guid.Empty, (Guid?)null)]);
    }

    static readonly ParquetSchemaEvolutionOptions MaterializeMissing = new()
    {
        MissingColumns = MissingColumnEvolutionBehavior.MaterializeDefault
    };

    static MemoryStream WriteIds()
    {
        var schema = new ParquetSchema([ColumnDefinition.RequiredLeaf("id", ParquetPhysicalType.Int32)]);
        using var stream = new MemoryStream();
        using (var writer = schema.CreateWriter(stream))
        {
            var group = writer.StartRowGroup();
            var id = group.CreateSerializedColumn<int>(schema.LeafColumns[0]);
            id.Serialize([1, 2]);
            group.Write(id);
            writer.CloseFile();
        }
        return new MemoryStream(stream.ToArray(), writable: false);
    }
}

[ParquetSchema(AllowAllocatingValues = true)]
internal sealed partial class MissingGuidRow
{
    [ParquetColumn("id")]
    public int Id { get; set; }

    [ParquetColumn("key")]
    public Guid Key { get; set; }

    [ParquetColumn("maybe_key")]
    public Guid? MaybeKey { get; set; }
}

[ParquetSchema(AllowAllocatingValues = true)]
internal sealed partial class MissingNestedGuidRow
{
    [ParquetColumn("id")]
    public int Id { get; set; }

    public MissingGuidGroup Group { get; set; } = new();
}

internal sealed class MissingGuidGroup
{
    public Guid Key { get; set; }

    public Guid? MaybeKey { get; set; }
}

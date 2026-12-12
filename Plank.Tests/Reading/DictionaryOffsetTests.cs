using Plank.Reading;
using Plank.RowApi;

namespace Plank.Tests.Reading;

internal sealed class DictionaryOffsetTests
{
    // REQUIRED INT32 Value. Group [1] followed by [2, 3], one value per page. The second
    // chunk's dictionary_page_offset points at the first group's data page instead.
    const string WrongChunk = "UEFSMRUAFQgVCCwVAhUAFQYVBgAAAQAAABUAFQgVCCwVAhUAFQYVBgAAAgAAABUAFQgVCCwVAhUAFQYVBgAAAwAAABUCGSxIBnNjaGVtYRUCABUCJQAYBVZhbHVlABYGGSwZHCYIHBUCGSUABhkYBVZhbHVlFQAWAhYqFiomCAAAFioWAgAZHCYyHBUCGSUABhkYBVZhbHVlFQAWBBZUFlQmMiYIAAAWVBYEAABqAAAAUEFSMQ==";

    // With only [2] in the second group its data_page_offset is outside the declared chunk.
    const string OutsideChunk = "UEFSMRUAFQgVCCwVAhUAFQYVBgAAAQAAABUAFQgVCCwVAhUAFQYVBgAAAgAAABUCGSxIBnNjaGVtYRUCABUCJQAYBVZhbHVlABYEGSwZHCYIHBUCGSUABhkYBVZhbHVlFQAWAhYqFiomCAAAFioWAgAZHCYyHBUCGSUABhkYBVZhbHVlFQAWAhYqFiomMiYIAAAWKhYCAABqAAAAUEFSMQ==";

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void RowReaderRejectsDataPageAtDictionaryOffset(bool outsideChunk)
    {
        Assert.Throws<CorruptParquetException>(() =>
        {
            using var reader = ReaderAllocationRowSchema.CreateRowReader(
                new MemoryStream(Convert.FromBase64String(outsideChunk ? OutsideChunk : WrongChunk)), options: new RowReaderOptions
                {
                    Execution = new ParquetExecutionOptions { WorkerCount = 1 },
                    MaxReadAheadRowGroups = 0
                });
            while (reader.MoveNext()) { }
        });
    }
}

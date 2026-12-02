using Plank.Reading.Logical;

namespace Plank.Tests.Reading;

internal sealed class DefaultColumnHandleTests
{
    // A default column handle or enumerator is not bound to a row group: using it is refused with a defined
    // exception, like a default RowGroup, instead of failing with a NullReferenceException.
    [Test]
    public async Task DefaultColumnsRefuseEnumeration()
    {
        await Assert.That(() => default(RowGroupColumn<int>).GetEnumerator()).Throws<InvalidOperationException>();
        await Assert.That(() => default(RowGroupColumn<byte>).GetEnumerator()).Throws<InvalidOperationException>();
        await Assert.That(() => default(NestedRowGroupColumn<int>).GetEnumerator()).Throws<InvalidOperationException>();
        await Assert.That(() => default(NestedRowGroupColumn<byte>).GetEnumerator()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task DefaultColumnEnumeratorsRefuseMoveNext()
    {
        await Assert.That(() => default(RowGroupColumn<int>.Enumerator).MoveNext()).Throws<InvalidOperationException>();
        await Assert.That(() => default(RowGroupColumn<byte>.Enumerator).MoveNext()).Throws<InvalidOperationException>();
        await Assert.That(() => default(NestedRowGroupColumn<int>.Enumerator).MoveNext()).Throws<InvalidOperationException>();
        await Assert.That(() => default(NestedRowGroupColumn<byte>.Enumerator).MoveNext()).Throws<InvalidOperationException>();

        default(RowGroupColumn<int>.Enumerator).Dispose();
        default(NestedRowGroupColumn<int>.Enumerator).Dispose();
    }
}

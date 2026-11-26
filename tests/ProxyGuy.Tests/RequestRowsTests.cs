using ProxyGuy.Services;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class RequestRowsTests
{
    private static RequestInfo Make(long id, long generation = 1, int status = 0) => new()
    {
        Sequence = id, Generation = generation, Time = DateTime.UnixEpoch.AddSeconds(id),
        Method = "GET", Url = $"http://localhost/{id}", StatusCode = status,
        Authority = new("localhost", 80, "localhost", $"/{id}", "http")
    };

    [Fact]
    public void CompleteProjectionIsNavigableWithoutCreatingOneModelPerRequest()
    {
        var rows = new RequestRows();
        rows.Reset(Enumerable.Range(1, 100_000).Select(i => Make(i)).ToArray(), null, new("ID", false), 1);
        Assert.Equal(100_000, rows.Snapshot().Length);
        Assert.Equal(0, rows.ModelsCreated);
        Assert.Equal(88_887, rows.IndexOf(88_888));
        Assert.Equal(100_000L, rows.ModelAt(rows.EdgeIndex(true)).Id);
        Assert.Equal(1L, rows.ModelsCreated);
        for (var i = 0; i < 1_024; ++i) Assert.Equal((long)i + 1, rows.ModelAt(i).Id);
        Assert.Equal(RequestRows.CacheCapacity, rows.CachedModels);
        Assert.Equal(100_000L, rows.ModelAt(rows.EdgeIndex(true)).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RollingRetentionAndOutOfOrderInsertionsKeepIndexAndAnchor(bool descending)
    {
        var rows = new RequestRows();
        const int retained = 21;
        var expected = new List<long>(Enumerable.Range(1, retained).Select(x => (long)x));
        var comparer = Comparer<long>.Create((a, b) => descending ? b.CompareTo(a) : a.CompareTo(b));
        expected.Sort(comparer);
        rows.Reset(expected.Select(i => Make(i)).ToArray(), null, new("ID", descending), 1);
        Assert.Equal(10, rows.AnchorIndex(11, 10));
        for (int step = 1; step <= 400; step++)
        {
            var old = step % 4 == 0 ? expected[retained / 2] : expected[descending ? retained - 1 : 0];
            var inserted = step % 3 == 0 ? -step : retained + step;
            Assert.True(rows.Remove(old));
            Assert.True(rows.Upsert(Make(inserted), out var moved));
            Assert.False(moved);
            expected.Remove(old);
            expected.Add(inserted);
            expected.Sort(comparer);
            Assert.Equal(expected, rows.Snapshot().Select(x => x.Sequence));
            for (int i = 0; i < expected.Count; i++) Assert.Equal(i, rows.IndexOf(expected[i]));
            var anchor = rows.AnchorIndex(old, 0);
            Assert.InRange(anchor, 0, retained - 1);
            var nearest = expected.FindIndex(id => comparer.Compare(id, old) >= 0);
            Assert.Equal(nearest < 0 ? retained - 1 : nearest, anchor);
        }
        Assert.Equal(0, rows.ModelsCreated);
    }

    [Fact]
    public void RevisionsReachTheRealizedModelEvenAfterOrdinaryLruEviction()
    {
        var rows = new RequestRows();
        rows.Reset(Enumerable.Range(1, 800).Select(i => Make(i)).ToArray(), null, new("ID", false), 1);
        var realized = rows.ModelAt(0);
        rows.Retain(realized);
        for (var i = 1; i < rows.Count; i++) rows.ModelAt(i);
        Assert.False(rows.Upsert(Make(1, status: 201) with { Revision = 3 }, out _));
        Assert.Equal(201, realized.Code);
        Assert.Same(realized, rows.ModelAt(0));
        Assert.False(rows.Upsert(Make(1, status: 404) with { Revision = 2 }, out _));
        Assert.Equal(201, realized.Code);
        rows.Reset([Make(1, generation: 2, status: 204)], null, new("ID", false), 2);
        Assert.False(rows.Upsert(Make(1, status: 500) with { Revision = 100 }, out _));
        Assert.NotSame(realized, rows.ModelAt(0));
        Assert.Equal(204, rows.ModelAt(0).Code);
        rows.Release(realized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SortingRollingAndSparseSnapshotsRetainsTheSameExchanges(bool descending)
    {
        foreach (var input in new[]
        {
            new long[] { 9, 7, 6, 5, 8, 4 },
            new long[] { 88, 6, 144, 3, 313, 27 },
            new long[] { 9, 6, 5, 5, 7, 4 }
        })
        {
            var rows = input.Select(id => Make(id)).ToArray();
            var expected = descending ? input.OrderDescending() : input.Order();
            new TrafficOrder("ID", descending).SortProjection(rows);
            Assert.Equal(expected, rows.Select(row => row.Sequence));
        }
    }

    [Fact]
    public void ChangingSortFieldMovesOnlyWhenItMustAndKeepsTheStableModel()
    {
        var rows = new RequestRows();
        var sorted = new[] { Make(3, status: 200), Make(1, status: 400), Make(2, status: 500) };
        rows.Reset(sorted, sorted.ToDictionary(x => x.Sequence), new("Code", false), 1);
        var original = rows.ModelAt(1);
        Assert.False(rows.Upsert(Make(1, status: 401) with { Revision = 1 }, out var moved));
        Assert.False(moved);
        Assert.False(rows.Upsert(Make(1, status: 100) with { Revision = 2 }, out moved));
        Assert.True(moved);
        Assert.Equal(0, rows.IndexOf(1));
        Assert.Same(original, rows.ModelAt(0));
        Assert.Equal(100, original.Code);
    }
}

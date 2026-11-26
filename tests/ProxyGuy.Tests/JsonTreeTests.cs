using System.Globalization;
using ProxyGuy.Helpers;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class JsonTreeTests
{
    [Fact]
    public void ExpandsOnlyTheChosenBranchAndKeepsDuplicateNamesInSourceOrder()
    {
        var tree = Parse("""{"id":1,"id":[true,{"":null}],"keep":{"子":"value"},"empty":[]}""");
        Assert.Equal("$", Assert.Single(tree.Rows).Name);
        Assert.False(tree.Rows[0].IsExpanded);

        Expand(tree, 0);
        Assert.Equal(new[] { "$", "\"id\"", "\"id\"", "\"keep\"", "\"empty\"" }, tree.Rows.Select(row => row.Name));
        Assert.Equal("1", tree.Rows[1].Value);
        Assert.False(tree.Rows[1].HasAction);
        Assert.Equal("[]", tree.Rows[4].Value);
        Assert.False(tree.Rows[4].HasAction);

        Expand(tree, 2);
        Assert.Equal("[0]", tree.Rows[3].Name);
        Assert.Equal("true", tree.Rows[3].Value);
        Assert.Equal("[1]", tree.Rows[4].Name);
        Expand(tree, 4);
        Assert.Equal("\"\"", tree.Rows[5].Name);
        Assert.Equal("null", tree.Rows[5].Value);

        Expand(tree, 6);
        var sibling = tree.Rows[6];
        Assert.Equal("\"子\"", tree.Rows[7].Name);
        Assert.Equal("\"value\"", tree.Rows[7].Value);
        tree.Collapse(2);
        Assert.False(tree.Rows[2].IsExpanded);
        Assert.Same(sibling, tree.Rows[3]);
        Assert.Equal(6, tree.Rows.Count);
        tree.CollapseAll();
        Assert.False(Assert.Single(tree.Rows).IsExpanded);
    }

    [Fact]
    public void ManualExpansionPagesWideArraysWithoutDuplicatingOrSkippingEntries()
    {
        var count = JsonTree.PageSize * 2 + 1;
        var tree = Parse(ArrayOfZeros(count));
        Expand(tree, 0);
        var first = tree.Rows.Count - 1;
        Assert.Equal(JsonTree.PageSize + 1, first);
        Assert.NotNull(tree.Rows[first].Continuation);
        Expand(tree, first);
        var second = tree.Rows.Count - 1;
        Assert.NotNull(tree.Rows[second].Continuation);
        Expand(tree, second);

        Assert.Equal(count + 1, tree.Rows.Count);
        Assert.Equal(Enumerable.Range(0, count).Select(i => $"[{i.ToString(CultureInfo.InvariantCulture)}]"),
            tree.Rows.Skip(1).Select(row => row.Name));
        Assert.All(tree.Rows.Skip(1), row => Assert.Null(row.Continuation));
    }

    [Fact]
    public void ExpandAllIsBoundedAndLeavesBothPendingBranchesReachable()
    {
        var tree = Parse($$"""{"many":{{ArrayOfZeros(JsonTree.ExpandAllNodeLimit)}},"last":true}""");
        var result = tree.ExpandAll(CancellationToken.None);
        Assert.Single(tree.Rows);
        Assert.True(result.Limited);
        Assert.Equal(JsonTree.ExpandAllNodeLimit, result.Rows.Count(row => row.Continuation is null));
        tree.ApplyExpanded(result);
        Assert.True(tree.ReachedExpandAllLimit);

        var index = JsonTree.ExpandAllNodeLimit;
        Assert.Equal(2, tree.Rows[index].Depth);
        Expand(tree, index);
        Assert.Equal($"[{JsonTree.ExpandAllNodeLimit - 2}]", tree.Rows[index].Name);
        Assert.Equal(1, tree.Rows[^1].Depth);
        Expand(tree, tree.Rows.Count - 1);
        Assert.Equal("\"last\"", tree.Rows[^1].Name);
        var last = tree.Rows[^1];
        tree.Collapse(1);
        Assert.Equal(3, tree.Rows.Count);
        Assert.Same(last, tree.Rows[^1]);
        tree.CollapseAll();
        Assert.False(tree.ReachedExpandAllLimit);
        Assert.Single(tree.Rows);
    }

    [Fact]
    public void ExpandAllAtTheExactLimitIsComplete()
    {
        var tree = Parse(ArrayOfZeros(JsonTree.ExpandAllNodeLimit - 1));
        var (rows, limited) = tree.ExpandAll(CancellationToken.None);
        Assert.False(limited);
        Assert.Equal(JsonTree.ExpandAllNodeLimit, rows.Count);
        Assert.All(rows, row => Assert.Null(row.Continuation));
        Assert.True(rows[0].IsExpanded);
    }

    [Theory]
    [InlineData("{\"bad\":}")]
    [InlineData("{} []")]
    [InlineData("  ")]
    public void InvalidJsonDoesNotProduceAPartialTree(string text) =>
        Assert.Null(JsonTree.Parse(text, CancellationToken.None));

    [Fact]
    public void ExcessiveNestingIsRejected()
    {
        var depth = JsonTree.MaxDepth + 1;
        Assert.Null(JsonTree.Parse(new string('[', depth) + "0" + new string(']', depth), CancellationToken.None));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("1.20e+3")]
    [InlineData("\"escaped\\nstring\"")]
    [InlineData("{}")]
    public void ScalarAndEmptyRootsAreVisibleWithoutExpansion(string text)
    {
        var row = Assert.Single(Parse(text).Rows);
        Assert.Equal(text, row.Value);
        Assert.False(row.HasAction);
    }

    [Fact]
    public void EscapedSurrogateInPropertyNameCanStillBeDisplayed()
    {
        var tree = Parse("""{"\uD800":true}""");
        Expand(tree, 0);
        Assert.Equal("\"\\uD800\"", tree.Rows[1].Name);
    }

    [Fact]
    public void CancelledWorkNeverAddsRows()
    {
        var tree = Parse("[1,2]");
        var token = new CancellationToken(canceled: true);
        Assert.Throws<OperationCanceledException>(() => { JsonTree.Parse("[]", token); });
        Assert.Throws<OperationCanceledException>(() => { JsonTree.ReadPage(tree.Rows[0], token); });
        Assert.Throws<OperationCanceledException>(() => { tree.ExpandAll(token); });
        Assert.Single(tree.Rows);
    }

    private static JsonTree Parse(string text) => Assert.IsType<JsonTree>(JsonTree.Parse(text, CancellationToken.None));

    private static void Expand(JsonTree tree, int index) =>
        tree.ApplyPage(index, JsonTree.ReadPage(tree.Rows[index], CancellationToken.None));

    private static string ArrayOfZeros(int count) => "[" + string.Join(",", Enumerable.Repeat("0", count)) + "]";
}

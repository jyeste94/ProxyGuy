using Xunit;
using static ProxyGuy.Helpers.TrafficComparison;

namespace ProxyGuy.Tests;

public sealed class TrafficComparisonTests
{
    [Fact]
    public void JsonStructureIgnoresObjectOrderingWhitespaceAndStringEscapesButPreservesArraysAndTypes()
    {
        var original = Normalize("""{"value":"\u0061","items":[{"b":true,"a":1},2]}""");
        Assert.Equal(original, Normalize("""{ "items" : [ {"a":1,"b":true}, 2 ], "value":"a" }"""));
        Assert.NotEqual(original, Normalize("""{"value":"a","items":[2,{"b":true,"a":1}]}"""));
        Assert.NotEqual(original, Normalize("""{"value":"a","items":[{"b":"true","a":1},2]}"""));
    }

    [Fact]
    public void JsonIgnorePathsTargetOnlyTheNamedPropertyWithPointerEscapesAndArrayIndexes()
    {
        const string paths = "/a~1b/0/updated~0at\n/top";
        var left = Normalize("""{"top":42,"a/b":[{"updated~at":"yesterday","keep":1},{"updated~at":"today"}]}""", paths);
        var right = Normalize("""{"a/b":[{"keep":1},{"updated~at":"today"}],"top":43}""", paths);
        Assert.Equal(left, right);
        Assert.Contains("today", left);
        Assert.DoesNotContain("yesterday", left);
        Assert.DoesNotContain("top", left);
        Assert.NotEqual(left, Normalize("""{"a/b":[{"keep":1},{"updated~at":"tomorrow"}]}""", paths));
    }

    [Fact]
    public void IgnorePathsDoNotRemoveArrayItemsOrCaseInsensitivelyMatchProperties()
    {
        const string original = """{"items":[1,2],"Id":2,"id":1}""";
        var normalized = Normalize(original, "/items/0\n/id");
        Assert.Equal(Normalize("""{"items":[1,2],"Id":2}"""), normalized);
    }

    [Theory]
    [InlineData("timestamp")]
    [InlineData("/bad~")]
    [InlineData("/bad~2")]
    public void InvalidPointersAreRejected(string input) => Assert.False(IgnorePaths.TryParse(input, out _));

    [Fact]
    public void InvalidOrOversizedCanonicalJsonKeepsTheOriginalText()
    {
        Assert.True(IgnorePaths.TryParse("/timestamp", out var paths));
        var expanded = new string('[', 20) + string.Join(",", Enumerable.Repeat("0", 20_000)) + new string(']', 20);
        foreach (var original in new[] { "{", expanded })
        {
            Assert.False(TryNormalizeJson(original, paths, out var result));
            Assert.Same(original, result);
        }
    }

    [Fact]
    public void LineDiffPreservesCommonLinesAndReportsInsertedAndRemovedLines()
    {
        var diff = CompareLines("one\r\nold\r\nmatch\r\nend", "one\nnew\nmatch\ninserted\nend");
        Assert.False(diff.Coarse);
        Assert.False(diff.Equal);
        Assert.Equal(new[] { (Change.Same, "one"), (Change.Removed, "old"), (Change.Added, "new"),
            (Change.Same, "match"), (Change.Added, "inserted"), (Change.Same, "end") },
            diff.Lines!.Select(line => (line.Kind, line.Text.ToString())));
        Assert.True(CompareLines("one\r\ntwo\n", "one\ntwo\r").Equal);
        Assert.False(CompareLines("one\n", "one").Equal);
        Assert.Empty(CompareLines("", "").Lines!);
    }

    [Fact]
    public void LargeChangedMiddleUsesBoundedAlignmentWithoutLosingOuterMatches()
    {
        var diff = CompareLines("start\n" + string.Concat(Enumerable.Repeat("left\n", 1100)) + "end",
            "start\n" + string.Concat(Enumerable.Repeat("right\n", 1100)) + "end");
        Assert.True(diff.Coarse);
        Assert.False(diff.Equal);
        var lines = Assert.IsAssignableFrom<IReadOnlyList<Line>>(diff.Lines);
        Assert.Equal((Change.Same, "start"), (lines[0].Kind, lines[0].Text.ToString()));
        Assert.Equal(1100, lines.Count(line => line.Kind == Change.Removed));
        Assert.Equal(1100, lines.Count(line => line.Kind == Change.Added));
        Assert.Equal((Change.Same, "end"), (lines[^1].Kind, lines[^1].Text.ToString()));
    }

    [Fact]
    public void ExcessiveLineCountDoesNotClaimAlignmentAndCancellationPropagates()
    {
        var text = new string('\n', 10_000);
        var diff = CompareLines(text, text + "changed");
        Assert.True(diff.Coarse);
        Assert.False(diff.Equal);
        Assert.Null(diff.Lines);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => CompareLines(text, text, canceled.Token));
        Assert.True(IgnorePaths.TryParse("", out var paths));
        Assert.Throws<OperationCanceledException>(() => TryNormalizeJson("{}", paths, out _, canceled.Token));
    }

    private static string Normalize(string json, string ignored = "")
    {
        Assert.True(IgnorePaths.TryParse(ignored, out var paths));
        Assert.True(TryNormalizeJson(json, paths, out var normalized));
        return normalized;
    }
}

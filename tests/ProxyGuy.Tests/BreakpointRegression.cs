using System;
using System.Threading;
using System.Threading.Tasks;
using ProxyGuy.Models;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class BreakpointRegression
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StopEndsPauseAndDiscardsEdits()
    {
        using var stop = new CancellationTokenSource();
        var session = CreateSession("original");
        session.RequestBody = "edited";
        var pending = session.WaitAsync(TimeSpan.FromMinutes(1), stop.Token);

        stop.Cancel();
        session.Resume();

        var result = await pending.WaitAsync(WaitLimit);
        Assert.Equal(PauseOutcome.Stopped, result.Outcome);
        Assert.Null(result.EditedBody);
        Assert.False(session.IsPending);
    }

    [Fact]
    public async Task TimeoutEndsPauseAndRejectsLateResume()
    {
        var session = CreateSession("original");
        var result = await session.WaitAsync(TimeSpan.Zero, CancellationToken.None).WaitAsync(WaitLimit);

        session.RequestBody = "late edit";
        session.Resume();
        var subsequent = await session.WaitAsync(TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(PauseOutcome.TimedOut, result.Outcome);
        Assert.Equal(result, subsequent);
        Assert.Null(result.EditedBody);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortOrRuleChangeDiscardsUnsubmittedEdits(bool removeRule)
    {
        var session = CreateSession("original");
        session.RequestBody = "unsubmitted edit";
        var pending = session.WaitAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        var outcome = removeRule ? PauseOutcome.RuleRemovedOrDisabled : PauseOutcome.Aborted;

        session.Complete(outcome);
        session.Resume();

        var result = await pending.WaitAsync(WaitLimit);
        Assert.Equal(outcome, result.Outcome);
        Assert.Null(result.EditedBody);
    }

    [Theory]
    [InlineData(null, "unsafe replacement", null, false)]
    [InlineData("", "edited empty body", "edited empty body", true)]
    [InlineData("original", "original", null, true)]
    [InlineData("original", null, "", true)]
    public async Task ResumeAppliesOnlyChangesToCompleteBodies(
        string? original, string? edited, string? expected, bool canEdit)
    {
        var session = CreateSession(original);
        Assert.Equal(canEdit, session.CanEditBody);
        Assert.Equal(original, session.RequestBody);
        session.RequestBody = edited;

        session.Resume();
        session.RequestBody = "modified after resume";
        var result = await session.WaitAsync(WaitLimit, CancellationToken.None);

        Assert.Equal(PauseOutcome.Resumed, result.Outcome);
        Assert.Equal(expected, result.EditedBody);
    }

    [Theory]
    [InlineData("API", "https://example.com/api/v1", true)]
    [InlineData("https://example.com/*/v1", "https://EXAMPLE.com/api/v1", true)]
    [InlineData("https://example.com/*/v1", "https://example.com/api/v1/extra", false)]
    [InlineData("https://example.com/*/v1", "https://other.example/https://example.com/api/v1", false)]
    [InlineData("abc*bc", "abc", false)]
    [InlineData("*a*a", "a", false)]
    [InlineData("*one**two*", "https://example.com/one/two", true)]
    [InlineData("*one**two*", "https://example.com/two/one", false)]
    [InlineData("*file.txt?x=+*", "https://example.com/file.txt?x=+1", true)]
    public void RulesUseCaseInsensitiveLiteralsAndAnchoredWildcards(string pattern, string url, bool matches)
    {
        Assert.Equal(matches, new BreakpointRule { UrlPattern = pattern }.Matches(url));
    }

    private static PausedSession CreateSession(string? body) => new("https://example.com/", "POST", body);
}

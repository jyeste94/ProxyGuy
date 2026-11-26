using System;
using System.Threading;
using System.Threading.Tasks;

namespace ProxyGuy.Models;

public sealed class PausedSession
{
    private readonly TaskCompletionSource<PauseResult> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string? _originalBody;

    public string Url { get; }
    public string Method { get; }
    public bool CanEditBody => _originalBody is not null;
    public string? RequestBody { get; set; }

    internal bool IsPending => !_completion.Task.IsCompleted;
    internal event Action<PausedSession>? Closed;

    internal PausedSession(string url, string method, string? body)
    {
        Url = url;
        Method = method;
        _originalBody = body;
        RequestBody = body;
    }

    internal void Resume()
    {
        var body = RequestBody ?? string.Empty;
        var editedBody = CanEditBody && !string.Equals(body, _originalBody, StringComparison.Ordinal)
            ? body
            : null;
        _completion.TrySetResult(new PauseResult(PauseOutcome.Resumed, editedBody));
    }

    internal void Complete(PauseOutcome outcome) => _completion.TrySetResult(new PauseResult(outcome));

    internal async Task<PauseResult> WaitAsync(TimeSpan timeout, CancellationToken stopToken)
    {
        using var stopRegistration = stopToken.UnsafeRegister(
            static state => ((PausedSession)state!).Complete(PauseOutcome.Stopped), this);
        if (!IsPending)
            return await _completion.Task.ConfigureAwait(false);

        using var timer = new Timer(
            static state => ((PausedSession)state!).Complete(PauseOutcome.TimedOut),
            this, timeout, Timeout.InfiniteTimeSpan);
        return await _completion.Task.ConfigureAwait(false);
    }

    internal void NotifyClosed() => Closed?.Invoke(this);
}

internal enum PauseOutcome
{
    Resumed,
    RuleRemovedOrDisabled,
    Aborted,
    TimedOut,
    Stopped
}

internal readonly record struct PauseResult(PauseOutcome Outcome, string? EditedBody = null);

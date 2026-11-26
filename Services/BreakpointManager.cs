using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Dispatching;
using ProxyGuy.Models;
using Titanium.Web.Proxy.EventArguments;

namespace ProxyGuy.Services;

public sealed class BreakpointManager
{
    private static readonly BreakpointManager _instance = new();
    public static BreakpointManager Instance => _instance;
    public static TimeSpan PauseTimeout { get; } = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly List<BreakpointRule> _rules = new();
    private readonly HashSet<PausedSession> _pending = new();

    // Rules and paused sessions are published to MAUI on its dispatcher only.
    private readonly ObservableCollection<BreakpointRule> _visibleRules = new();
    private readonly ObservableCollection<PausedSession> _visibleSessions = new();
    public ReadOnlyObservableCollection<BreakpointRule> Rules { get; }
    public ReadOnlyObservableCollection<PausedSession> PausedSessions { get; }

    private BreakpointManager()
    {
        Rules = new(_visibleRules);
        PausedSessions = new(_visibleSessions);
    }

    public bool ShouldIntercept(string url)
    {
        lock (_gate)
            return HasMatchingRule(url);
    }

    private bool HasMatchingRule(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        foreach (var rule in _rules)
        {
            if (rule.IsEnabled && rule.Matches(url))
                return true;
        }

        return false;
    }

    // The engine passes a complete, bounded body or null. Never read from the request stream here.
    public async Task<bool> InterceptRequestAsync(
        SessionEventArgs args, CancellationToken stopToken, string? boundedBody = null, int maxBodyBytes = 64 * 1024)
    {
        var request = args.HttpClient.Request;
        var url = request.Url;
        PausedSession? session = null;
        lock (_gate)
        {
            // Recheck in case rules changed after the engine's initial ShouldIntercept.
            if (!stopToken.IsCancellationRequested && HasMatchingRule(url))
            {
                session = new PausedSession(url, request.Method, boundedBody);
                _pending.Add(session);
            }
        }

        if (session is null)
            return stopToken.IsCancellationRequested ? Terminate(args) : true;

        IDispatcher? queuedOn = null;
        try
        {
            var decision = session.WaitAsync(PauseTimeout, stopToken);
            if (session.IsPending)
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher?.Dispatch(() =>
                    {
                        if (session.IsPending)
                            _visibleSessions.Add(session);
                    }) == true)
                {
                    queuedOn = dispatcher;
                }
                else
                {
                    session.Complete(PauseOutcome.Aborted);
                }
            }

            var result = await decision.ConfigureAwait(false);
            if (stopToken.IsCancellationRequested ||
                result.Outcome is not (PauseOutcome.Resumed or PauseOutcome.RuleRemovedOrDisabled))
            {
                return Terminate(args);
            }

            if (result.EditedBody is { } editedBody)
            {
                if (request.Encoding.GetByteCount(editedBody) > maxBodyBytes) return Terminate(args);
                args.SetRequestBodyString(editedBody);
            }

            return true;
        }
        finally
        {
            lock (_gate)
                _pending.Remove(session);

            queuedOn?.Dispatch(() =>
            {
                _visibleSessions.Remove(session);
                session.NotifyClosed();
            });
        }
    }

    private static bool Terminate(SessionEventArgs args)
    {
        args.TerminateSession();
        return false;
    }

    public void ResumeSession(PausedSession session) => MainThread.BeginInvokeOnMainThread(session.Resume);

    public void AbortSession(PausedSession session) => session.Complete(PauseOutcome.Aborted);

    public List<BreakpointRule> SnapshotRules()
    {
        lock (_gate)
            return new(_rules);
    }

    public Task ReplaceRulesAsync(IEnumerable<BreakpointRule>? rules) => MainThread.InvokeOnMainThreadAsync(() =>
    {
        lock (_gate)
        {
            _rules.Clear();
            if (rules is not null)
            {
                foreach (var rule in rules)
                {
                    if (rule is not null && !string.IsNullOrWhiteSpace(rule.UrlPattern))
                        _rules.Add(rule);
                }
            }
            ReleaseUnmatchedSessions();
        }

        _visibleRules.Clear();
        foreach (var rule in _rules)
            _visibleRules.Add(rule);
    });

    public void AddRule(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return;

        var normalized = pattern.Trim();
        MainThread.BeginInvokeOnMainThread(() =>
        {
            BreakpointRule rule;
            lock (_gate)
            {
                foreach (var existing in _rules)
                {
                    if (string.Equals(existing.UrlPattern, normalized, StringComparison.OrdinalIgnoreCase))
                        return;
                }

                rule = new BreakpointRule { UrlPattern = normalized };
                _rules.Add(rule);
            }
            _visibleRules.Add(rule);
        });
    }

    public void ToggleRule(BreakpointRule rule) => MainThread.BeginInvokeOnMainThread(() =>
    {
        int index;
        BreakpointRule updated;
        lock (_gate)
        {
            index = _rules.IndexOf(rule);
            if (index < 0)
                return;

            updated = rule with { IsEnabled = !rule.IsEnabled };
            _rules[index] = updated;
            if (!updated.IsEnabled)
                ReleaseUnmatchedSessions();
        }
        _visibleRules[index] = updated;
    });

    public void RemoveRule(BreakpointRule rule) => MainThread.BeginInvokeOnMainThread(() =>
    {
        int index;
        lock (_gate)
        {
            index = _rules.IndexOf(rule);
            if (index < 0)
                return;

            _rules.RemoveAt(index);
            if (rule.IsEnabled)
                ReleaseUnmatchedSessions();
        }
        _visibleRules.RemoveAt(index);
    });

    private void ReleaseUnmatchedSessions()
    {
        foreach (var session in _pending)
        {
            if (session.IsPending && !HasMatchingRule(session.Url))
                session.Complete(PauseOutcome.RuleRemovedOrDisabled);
        }
    }
}

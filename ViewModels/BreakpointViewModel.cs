using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Models;
using ProxyGuy.Services;

namespace ProxyGuy.ViewModels;

public partial class BreakpointViewModel : ObservableObject
{
    public ReadOnlyObservableCollection<BreakpointRule> Rules => BreakpointManager.Instance.Rules;
    public ReadOnlyObservableCollection<PausedSession> PausedSessions => BreakpointManager.Instance.PausedSessions;
    public string PauseDescription =>
        $"A paused request is canceled after {BreakpointManager.PauseTimeout.TotalSeconds:0} seconds. Resume sends it; Abort cancels it.";

    [ObservableProperty]
    private PausedSession? selectedSession;

    [ObservableProperty]
    private string newPattern = "";

    partial void OnSelectedSessionChanged(PausedSession? oldValue, PausedSession? newValue)
    {
        if (oldValue is not null)
            oldValue.Closed -= OnSessionClosed;
        if (newValue is not null)
            newValue.Closed += OnSessionClosed;
    }

    private void OnSessionClosed(PausedSession session)
    {
        if (SelectedSession == session)
            SelectedSession = null;
    }

    [RelayCommand]
    private void AddRule()
    {
        if (string.IsNullOrWhiteSpace(NewPattern)) return;
        BreakpointManager.Instance.AddRule(NewPattern);
        NewPattern = string.Empty;
    }

    [RelayCommand]
    private void RemoveRule(BreakpointRule? rule)
    {
        if (rule is not null)
            BreakpointManager.Instance.RemoveRule(rule);
    }

    [RelayCommand]
    private void ToggleRule(BreakpointRule? rule)
    {
        if (rule is not null)
            BreakpointManager.Instance.ToggleRule(rule);
    }

    [RelayCommand]
    private void Resume()
    {
        if (SelectedSession is not { } session) return;
        BreakpointManager.Instance.ResumeSession(session);
        SelectedSession = null;
    }

    [RelayCommand]
    private void Abort()
    {
        if (SelectedSession is not { } session) return;
        BreakpointManager.Instance.AbortSession(session);
        SelectedSession = null;
    }
}

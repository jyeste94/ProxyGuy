using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Services;

namespace ProxyGuy.ViewModels;

public partial class MainViewModel
{
    private UrlScope? _structureScope;
    private CancellationTokenSource? _structureLife;
    [ObservableProperty] private bool showStructure;
    [ObservableProperty] private UrlStructureNode[] structureNodes = [];
    [ObservableProperty] private string structureBreadcrumb = "Hosts";
    [ObservableProperty] private bool canGoUpStructure;

    [RelayCommand]
    private void UseSequence()
    {
        if (!ShowStructure) return;
        ShowStructure = false;
        SetStructureScope(null);
    }

    [RelayCommand]
    private void UseStructure()
    {
        if (ShowStructure) return;
        ShowStructure = true;
        SelectedSource = "All Traffic";
        SelectDomain(null);
        SetStructureScope(null);
    }

    [RelayCommand]
    private void OpenStructureNode(UrlStructureNode? node)
    {
        if (ShowStructure && node is not null)
            SetStructureScope(new(node.Authority, node.Path, node.Exact));
    }

    [RelayCommand]
    private void GoUpStructure()
    {
        if (_structureScope is not { } node) return;
        SetStructureScope(node.Exact ? node with { Exact = false } : node.Path.Length == 0 ? null :
            node with { Path = node.Path[..node.Path.LastIndexOf('/')] });
    }

    private void SetStructureScope(UrlScope? scope)
    {
        _structureLife?.Cancel();
        _structureScope = scope;
        CanGoUpStructure = scope.HasValue;
        StructureBreadcrumb = scope is { } selected ? selected.Authority +
            (selected.Path.Length == 0 ? "" : " › " + selected.Path.TrimStart('/').Replace("/", " › ", StringComparison.Ordinal)) +
            (selected.Exact ? " › This endpoint" : "") : "Hosts";
        StructureNodes = [];
        QueueFilter(immediate: true);
        if (ShowStructure && scope is not { Exact: true }) _ = RefreshStructureAsync(scope);
    }

    private async Task RefreshStructureAsync(UrlScope? scope)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _structureLife = life;
        var token = life.Token;
        try
        {
            long listedLevel = -1;
            long observedVersion = -1;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(300));
            do
            {
                // Skip even the level lookup when no indexed membership changed.
                var version = _session.StructureVersion;
                if (version == observedVersion) continue;
                observedVersion = version;
                var updated = await Task.Run(() => _session.ReadStructure(scope, listedLevel, token), token);
                if (token.IsCancellationRequested || updated is not { } level) continue;
                if (!level.Nodes.AsSpan().SequenceEqual(StructureNodes)) StructureNodes = level.Nodes;
                listedLevel = level.Version;
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_structureLife, life)) _structureLife = null; }
    }
}

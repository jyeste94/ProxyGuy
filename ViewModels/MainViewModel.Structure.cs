using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Services;

namespace ProxyGuy.ViewModels;

public partial class MainViewModel
{
    private UrlScope? _structureScope;
    private CancellationTokenSource? _structureLife;
    private long _structureRevision;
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
        _structureLife?.Cancel();
    }

    [RelayCommand]
    private void UseStructure()
    {
        if (ShowStructure) return;
        ShowStructure = true;
        SelectedSource = "All Traffic";
        SelectDomain(null);
        SetStructureScope(null);
        _ = RefreshStructureAsync();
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
        _structureScope = scope;
        _structureRevision++;
        CanGoUpStructure = scope.HasValue;
        StructureBreadcrumb = scope is { } selected ? selected.Authority +
            (selected.Path.Length == 0 ? "" : " › " + selected.Path.TrimStart('/').Replace("/", " › ", StringComparison.Ordinal)) +
            (selected.Exact ? " › This endpoint" : "") : "Hosts";
        StructureNodes = [];
        QueueFilter(immediate: true);
    }

    private async Task RefreshStructureAsync()
    {
        _structureLife?.Cancel();
        using var life = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _structureLife = life;
        var token = life.Token;
        try
        {
            long listedRevision = -1;
            long listedUpdate = -1;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(300));
            do
            {
                var revision = _structureRevision;
                var update = _lastStructureTreeUpdate;
                if (revision == listedRevision && update == listedUpdate) continue;
                var scope = _structureScope;
                var nodes = await Task.Run(() => UrlStructure.Children(_session.Snapshot(), scope, token), token);
                if (revision != _structureRevision || token.IsCancellationRequested) continue;
                if (!nodes.AsSpan().SequenceEqual(StructureNodes)) StructureNodes = nodes;
                listedRevision = revision;
                listedUpdate = update;
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_structureLife, life)) _structureLife = null; }
    }

    private long _lastStructureTreeUpdate;
}

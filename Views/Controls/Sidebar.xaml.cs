using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.Maui.Storage;
using ProxyGuy.Helpers;
using ProxyGuy.Models;
using ProxyGuy.ViewModels;

namespace ProxyGuy.Views.Controls;

public partial class Sidebar : ContentView
{
    private const string GroupViewPreference = "Sidebar.GroupByDomain";
    private const string CollapsedGroupsPreference = "Sidebar.CollapsedDomainGroups";
    private MainViewModel? _viewModel;
    private PublicSuffixRules? _suffixRules;
    private ObservableCollection<SidebarAuthorityGroup> _groups = [];
    private bool _grouped;
    private bool _domainRefreshQueued;
    private bool _changingPresentation;

    public Sidebar()
    {
        InitializeComponent();
    }

    public void FocusFilter()
    {
        FilterEntry?.Focus();
    }

    private void OnStructureNodeClicked(object? sender, EventArgs e)
    {
        if (sender is Button { CommandParameter: Services.UrlStructureNode node })
            _viewModel?.OpenStructureNodeCommand.Execute(node);
    }

    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();
        if (DomainList is null) return;
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.VisibleDomains.CollectionChanged -= OnVisibleDomainsChanged;
        }

        _viewModel = BindingContext as MainViewModel;
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.VisibleDomains.CollectionChanged += OnVisibleDomainsChanged;
        }
        RefreshDomainList();
    }

    private async void OnSidebarLoaded(object? sender, EventArgs e)
    {
        Loaded -= OnSidebarLoaded;
        if (!Services.AppProfile.IsIsolated && Preferences.Default.Get(GroupViewPreference, false))
            await EnableGroupingAsync();
    }

    private async void OnGroupModeClicked(object? sender, EventArgs e)
    {
        if (_grouped)
        {
            _grouped = false;
            RefreshDomainList();
        }
        else await EnableGroupingAsync();

        if (!Services.AppProfile.IsIsolated) Preferences.Default.Set(GroupViewPreference, _grouped);
    }

    private async Task EnableGroupingAsync()
    {
        if (_suffixRules == null)
        {
            GroupModeButton.IsEnabled = false;
            try
            {
                using var reader = new StreamReader(await FileSystem.OpenAppPackageFileAsync("public_suffix_list.dat"));
                _suffixRules = await Task.Run(() => PublicSuffixRules.Parse(reader));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException)
            {
                CrashLogger.Log("Load packaged Public Suffix List", error);
                if (Shell.Current?.CurrentPage is { } page)
                    await page.DisplayAlert("Cannot group authorities", "The packaged Public Suffix List could not be loaded.", "OK");
                return;
            }
            finally { GroupModeButton.IsEnabled = true; }
        }

        _grouped = true;
        RefreshDomainList();
    }

    private void RefreshDomainList()
    {
        _domainRefreshQueued = false;
        _changingPresentation = true;
        try
        {
            if (DomainList.IsGrouped != _grouped)
            {
                // Neither native adapter should interpret the other mode's item shape.
                DomainList.ItemsSource = Array.Empty<DomainEntry>();
                DomainList.IsGrouped = _grouped;
            }
            if (_grouped)
            {
                _groups = new(BuildGroups());
                DomainList.ItemsSource = _groups;
            }
            else
            {
                _groups.Clear();
                DomainList.ItemsSource = _viewModel?.VisibleDomains;
            }
            ShowEmptyState();
            GroupModeButton.Text = _grouped ? "Show flat list" : "Group by domain";
        }
        finally { _changingPresentation = false; }
        SynchronizeSelection();
    }

    private IEnumerable<SidebarAuthorityGroup> BuildGroups()
    {
        if (_viewModel == null || _suffixRules == null) yield break;
        var groups = new Dictionary<string, List<DomainEntry>>(StringComparer.Ordinal);
        foreach (var domain in _viewModel.VisibleDomains)
        {
            var name = _suffixRules.GetGroupKey(domain.Name);
            if (!groups.TryGetValue(name, out var children)) groups.Add(name, children = []);
            children.Add(domain); // VisibleDomains is already sorted by exact authority.
        }
        foreach (var (name, children) in groups.OrderBy(static group => group.Key, StringComparer.Ordinal))
            yield return CreateGroup(name, children);
    }

    private static SidebarAuthorityGroup CreateGroup(string name, List<DomainEntry> children) =>
        new(name, children, Services.AppProfile.IsIsolated || !Preferences.Default.Get(name, false, CollapsedGroupsPreference));

    private void OnVisibleDomainsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ShowEmptyState();
        if (_domainRefreshQueued) return;
        if (!_grouped || e.Action is not (NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Remove))
        {
            if (!_grouped && _viewModel?.SelectedDomainKey == null) return;
            // Wait for filtering to finish repopulating the source and for native selection to settle.
            _domainRefreshQueued = true;
            if (!Dispatcher.Dispatch(CompleteDomainRefresh)) CompleteDomainRefresh();
            return;
        }

        _changingPresentation = true;
        try
        {
            if (e.NewItems != null)
                foreach (DomainEntry domain in e.NewItems)
                {
                    var name = _suffixRules!.GetGroupKey(domain.Name);
                    var position = FindGroupPosition(name);
                    if (position < _groups.Count && _groups[position].Name == name)
                        _groups[position].AddAuthority(domain);
                    else
                        _groups.Insert(position, CreateGroup(name, [domain]));
                }

            if (e.OldItems != null)
                foreach (DomainEntry domain in e.OldItems)
                {
                    var name = _suffixRules!.GetGroupKey(domain.Name);
                    var position = FindGroupPosition(name);
                    if (position >= _groups.Count || _groups[position].Name != name) continue;
                    if (_groups[position].AuthorityCount == 1) _groups.RemoveAt(position);
                    else _groups[position].RemoveAuthority(domain);
                }
        }
        finally { _changingPresentation = false; }
        SynchronizeSelection();
    }

    private void CompleteDomainRefresh()
    {
        if (!_domainRefreshQueued) return;
        _domainRefreshQueued = false;
        if (_grouped) RefreshDomainList();
        else SynchronizeSelection();
    }

    private void ShowEmptyState() =>
        NoMatchingDomains.IsVisible = _viewModel is not { IsSidebarCollapsed: true } &&
            _viewModel?.VisibleDomains.Count is null or 0;

    private int FindGroupPosition(string name)
    {
        var left = 0;
        var right = _groups.Count;
        while (left < right)
        {
            var middle = left + (right - left) / 2;
            if (string.CompareOrdinal(_groups[middle].Name, name) < 0) left = middle + 1;
            else right = middle;
        }
        return left;
    }

    private void OnGroupHeaderClicked(object? sender, EventArgs e)
    {
        if (sender is not Button button || button.BindingContext is not SidebarAuthorityGroup group) return;
        var expanded = !group.IsExpanded;
        if (!Services.AppProfile.IsIsolated)
        {
            if (expanded) Preferences.Default.Remove(group.Name, CollapsedGroupsPreference);
            else Preferences.Default.Set(group.Name, true, CollapsedGroupsPreference);
        }

        _changingPresentation = true;
        try { group.SetExpanded(expanded); }
        finally { _changingPresentation = false; }
        SynchronizeSelection();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedDomainKey))
            SynchronizeSelection();
        else if (e.PropertyName == nameof(MainViewModel.IsSidebarCollapsed))
            ShowEmptyState();
    }

    private void SynchronizeSelection()
    {
        if (_changingPresentation) return;
        var selected = FindVisibleAuthority();
        if (ReferenceEquals(DomainList.SelectedItem, selected)) return;

        _changingPresentation = true;
        try { DomainList.SelectedItem = selected; }
        finally { _changingPresentation = false; }
    }

    private DomainEntry? FindVisibleAuthority()
    {
        if (_viewModel is not { } vm || vm.SelectedDomainKey is not { } authority) return null;
        IReadOnlyList<DomainEntry> domains;
        if (_grouped)
        {
            var name = _suffixRules!.GetGroupKey(authority);
            var position = FindGroupPosition(name);
            if (position >= _groups.Count || _groups[position].Name != name) return null;
            domains = _groups[position];
        }
        else domains = vm.VisibleDomains;

        var index = SidebarAuthorityGroup.FindAuthorityPosition(domains, authority);
        return index < domains.Count && domains[index].Name == authority ? domains[index] : null;
    }

    private void OnDomainSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_changingPresentation || _viewModel == null ||
            e.CurrentSelection.FirstOrDefault() is not DomainEntry domain ||
            ReferenceEquals(_viewModel.SelectedDomain, domain)) return;

        _changingPresentation = true;
        try { _viewModel.ShowDomainCommand.Execute(domain); }
        finally { _changingPresentation = false; }
        SynchronizeSelection();
    }

    private void OnDomainRowLoaded(object? sender, EventArgs e)
    {
        if (sender is not Grid row || FlyoutBase.GetContextFlyout(row) != null) return;
        var flyout = new MenuFlyout();
        Add("Show requests", vm => vm.ShowDomainCommand);
        Add("Copy authority", vm => vm.CopyDomainCommand);
        Add("Copy latest URL", vm => vm.CopyDomainUrlCommand);
        Add("Favorite / unfavorite", vm => vm.ToggleFavoriteCommand);
        Add("Enable SSL proxying", vm => vm.EnableDomainSslCommand);
        Add("Disable SSL proxying", vm => vm.DisableDomainSslCommand);
        Add("Create breakpoint", vm => vm.NewDomainBreakpointCommand);
        Add("Create Map Local rule", vm => vm.NewDomainMapLocalCommand);
        Add("Toggle exclusion from view", vm => vm.ToggleDomainExclusionCommand);
        Add("Export domain traffic", vm => vm.SaveDomainHarCommand);
        Add("Clear domain requests", vm => vm.ClearDomainCommand);
        FlyoutBase.SetContextFlyout(row, flyout);

        void Add(string text, Func<MainViewModel, System.Windows.Input.ICommand> getCommand)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Clicked += (_, _) =>
            {
                if (BindingContext is not MainViewModel vm || row.BindingContext is not DomainEntry domain) return;
                var command = getCommand(vm);
                if (command.CanExecute(domain)) command.Execute(domain);
            };
            flyout.Add(item);
        }
    }
}

public sealed class SidebarAuthorityGroup : ObservableCollection<DomainEntry>
{
    private readonly List<DomainEntry> _children;

    public string Name { get; }
    public string HeaderText => IsExpanded ? $"▾ {Name}" : $"▸ {Name}";
    internal bool IsExpanded { get; private set; }
    internal int AuthorityCount => _children.Count;

    internal SidebarAuthorityGroup(string name, List<DomainEntry> children, bool expanded)
        : base(expanded ? children : [])
    {
        Name = name;
        _children = children;
        IsExpanded = expanded;
    }

    internal static int FindAuthorityPosition(IReadOnlyList<DomainEntry> entries, string name)
    {
        var left = 0;
        var right = entries.Count;
        while (left < right)
        {
            var middle = left + (right - left) / 2;
            if (string.CompareOrdinal(entries[middle].Name, name) < 0) left = middle + 1;
            else right = middle;
        }
        return left;
    }

    internal void AddAuthority(DomainEntry domain)
    {
        var index = FindAuthorityPosition(_children, domain.Name);
        _children.Insert(index, domain);
        if (IsExpanded) Insert(index, domain);
    }

    internal void RemoveAuthority(DomainEntry domain)
    {
        var index = FindAuthorityPosition(_children, domain.Name);
        if (index >= _children.Count || _children[index].Name != domain.Name) return;
        _children.RemoveAt(index);
        if (IsExpanded) RemoveAt(index);
    }

    internal void SetExpanded(bool expanded)
    {
        CheckReentrancy();
        IsExpanded = expanded;
        if (expanded)
        {
            foreach (var domain in _children) Items.Add(domain);
        }
        else Items.Clear();
        OnPropertyChanged(new(nameof(HeaderText)));
        OnPropertyChanged(new(nameof(Count)));
        OnPropertyChanged(new("Item[]"));
        OnCollectionChanged(new(NotifyCollectionChangedAction.Reset));
    }
}

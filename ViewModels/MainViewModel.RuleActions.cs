using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Models;

namespace ProxyGuy.ViewModels;

public partial class MainViewModel
{
    private readonly HashSet<string> _excludedAuthorities = new(StringComparer.Ordinal);
    [ObservableProperty] private int excludedAuthorityCount;

    [RelayCommand] private Task NewRequestBreakpoint(RequestItem? row) => OpenRuleDraftAsync(row?.Url, row?.Method, mapLocal: false);
    [RelayCommand] private Task NewRequestMapLocal(RequestItem? row) => OpenRuleDraftAsync(row?.Url, row?.Method, mapLocal: true);
    [RelayCommand] private Task NewDomainBreakpoint(DomainEntry? domain) => OpenRuleDraftAsync(AuthorityPattern(domain), null, mapLocal: false);
    [RelayCommand] private Task NewDomainMapLocal(DomainEntry? domain) => OpenRuleDraftAsync(AuthorityPattern(domain), null, mapLocal: true);

    [RelayCommand]
    private void EnableRequestSsl(RequestItem? row)
    {
        if (row != null) SetDomainSsl(new DomainEntry { Name = row.Host }, true);
    }

    [RelayCommand]
    private async Task CopyDomainUrl(DomainEntry? domain)
    {
        if (domain == null || _session.LatestInAuthority(domain.Name) is not { } latest)
        {
            Notice = "No retained URL for this authority.";
            return;
        }
        await Clipboard.SetTextAsync(latest.Url);
    }

    [RelayCommand]
    private void ToggleDomainExclusion(DomainEntry? domain)
    {
        if (domain == null) return;
        if (!_excludedAuthorities.Remove(domain.Name)) _excludedAuthorities.Add(domain.Name);
        ExcludedAuthorityCount = _excludedAuthorities.Count;
        QueueFilter(immediate: true);
        Notice = _excludedAuthorities.Contains(domain.Name)
            ? $"{domain.Name} excluded from the traffic view only. Capture is unchanged."
            : $"{domain.Name} is visible again.";
    }

    private static string? AuthorityPattern(DomainEntry? domain) => domain == null || domain.Name == "(unknown)"
        ? null : $"*://{domain.Name}/*";

    private async Task OpenRuleDraftAsync(string? pattern, string? method, bool mapLocal)
    {
        if (string.IsNullOrWhiteSpace(pattern) || Shell.Current is not { } shell) return;
        if (mapLocal)
        {
            var page = new Views.MapLocalPage();
            if (page.BindingContext is MapLocalViewModel vm)
            {
                vm.NewPattern = pattern;
                vm.NewMethod = method ?? "";
            }
            await shell.Navigation.PushAsync(page);
        }
        else
        {
            var page = new Views.BreakpointPage();
            if (page.BindingContext is BreakpointViewModel vm) vm.NewPattern = pattern;
            await shell.Navigation.PushAsync(page);
        }
    }
}

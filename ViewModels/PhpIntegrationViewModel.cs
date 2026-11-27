using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Storage;
using ProxyGuy.Services;

namespace ProxyGuy.ViewModels;

public partial class PhpIntegrationViewModel : ObservableObject
{
    public PhpIntegrationManager Manager => PhpIntegrationManager.Instance;

    [RelayCommand]
    private async Task AddPath()
    {
        try
        {
            var result = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Select PHP configuration (.ini)" });
            if (result is not null && !Manager.AddPath(result.FullPath))
                await ShowAlert("PHP integration", "Select a local PHP .ini file.");
        }
        catch (Exception)
        {
            await ShowAlert("PHP integration", "Could not select a local configuration file.");
        }
    }

    /// <summary>Detects PHP configuration candidates and lets the user choose one.</summary>
    /// <returns>A task that completes after any candidate selection.</returns>
    [RelayCommand]
    private async Task DetectPath()
    {
        var page = Shell.Current?.CurrentPage ?? Application.Current?.Windows.FirstOrDefault()?.Page;
        if (page is null) return;
        try
        {
            var candidates = PhpIntegrationManager.DetectPaths()
                .Except(Manager.PhpIniPaths, PhpIniLease.PathComparer).ToArray();
            if (candidates.Length == 0)
            {
                await ShowAlert("PHP integration", "No new php.ini was found using PHPRC or PATH. Select your server's configuration manually.");
                return;
            }
            var selected = await page.DisplayActionSheetAsync("Select a detected PHP configuration", "Cancel", null, candidates);
            if (selected is not null && candidates.Contains(selected, PhpIniLease.PathComparer))
                Manager.AddPath(selected);
        }
        catch (Exception ex) when (PhpIniLease.IsFileFailure(ex))
        {
            await ShowAlert("PHP integration", "Could not inspect PHPRC or PATH. Select the configuration manually.");
        }
    }

    [RelayCommand]
    private async Task SelectDefaultCaBundle()
    {
        try
        {
            var result = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Select PHP's existing CA bundle (PEM)" });
            if (result is null) return;
            if (!PhpIniLease.IsLocalPath(result.FullPath))
            {
                await ShowAlert("PHP integration", "Select a local CA bundle that PHP already trusts.");
                return;
            }
            Manager.DefaultCaBundlePath = Path.GetFullPath(result.FullPath);
        }
        catch (Exception)
        {
            await ShowAlert("PHP integration", "Could not select a local CA bundle.");
        }
    }

    [RelayCommand]
    private void ClearDefaultCaBundle() => Manager.DefaultCaBundlePath = null;

    [RelayCommand]
    private void RemovePath(string path)
    {
        Manager.PhpIniPaths.Remove(path);
    }

    /// <summary>Displays PHP integration feedback on the active workspace page.</summary>
    /// <param name="title">Dialog title.</param>
    /// <param name="message">Dialog content.</param>
    /// <returns>A task that completes when the dialog closes.</returns>
    private static Task ShowAlert(string title, string message)
    {
        var page = Shell.Current?.CurrentPage ?? Application.Current?.Windows.FirstOrDefault()?.Page;
        if (page == null)
            return Task.CompletedTask;

        return page.DisplayAlertAsync(title, message, "OK");
    }
}

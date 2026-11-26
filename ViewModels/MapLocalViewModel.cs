using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using ProxyGuy.Models;
using ProxyGuy.Services;

namespace ProxyGuy.ViewModels;

public partial class MapLocalViewModel : ObservableObject
{
    private static readonly RuleManager Manager = RuleManager.Instance;

    [ObservableProperty]
    private IReadOnlyList<MapLocalRule> rules;

    [ObservableProperty]
    private string newPattern = string.Empty;

    [ObservableProperty]
    private string newFilePath = string.Empty;

    [ObservableProperty]
    private string newMethod = string.Empty;

    [ObservableProperty]
    private string newStatusCode = "200";

    [ObservableProperty]
    private string newPriority = "0";

    [ObservableProperty]
    private string newContentType = string.Empty;

    [ObservableProperty]
    private string newHeaders = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? errorMessage;

    public bool HasError => ErrorMessage is not null;

    public MapLocalViewModel()
    {
        var viewModel = new WeakReference<MapLocalViewModel>(this);
        Manager.RulesChanged += OnRulesChanged;
        rules = Manager.GetSnapshot();

        void OnRulesChanged(object? sender, EventArgs args)
        {
            if (viewModel.TryGetTarget(out var target))
                MainThread.BeginInvokeOnMainThread(target.RefreshRules);
            else
                Manager.RulesChanged -= OnRulesChanged;
        }
    }

    private void RefreshRules() => Rules = Manager.GetSnapshot();

    [RelayCommand]
    private async Task PickFile()
    {
        ErrorMessage = null;
        try
        {
            var result = await FilePicker.Default.PickAsync();
            if (result is null)
                return;

            RuleManager.ValidateLocalFile(result.FullPath);
            NewFilePath = result.FullPath;
        }
        catch (OperationCanceledException)
        {
            // The picker can also signal dismissal via cancellation.
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not select the local file: {ex.Message}";
        }
    }

    [RelayCommand]
    private void AddRule()
    {
        ErrorMessage = null;
        if (!int.TryParse(NewStatusCode, NumberStyles.Integer, CultureInfo.InvariantCulture, out var statusCode))
        {
            ErrorMessage = "Enter a final HTTP status between 200 and 599.";
            return;
        }

        if (!int.TryParse(NewPriority, NumberStyles.Integer, CultureInfo.InvariantCulture, out var priority))
        {
            ErrorMessage = "Enter a whole number for the rule priority.";
            return;
        }

        try
        {
            Manager.AddRule(new MapLocalRule
            {
                UrlPattern = NewPattern,
                LocalFilePath = NewFilePath,
                Method = NewMethod,
                StatusCode = statusCode,
                Priority = priority,
                ContentTypeOverride = NewContentType,
                ResponseHeadersText = NewHeaders
            });
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SecurityException)
        {
            ErrorMessage = ex.Message;
            return;
        }

        NewPattern = string.Empty;
        NewFilePath = string.Empty;
        NewMethod = string.Empty;
        NewStatusCode = "200";
        NewPriority = "0";
        NewContentType = string.Empty;
        NewHeaders = string.Empty;
    }

    [RelayCommand]
    private void RemoveRule(MapLocalRule? rule)
    {
        if (rule is not null)
            Manager.RemoveRule(rule);
    }

    [RelayCommand]
    private void ToggleRule(MapLocalRule? rule)
    {
        if (rule is not null)
            Manager.ToggleRule(rule);
    }
}

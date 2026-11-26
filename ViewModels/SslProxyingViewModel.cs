using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Models;
using ProxyGuy.Services;

namespace ProxyGuy.ViewModels;

public partial class SslProxyingViewModel : ObservableObject
{
    public ObservableCollection<SslRule> Rules => SslManager.Instance.Rules;

    [ObservableProperty]
    private string newHostPattern = "";

    [ObservableProperty]
    private string ruleFeedback = string.Empty;

    [RelayCommand]
    private void AddRule()
    {
        if (!SslManager.Instance.AddRule(NewHostPattern))
        {
            RuleFeedback = "Enter a new host name or a wildcard such as *.example.com, without a scheme or port.";
            return;
        }

        NewHostPattern = string.Empty;
        RuleFeedback = string.Empty;
    }

    [RelayCommand]
    private void RemoveRule(SslRule rule)
    {
        if (rule == null) return;
        SslManager.Instance.RemoveRule(rule);
    }
}

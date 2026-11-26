using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Models;
using ProxyGuy.Views;

namespace ProxyGuy.ViewModels;

public partial class MainViewModel
{
    [RelayCommand]
    private async Task CompareSelected()
    {
        if (SelectedRequests.Count != 2 || SelectedRequests[0] is not RequestItem first ||
            SelectedRequests[1] is not RequestItem second || first.Id == second.Id)
        {
            Notice = "Select exactly two requests to compare.";
            return;
        }

        if (!_session.TryGet(first.Id, out var left) || !_session.TryGet(second.Id, out var right))
        {
            Notice = "One or both selected requests are no longer retained.";
            return;
        }

        if (Shell.Current?.CurrentPage is not { } page) return;
        try
        {
            await page.Navigation.PushModalAsync(new TrafficComparisonPage(left, right));
        }
        catch (Exception ex)
        {
            Notice = "Could not open the request comparison.";
            CrashLogger.Log("Traffic comparison", ex);
        }
    }
}

using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Views;

namespace ProxyGuy.ViewModels;

public partial class MainViewModel
{
    [RelayCommand]
    private async Task CompareSelected()
    {
        var selection = SelectedIds;
        if (selection.Count != 2 || selection[0] == selection[1])
        {
            Notice = "Select exactly two requests to compare.";
            return;
        }

        if (!_session.TryGet(selection[0], out var left) || !_session.TryGet(selection[1], out var right))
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

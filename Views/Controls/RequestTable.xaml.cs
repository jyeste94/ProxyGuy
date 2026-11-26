using ProxyGuy.Models;
using ProxyGuy.ViewModels;

namespace ProxyGuy.Views.Controls;

public partial class RequestTable : ContentView
{
    public RequestTable()
    {
        InitializeComponent();
    }

    private MainViewModel? Workspace => BindingContext as MainViewModel;

    public void FocusFilter() => SearchEntry.Focus();

    public void Jump(bool latest)
    {
        if (!IsVisible || Workspace is not { VisibleRequests.Count: > 0 } vm) return;
        var rows = vm.VisibleRequests;
        if (vm.DisplayOrder.Column == "ID")
        {
            var end = latest != vm.DisplayOrder.Descending;
            RequestsCollection.ScrollTo(end ? rows.Count - 1 : 0, position: end ? ScrollToPosition.End : ScrollToPosition.Start, animate: false);
        }
        else
        {
            var target = latest ? rows.MaxBy(row => row.Id) : rows.MinBy(row => row.Id);
            RequestsCollection.ScrollTo(target, position: ScrollToPosition.Center, animate: false);
        }
    }

    public void RestoreSelection()
    {
        if (Workspace is { } vm) RequestsCollection.UpdateSelectedItems(vm.SelectedRequests);
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        Workspace?.SetSelection(e.CurrentSelection.ToList());

    private void OnScrolled(object? sender, ItemsViewScrolledEventArgs e)
    {
        if (Workspace is { FollowLive: true, IsProjecting: false } vm &&
            e.VerticalDelta < 0 && e.LastVisibleItemIndex < vm.VisibleRequests.Count - 1)
            vm.FollowLive = false;
    }

    private void OnRequestRowLoaded(object? sender, EventArgs e)
    {
        if (sender is Grid loaded) ApplyRealizedRow(loaded);
        if (sender is not Grid row || FlyoutBase.GetContextFlyout(row) != null) return;
        var flyout = new MenuFlyout();
        Add("Copy URL", vm => vm.CopyUrlCommand);
        Add("Copy as cURL", vm => vm.CopyCurlCommand);
        Add("Copy as Raw HTTP", vm => vm.CopyRawHttpCommand);
        Add("Copy request headers", vm => vm.CopyRequestHeadersCommand);
        Add("Copy response headers", vm => vm.CopyResponseHeadersCommand);
        Add("Copy request body", vm => vm.CopyRequestBodyCommand);
        Add("Copy response body", vm => vm.CopyResponseBodyCommand);
        Add("Open in Composer", vm => vm.OpenComposerCommand);
        Add("Create breakpoint", vm => vm.NewRequestBreakpointCommand);
        Add("Create Map Local rule", vm => vm.NewRequestMapLocalCommand);
        Add("Enable SSL proxying", vm => vm.EnableRequestSslCommand);
        Add("Pin / unpin", vm => vm.TogglePinCommand);
        Add("Compare selected", vm => vm.CompareSelectedCommand, useRow: false);
        Add("Save response body", vm => vm.SaveResponseBodyCommand);
        Add("Export as HAR", vm => vm.SaveRequestCommand);
        flyout.Add(new MenuFlyoutSeparator());
        Add("Delete selected requests", vm => vm.DeleteSelectedCommand, useRow: false);
        FlyoutBase.SetContextFlyout(row, flyout);

        void Add(string text, Func<MainViewModel, System.Windows.Input.ICommand> getCommand, bool useRow = true)
        {
            var menuItem = new MenuFlyoutItem { Text = text };
            menuItem.Clicked += (_, _) =>
            {
                if (Workspace is not { } vm || row.BindingContext is not RequestItem request) return;
                var command = getCommand(vm);
                var parameter = useRow ? request : null;
                if (command.CanExecute(parameter)) command.Execute(parameter);
            };
            flyout.Add(menuItem);
        }
    }
}
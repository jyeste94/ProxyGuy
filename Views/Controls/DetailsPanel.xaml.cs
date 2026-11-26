using System.Globalization;
using ProxyGuy.Helpers;
using ProxyGuy.ViewModels;

namespace ProxyGuy.Views.Controls;

public partial class DetailsPanel : ContentView
{
    public DetailsPanel()
    {
        InitializeComponent();
    }

    private async void ChangeJsonRow(object? sender, EventArgs args)
    {
        if (sender is not Button { BindingContext: JsonTreeRow row } ||
            BindingContext is not RequestInspectorViewModel inspector) return;
        var collapsed = await inspector.ChangeJsonRowAsync(row);
        if (collapsed is not null)
            JsonTreeView.ScrollTo(collapsed, position: ScrollToPosition.MakeVisible, animate: false);
    }
}

public sealed class InspectorViewerContentType : IMultiValueConverter
{
    public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture) => values switch
    {
        ["Raw", _, _] => "message/http",
        ["Hex", _, _] => "application/octet-stream",
        [_, "Request", RequestInfo request] => request.RequestPayload.ContentType,
        [_, "Response", RequestInfo response] => response.ResponsePayload.ContentType,
        _ => null
    };

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
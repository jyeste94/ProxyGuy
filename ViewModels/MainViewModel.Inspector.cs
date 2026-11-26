using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ProxyGuy.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MessageFocusLabel))]
    private string? focusedMessage;

    public string MessageFocusLabel => FocusedMessage is null ? "Maximize pane" : "Restore panes";

    [RelayCommand]
    private void ToggleMessageFocus(string? direction)
    {
        if (direction is not ("Request" or "Response")) return;
        FocusedMessage = FocusedMessage == direction ? null : direction;
        UpdateInspectors(GetCurrentSnapshot());
    }
}

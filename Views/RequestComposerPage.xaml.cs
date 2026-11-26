using ProxyGuy.ViewModels;

namespace ProxyGuy.Views;

public partial class RequestComposerPage : ContentPage
{
    private readonly RequestComposerViewModel _viewModel;
    private bool _isClosing;

    public RequestComposerPage(RequestComposerViewModel vm)
    {
        InitializeComponent();
        _viewModel = vm;
        BindingContext = vm;
    }

    protected override void OnDisappearing()
    {
        _viewModel.CancelSend();
        base.OnDisappearing();
    }

    private async void OnSendClicked(object? sender, EventArgs e)
    {
        if (!_isClosing)
            await _viewModel.SendAsync(message => DisplayAlert("Confirmar envío", message, "Enviar", "Volver"));
    }

    private async void OnCloseClicked(object? sender, EventArgs e)
    {
        if (_isClosing)
            return;

        _isClosing = true;
        _viewModel.CancelSend();
        try
        {
            await Navigation.PopModalAsync();
        }
        finally
        {
            _isClosing = false;
        }
    }
}

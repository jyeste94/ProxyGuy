using Microsoft.Maui.Controls;
using ProxyGuy.ViewModels;

namespace ProxyGuy.Views;

public partial class CertificatePage : ContentPage
{
    public CertificatePage()
    {
        InitializeComponent();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (BindingContext is CertificateViewModel viewModel)
            viewModel.RefreshStatusCommand.Execute(null);
    }
}

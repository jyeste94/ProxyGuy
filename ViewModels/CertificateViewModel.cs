using System;
using System.IO;
using System.Threading;
using System.Text;
using CommunityToolkit.Maui.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Maui.Controls;
using ProxyGuy.Helpers;

namespace ProxyGuy.ViewModels;

public partial class CertificateViewModel : ObservableObject
{
    [ObservableProperty]
    private bool certificateExists;

    [ObservableProperty]
    private string fingerprint = string.Empty;

    [ObservableProperty]
    private string statusMessage = string.Empty;

    public string InstallInstructions => CertificateHelper.GetInstallationInstructions();

    public bool ManagesTrustInApp => OperatingSystem.IsWindows();

    [ObservableProperty]
    private bool canChangeTrust;

    [RelayCommand]
    private void RefreshStatus()
    {
        using var certificate = CertificateHelper.GetPublicCertificate();
        CertificateExists = certificate is not null;
        CanChangeTrust = CertificateExists && ManagesTrustInApp;
        Fingerprint = certificate is null ? string.Empty : CertificateHelper.GetFingerprint(certificate);
        if (certificate is null)
        {
            StatusMessage = "Inicia el proxy para cargar o generar el certificado raíz.";
            return;
        }

        try
        {
            StatusMessage = CertificateHelper.IsTrusted(certificate)
                ? "El sistema confía en este certificado raíz."
                : "El sistema no confía en este certificado raíz.";
        }
        catch (Exception ex)
        {
            CrashLogger.Log("CertificateViewModel.RefreshStatus", ex);
            StatusMessage = "No se pudo comprobar la confianza del sistema. Verifica la huella en el almacén del sistema.";
        }
    }

    [RelayCommand]
    private Task ExportDer() => ExportPublicCertificateAsync(pem: false);

    [RelayCommand]
    private Task ExportPem() => ExportPublicCertificateAsync(pem: true);

    private static async Task ExportPublicCertificateAsync(bool pem)
    {
        try
        {
            using var certificate = CertificateHelper.GetPublicCertificate();
            if (certificate is null)
            {
                await ShowAlert("Certificado no disponible", "Inicia el proxy para cargar o generar el certificado raíz.");
                return;
            }

            var bytes = pem ? Encoding.ASCII.GetBytes(certificate.ExportCertificatePem() + "\n") : certificate.RawData;
            using var stream = new MemoryStream(bytes, writable: false);
            var fileName = pem ? "ProxyGuy_Root.pem" : "ProxyGuy_Root.cer";
            var result = await FileSaver.Default.SaveAsync(fileName, stream, CancellationToken.None);
            if (result.IsSuccessful)
                await ShowAlert("Certificado exportado", $"Certificado público guardado en: {result.FilePath}");
            else if (result.Exception is not null and not OperationCanceledException)
                throw result.Exception;
        }
        catch (Exception ex)
        {
            CrashLogger.Log("CertificateViewModel.ExportPublicCertificate", ex);
            await ShowAlert("Error al exportar", ex.Message);
        }
    }

    [RelayCommand]
    private Task InstallCertificate() => ChangeTrustAsync(trust: true);

    [RelayCommand]
    private Task UninstallCertificate() => ChangeTrustAsync(trust: false);

    /// <summary>Confirms the active fingerprint before changing Windows trust.</summary>
    /// <param name="trust">Whether to add or remove trust.</param>
    /// <returns>A task that completes after the user decision and any store update.</returns>
    private async Task ChangeTrustAsync(bool trust)
    {
        var fingerprint = Fingerprint;
        var page = Shell.Current?.CurrentPage ?? Application.Current?.Windows.FirstOrDefault()?.Page;
        if (!CanChangeTrust || page is null)
            return;

        var confirmed = trust
            ? await page.DisplayAlertAsync("¿Confiar en el certificado raíz?",
                "Windows confiará en certificados HTTPS firmados por ProxyGuy para tu usuario. " +
                "Esto permite inspeccionar el tráfico HTTPS de los hosts de la lista SSL. " +
                $"Acepta sólo si deseas permitir esta inspección.\n\nSHA-256: {fingerprint}", "Confiar", "Cancelar")
            : await page.DisplayAlertAsync("¿Retirar la confianza?",
                $"Se quitará la confianza para tu usuario en este certificado raíz.\n\nSHA-256: {fingerprint}",
                "Retirar confianza", "Cancelar");
        if (!confirmed)
            return;

        try
        {
            await CertificateHelper.SetWindowsTrustAsync(fingerprint, trust);
        }
        catch (Exception ex)
        {
            CrashLogger.Log("CertificateViewModel.ChangeTrust", ex);
            await ShowAlert("No se pudo cambiar la confianza", ex.Message);
        }
        finally
        {
            RefreshStatus();
        }
    }

    /// <summary>Displays certificate feedback on the active workspace page.</summary>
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

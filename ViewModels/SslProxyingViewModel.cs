using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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

    /// <summary>Prompts for a public origin CA and confirms its fingerprint before assigning exact-host trust.</summary>
    /// <param name="rule">Exact host rule to update.</param>
    /// <returns>A task that completes when the import or cancellation finishes.</returns>
    [RelayCommand]
    private async Task SetOriginRootAsync(SslRule? rule)
    {
        if (rule is null || Shell.Current?.CurrentPage is not { } page) return;
        if (rule.HostPattern.StartsWith("*.", StringComparison.Ordinal))
        {
            RuleFeedback = "A private origin CA can only be scoped to an exact host.";
            return;
        }

        try
        {
            var result = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Select one public CA certificate (PEM or DER)" });
            if (result is null) return;
            await using var input = await result.OpenReadAsync();
            var bytes = new byte[TlsOriginTrust.MaxCertificateBytes + 1];
            var count = await input.ReadAtLeastAsync(bytes, bytes.Length, false);
            if (!TlsOriginTrust.TryReadRoot(bytes.AsSpan(0, count), out var root))
            {
                RuleFeedback = "Choose one public root CA certificate, not a leaf, bundle, or private key.";
                return;
            }

            using var certificate = X509CertificateLoader.LoadCertificate(root);
            var fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            if (!await page.DisplayAlertAsync("Trust this origin CA for one host?",
                    $"{rule.HostPattern}\nSHA-256: {fingerprint}\nApplies only to new upstream TLS connections in ProxyGuy. Does not change the system trust store.", "Trust for host", "Cancel"))
                return;
            if (SslManager.Instance.SetOriginRoot(rule, root))
                RuleFeedback = $"Private origin CA saved for {rule.HostPattern}.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or CryptographicException)
        {
            RuleFeedback = "Could not read the selected CA certificate.";
        }
    }

    [RelayCommand]
    private void RemoveOriginRoot(SslRule? rule)
    {
        if (rule is not null && SslManager.Instance.SetOriginRoot(rule, null))
            RuleFeedback = $"Removed private origin CA for {rule.HostPattern}; system origin trust remains.";
    }

    [RelayCommand]
    private void RemoveRule(SslRule rule)
    {
        if (rule == null) return;
        SslManager.Instance.RemoveRule(rule);
    }
}

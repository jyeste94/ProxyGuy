using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ProxyGuy.Services;

internal static class TlsOriginTrust
{
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
    internal const int MaxCertificateBytes = 32 * 1024;

    /// <summary>Reads a single public root CA from bounded DER or PEM input.</summary>
    /// <param name="file">Certificate file contents.</param>
    /// <param name="der">Validated certificate in DER form.</param>
    /// <returns>Whether the input is a supported root certificate.</returns>
    internal static bool TryReadRoot(ReadOnlySpan<byte> file, out byte[] der)
    {
        der = [];
        if (file.IsEmpty || file.Length > MaxCertificateBytes) return false;
        try
        {
            var content = System.Text.Encoding.UTF8.GetString(file).AsSpan().Trim();
            byte[] encoded;
            if (PemEncoding.TryFind(content, out var pem))
            {
                if (!content[pem.Label].SequenceEqual("CERTIFICATE") || !content[..pem.Location.Start].Trim().IsEmpty ||
                    !content[pem.Location.End..].Trim().IsEmpty) return false;
                encoded = Convert.FromBase64String(content[pem.Base64Data].ToString());
            }
            else encoded = file.ToArray();
            if (X509Certificate2.GetCertContentType(encoded) != X509ContentType.Cert) return false;
            using var root = X509CertificateLoader.LoadCertificate(encoded);
            if (!root.SubjectName.RawData.AsSpan().SequenceEqual(root.IssuerName.RawData) ||
                root.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault()?.CertificateAuthority != true ||
                root.Extensions.OfType<X509KeyUsageExtension>().SingleOrDefault() is { KeyUsages: var usage } &&
                (usage & X509KeyUsageFlags.KeyCertSign) == 0) return false;
            der = root.RawData;
            return true;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Accepts normal platform trust or checks chain-only errors against the selected origin root.</summary>
    /// <param name="errors">TLS validation errors from the platform.</param>
    /// <param name="certificate">Certificate presented by the origin.</param>
    /// <param name="platformChain">Platform chain, used only to find intermediate certificates.</param>
    /// <param name="selectedRoot">Public DER root explicitly configured for the origin.</param>
    /// <returns>Whether the origin certificate should be accepted.</returns>
    internal static bool IsAccepted(SslPolicyErrors errors, X509Certificate? certificate, X509Chain? platformChain,
        byte[]? selectedRoot)
    {
        if (errors == SslPolicyErrors.None) return true;
        // The TLS stack remains responsible for identity checks; do not replace its hostname decision.
        if (errors != SslPolicyErrors.RemoteCertificateChainErrors || certificate is null || selectedRoot is null)
            return false;
        try
        {
            using var leaf = new X509Certificate2(certificate);
            using var root = X509CertificateLoader.LoadCertificate(selectedRoot);
            using var chain = new X509Chain();
            var policy = chain.ChainPolicy;
            policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.Add(root);
            policy.ApplicationPolicy.Add(new Oid(ServerAuthentication));
            policy.DisableCertificateDownloads = true;
            policy.RevocationMode = X509RevocationMode.NoCheck;
            if (platformChain is not null)
                for (var i = 1; i < platformChain.ChainElements.Count; i++)
                    policy.ExtraStore.Add(platformChain.ChainElements[i].Certificate);
            return chain.Build(leaf);
        }
        catch (CryptographicException) { return false; }
    }
}

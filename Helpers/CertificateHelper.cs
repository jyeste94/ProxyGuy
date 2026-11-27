using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Maui.Storage;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network;
using ProxyGuy.Services;
#if WINDOWS
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;
#elif MACCATALYST
using Foundation;
using Security;
#endif

namespace ProxyGuy.Helpers;

public static class CertificateHelper
{
    private const string RootName = "ProxyGuy Root CA";
    private const string LegacyFileName = "rootCert.pfx";
    private const string ProtectedFileName = "rootCert.protected";
    private const string PublicPemFileName = "rootCert.pem";
    private static readonly SemaphoreSlim RootGate = new(1, 1);
    private static byte[]? _publicCertificate;

    public static async Task LoadOrCreateAsync(CertificateManager manager)
    {
        var cache = new MemoryOnlyCertificateCache();
        manager.CertificateStorage = cache;
        manager.SaveFakeCertificates = false;

        await RootGate.WaitAsync().ConfigureAwait(false);
        X509Certificate2? root = null;
        try
        {
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacCatalyst())
                throw new PlatformNotSupportedException("No platform-backed certificate storage is available.");

            var directory = AppProfile.DataDirectory;
            Directory.CreateDirectory(directory);
            // Keep selection, migration and publication ordered across app instances.
            using var fileLock = File.Open(Path.Combine(directory, ".rootCert.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

            var path = Path.Combine(directory, ProtectedFileName);
            var legacyPath = Path.Combine(directory, LegacyFileName);
            var titaniumPath = AppProfile.IsIsolated ? null : GetTitaniumLegacyPath();
            if (string.Equals(legacyPath, titaniumPath, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                titaniumPath = null;

            var protectedBytes = await ReadIfPresentAsync(path).ConfigureAwait(false);
            using var legacy = await ReadLegacyAsync(legacyPath, appOwned: true).ConfigureAwait(false);
            using var titaniumLegacy = await ReadLegacyAsync(titaniumPath, appOwned: false).ConfigureAwait(false);
            if (protectedBytes is not null)
            {
                // A missing platform secret or a damaged store must not silently change trust identity.
                root = await OpenProtectedAsync(protectedBytes).ConfigureAwait(false);
            }
            else
            {
                var previous = legacy ?? titaniumLegacy;
                using var generated = previous is null ? CreateRootCertificate() : null;
                root = await SaveProtectedAsync(path, previous ?? generated!, overwrite: false).ConfigureAwait(false);
            }

            // The protected copy was reopened successfully before deleting a plaintext copy.
            if (legacy is not null)
            {
                if (!HasSameFingerprint(legacy, root))
                    throw new CryptographicException("The legacy PFX and protected CA contain different certificates. Resolve the conflict before using HTTPS decryption.");
                File.Delete(legacyPath);
            }
            if (titaniumLegacy is not null && HasSameFingerprint(titaniumLegacy, root))
                File.Delete(titaniumPath!);

            if (root.NotAfter <= DateTime.Now)
            {
                using var replacement = CreateRootCertificate();
                var renewed = await SaveProtectedAsync(path, replacement, overwrite: true).ConfigureAwait(false);
                root.Dispose();
                root = renewed;
            }

            await WriteAtomicallyAsync(Path.Combine(directory, PublicPemFileName),
                Encoding.ASCII.GetBytes(root.ExportCertificatePem() + "\n"), overwrite: true).ConfigureAwait(false);

            manager.RootCertificateIssuerName = RootName;
            manager.RootCertificateName = RootName;
            cache.SigningRoot = root;
            // Titanium's default leaf maker exports the signing key and imports a PKCS#12.
            // Use the memory-only hook for native .NET signing and explicit DNS/IP SANs.
            manager.SaveFakeCertificates = true; // The injected cache never persists leaves.
            manager.RootCertificate = root;
            Volatile.Write(ref _publicCertificate, root.RawData);
            root = null; // The engine owns the signing certificate.
        }
        catch
        {
            Volatile.Write(ref _publicCertificate, null);
            throw;
        }
        finally
        {
            root?.Dispose();
            RootGate.Release();
        }
    }

    /// <summary>Loads a public copy of the active root certificate.</summary>
    /// <returns>The public certificate, or null when no root is active.</returns>
    internal static X509Certificate2? GetPublicCertificate()
    {
        var der = Volatile.Read(ref _publicCertificate);
        return der is null ? null : X509CertificateLoader.LoadCertificate(der);
    }

    internal static string GetFingerprint(X509Certificate2 certificate) =>
        certificate.GetCertHashString(HashAlgorithmName.SHA256);

    internal static bool IsTrusted(X509Certificate2 certificate)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // TLS server auth
        return chain.Build(certificate) &&
            HasSameFingerprint(certificate, chain.ChainElements[^1].Certificate);
    }

    internal static async Task SetWindowsTrustAsync(string approvedFingerprint, bool trust)
    {
        if (AppProfile.IsIsolated)
            throw new InvalidOperationException("System certificate trust is unavailable in a validation build.");
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Utiliza el almacén de confianza del sistema.");

        await RootGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var certificate = GetPublicCertificate();
            if (certificate is null || !string.Equals(GetFingerprint(certificate), approvedFingerprint,
                    StringComparison.Ordinal))
                throw new InvalidOperationException("El certificado activo cambió. Revisa la huella actual e inténtalo de nuevo.");

            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
            if (trust)
            {
                // The trust store must only receive a public certificate.
                store.Add(certificate);
            }
            else
            {
                var certificates = store.Certificates;
                try
                {
                    foreach (var entry in certificates)
                    {
                        if (HasSameFingerprint(certificate, entry))
                            store.Remove(entry);
                    }
                }
                finally
                {
                    foreach (var entry in certificates)
                        entry.Dispose();
                }
            }
        }
        finally
        {
            RootGate.Release();
        }
    }

    internal static string GetInstallationInstructions()
    {
        if (OperatingSystem.IsWindows())
            return """
                Exporta el archivo .cer y verifica que su SHA-256 coincida con la huella mostrada
                (certutil -hashfile ProxyGuy_Root.cer SHA256). Abre el archivo, elige «Instalar
                certificado», selecciona «Usuario actual» y, como almacén, «Entidades de
                certificación raíz de confianza». Confirma sólo si deseas permitir la inspección.
                Para retirar la confianza en certmgr.msc, exporta el candidato como .cer DER
                y verifica su SHA-256 antes de eliminarlo.
                """;

        if (OperatingSystem.IsMacCatalyst())
            return """
                Exporta el archivo .cer e impórtalo en el llavero «Inicio de sesión» desde Acceso a
                Llaveros. Abre sus detalles y verifica que su huella SHA-256 coincida con la
                mostrada aquí. Si deseas permitir la inspección, en «Confiar» selecciona
                «Confiar siempre» para SSL y confirma el cambio de macOS. Para retirar la
                confianza, elimina de ese llavero sólo el certificado con esa huella.
                """;

        return "La gestión del certificado raíz no está disponible en esta plataforma.";
    }

    private static bool HasSameFingerprint(X509Certificate2 left, X509Certificate2 right)
    {
        Span<byte> first = stackalloc byte[32];
        Span<byte> second = stackalloc byte[32];
        return left.TryGetCertHash(HashAlgorithmName.SHA256, first, out _) &&
            right.TryGetCertHash(HashAlgorithmName.SHA256, second, out _) &&
            first.SequenceEqual(second);
    }

    private static X509Certificate2 CreateRootCertificate()
    {
        using var key = RSA.Create(3072);
        var request = new CertificateRequest("CN=" + RootName, key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(825));
    }

    /// <summary>Imports and validates an existing root without persisting the private key through the loader.</summary>
    /// <param name="pfx">Decrypted PKCS#12 contents.</param>
    /// <param name="password">PKCS#12 password.</param>
    /// <returns>The validated RSA root with its private key.</returns>
    private static X509Certificate2 ImportRoot(byte[] pfx, string password)
    {
        var flags = X509KeyStorageFlags.EphemeralKeySet;
        if (OperatingSystem.IsWindows())
            flags |= X509KeyStorageFlags.Exportable;

        var certificate = X509CertificateLoader.LoadPkcs12(pfx, password, flags);
        try
        {
            using var key = certificate.GetRSAPrivateKey();
            if (key is null ||
                certificate.Extensions["2.5.29.19"] is not X509BasicConstraintsExtension { CertificateAuthority: true } ||
                !certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData))
                throw new CryptographicException("The saved certificate is not a root CA with an RSA private key.");

            return certificate;
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }

    private static async Task<X509Certificate2?> ReadLegacyAsync(string? path, bool appOwned)
    {
        if (path is null)
            return null;

        try
        {
            var bytes = await ReadIfPresentAsync(path).ConfigureAwait(false);
            if (bytes is null)
                return null;

            try
            {
                var certificate = ImportRoot(bytes, string.Empty);
                // Titanium's default path may be shared. Don't adopt another app's certificate.
                if (appOwned || certificate.GetNameInfo(X509NameType.SimpleName, false) == RootName)
                    return certificate;

                certificate.Dispose();
                return null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch (Exception ex) when (!appOwned && ex is (IOException or UnauthorizedAccessException or CryptographicException))
        {
            return null;
        }
    }

    private static string? GetTitaniumLegacyPath()
    {
        // Mirror Titanium 3.1's historical default, including unpackaged Windows.
        string? directory;
        if (RunTime.IsUwpOnWindows)
            directory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        else if (RunTime.IsLinux || RunTime.IsMac)
            directory = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        else
        {
#pragma warning disable IL3000 // Only needed to find legacy files from non-single-file releases.
            var assemblyPath = typeof(CertificateManager).Assembly.Location;
            if (string.IsNullOrEmpty(assemblyPath))
                assemblyPath = Assembly.GetEntryAssembly()?.Location;
#pragma warning restore IL3000
            directory = Path.GetDirectoryName(assemblyPath);
        }

        return string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, LegacyFileName);
    }

    private static async Task<X509Certificate2> SaveProtectedAsync(string path, X509Certificate2 certificate,
        bool overwrite)
    {
        var bytes = await ProtectAsync(certificate).ConfigureAwait(false);
        await WriteAtomicallyAsync(path, bytes, overwrite).ConfigureAwait(false);
        var reopened = await OpenProtectedAsync(await File.ReadAllBytesAsync(path).ConfigureAwait(false))
            .ConfigureAwait(false);
        if (HasSameFingerprint(certificate, reopened))
            return reopened;

        reopened.Dispose();
        throw new CryptographicException("The protected key did not retain the original certificate fingerprint.");
    }

    private static async Task<byte[]?> ReadIfPresentAsync(string path)
    {
        try { return await File.ReadAllBytesAsync(path).ConfigureAwait(false); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static async Task WriteAtomicallyAsync(string path, byte[] bytes, bool overwrite)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var file = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await file.WriteAsync(bytes).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

#if WINDOWS
    private static async Task<byte[]> ProtectAsync(X509Certificate2 certificate)
    {
        var pfx = certificate.Export(X509ContentType.Pkcs12, string.Empty);
        try
        {
            var provider = new DataProtectionProvider("LOCAL=user");
            var encrypted = await provider.ProtectAsync(CryptographicBuffer.CreateFromByteArray(pfx));
            CryptographicBuffer.CopyToByteArray(encrypted, out var result);
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    private static async Task<X509Certificate2> OpenProtectedAsync(byte[] bytes)
    {
        var provider = new DataProtectionProvider();
        var decrypted = await provider.UnprotectAsync(CryptographicBuffer.CreateFromByteArray(bytes));
        CryptographicBuffer.CopyToByteArray(decrypted, out var pfx);
        try { return ImportRoot(pfx, string.Empty); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }
#elif MACCATALYST
    private static Task<byte[]> ProtectAsync(X509Certificate2 certificate) =>
        Task.FromResult(certificate.Export(X509ContentType.Pkcs12, GetKeychainPassword(create: true)));

    private static Task<X509Certificate2> OpenProtectedAsync(byte[] bytes) =>
        Task.FromResult(ImportRoot(bytes, GetKeychainPassword(create: false)));

    private static string GetKeychainPassword(bool create)
    {
        using var query = new SecRecord(SecKind.GenericPassword)
        {
            Service = "com.companyname.proxyguymaui.root-ca",
            Account = "pfx-password-v1"
        };
        using var stored = SecKeyChain.QueryAsData(query, false, out var status);
        if (status == SecStatusCode.Success && stored is not null)
        {
            var key = stored.ToArray();
            try
            {
                if (key.Length != 32)
                    throw new CryptographicException("The Keychain password record has an invalid length.");
                return Convert.ToHexString(key);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }

        if (status != SecStatusCode.ItemNotFound || !create)
            throw new CryptographicException($"Unable to read the ProxyGuy root CA password from Keychain: {status}.");

        var generated = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var data = NSData.FromArray(generated);
            query.ValueData = data;
            query.Accessible = SecAccessible.WhenUnlockedThisDeviceOnly;
            status = SecKeyChain.Add(query);
            if (status != SecStatusCode.Success)
                throw new CryptographicException($"Unable to protect the ProxyGuy root CA password in Keychain: {status}.");

            return Convert.ToHexString(generated);
        }
        finally { CryptographicOperations.ZeroMemory(generated); }
    }
#else
    private static Task<byte[]> ProtectAsync(X509Certificate2 certificate) =>
        throw new PlatformNotSupportedException("No platform-backed certificate storage is available.");

    private static Task<X509Certificate2> OpenProtectedAsync(byte[] bytes) =>
        throw new PlatformNotSupportedException("No platform-backed certificate storage is available.");
#endif

    private sealed class MemoryOnlyCertificateCache : ICertificateCache
    {
        public X509Certificate2? SigningRoot { private get; set; }

        public X509Certificate2? LoadRootCertificate(string pathOrName, string password,
            X509KeyStorageFlags storageFlags) => null;

        public void SaveRootCertificate(string pathOrName, string password, X509Certificate2 certificate) =>
            throw new InvalidOperationException("Only ProxyGuy can persist its root certificate.");

        public void SaveCertificate(string subjectName, X509Certificate2 certificate) { }

        public void Clear() { }

        /// <summary>Signs a short-lived leaf for the requested DNS name or IP address without caching it on disk.</summary>
        /// <param name="subjectName">Name supplied by Titanium for the leaf.</param>
        /// <param name="storageFlags">Titanium key-storage flags; ProxyGuy selects the platform-specific flags.</param>
        /// <returns>The signed leaf and its private key.</returns>
        public X509Certificate2? LoadCertificate(string subjectName, X509KeyStorageFlags storageFlags)
        {
            var root = SigningRoot ?? throw new InvalidOperationException("The protected root CA is unavailable.");

            // Titanium escapes the wildcard before passing the name to ICertificateCache.
            var hostname = subjectName.StartsWith("$x$.", StringComparison.Ordinal)
                ? "*." + subjectName[4..] : subjectName;

            using var key = RSA.Create(2048);
            var subject = new X500DistinguishedNameBuilder();
            subject.AddCommonName(hostname);
            var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            if (System.Net.IPAddress.TryParse(hostname, out var address))
                names.AddIpAddress(address);
            else
                names.AddDnsName(hostname);

            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));

            var start = DateTimeOffset.UtcNow.AddMinutes(-5);
            var issuerStart = new DateTimeOffset(root.NotBefore);
            var issuerEnd = new DateTimeOffset(root.NotAfter);
            var end = start.AddDays(7);
            using var leaf = request.Create(root, start < issuerStart ? issuerStart : start,
                end > issuerEnd ? issuerEnd : end, RandomNumberGenerator.GetBytes(16));
            using var signed = leaf.CopyWithPrivateKey(key);
            if (!OperatingSystem.IsWindows()) return new X509Certificate2(signed);

            // Schannel cannot acquire server credentials from an ephemeral RSA key handle.
            // DefaultKeySet creates a temporary user-key container; do not request PersistKeySet.
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var pfx = signed.Export(X509ContentType.Pkcs12, password);
            try { return X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.UserKeySet); }
            finally { CryptographicOperations.ZeroMemory(pfx); }
        }
    }
}

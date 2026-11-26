using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ProxyGuy.Services;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class PhpIniLeaseTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("proxyguy-php-").FullName;
    private readonly string _root = CreateCertificate("ProxyGuy test");
    private readonly string _curl = CreateCertificate("Existing cURL trust");
    private readonly string _openssl = CreateCertificate("Existing OpenSSL trust");
    private string Ini => Path.Combine(_directory, "php.ini");
    private PhpIniLease CreateLease() => new(Path.Combine(_directory, "leases"));

    [Fact]
    public void ConfiguredBundlesStaySeparateAndRecoveryRestoresExactBytes()
    {
        var curl = Write("curl;existing.pem", _curl);
        var openssl = Write("openssl-existing.pem", _openssl);
        var initial = $"\uFEFF[curl]\r\ncurl.cainfo=\"{PhpPath(curl)}\" ; comment\r\n[openssl]\r\nopenssl.cafile='{PhpPath(openssl)}'\r\n[PATH=/srv/test]\r\nopenssl.cafile=\"local-only\"";
        var original = Encoding.UTF8.GetBytes(initial);
        File.WriteAllBytes(Ini, original);

        var first = CreateLease();
        using (first.Acquire()) first.Apply(PhpIniLease.ResolveIniPath(Ini), _root, defaultBundle: null);

        var patched = File.ReadAllText(Ini);
        var block = patched.IndexOf("ProxyGuy managed CA lease", StringComparison.Ordinal);
        Assert.True(block > 0 && block < patched.IndexOf("[PATH=", StringComparison.Ordinal));
        Assert.EndsWith("openssl.cafile=\"local-only\"", patched);
        Assert.Equal(original, File.ReadAllBytes(Artifact("*.bak")));
        Assert.Equal(_curl + _root, File.ReadAllText(Artifact("*.curl.pem")));
        Assert.Equal(_openssl + _root, File.ReadAllText(Artifact("*.openssl.pem")));

        var recovered = CreateLease();
        var diagnostics = new List<string>();
        using (recovered.Acquire()) Assert.Empty(recovered.Recover(diagnostics)!);
        Assert.Contains("restored original settings", Assert.Single(diagnostics));
        Assert.Equal(original, File.ReadAllBytes(Ini));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.proxyguy-*"));
    }

    [Fact]
    public void ExternalEditIsNotOverwrittenAndOriginalBackupIsRetained()
    {
        const string original = "[PHP]\n; original\n";
        var path = Write("php.ini", original);
        var baseline = Write("existing.pem", _curl);
        var store = CreateLease();
        using var held = store.Acquire();
        store.Apply(PhpIniLease.ResolveIniPath(path), _root, baseline);
        var backup = Artifact("*.bak");
        var beforeEdit = File.ReadAllText(path);
        File.AppendAllText(path, "\n; external edit\n");
        var edit = File.ReadAllBytes(path);

        var diagnostics = new List<string>();
        Assert.Contains(PhpIniLease.ResolveIniPath(path), store.Recover(diagnostics)!);
        Assert.Contains("Left the ini untouched", Assert.Single(diagnostics));
        Assert.Equal(edit, File.ReadAllBytes(path));
        Assert.Equal(original, File.ReadAllText(backup));
        Assert.Equal(_curl + _root, File.ReadAllText(Artifact("*.curl.pem")));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.openssl.pem"));

        File.WriteAllText(path, beforeEdit);
        Assert.Empty(store.Recover([])!);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void UnsetOrDynamicCaSettingsFailClosedWithoutSuitableBaseline()
    {
        var store = CreateLease();
        using var held = store.Acquire();
        const string original = "[PHP]\n";
        Write("php.ini", original);
        var unset = Record.Exception(() => store.Apply(Ini, _root, defaultBundle: null));
        Assert.NotNull(unset);
        Assert.Contains("A CA setting is unset", PhpIniLease.SafeMessage(unset));
        Assert.Equal(original, File.ReadAllText(Ini));

        const string dynamic = "curl.cainfo=${PHP_CA_FILE}\n";
        Write("php.ini", dynamic);
        var baseline = Write("existing.pem", _curl);
        var unsupported = Record.Exception(() => store.Apply(Ini, _root, baseline));
        Assert.NotNull(unsupported);
        Assert.Contains("not a simple literal path", PhpIniLease.SafeMessage(unsupported));
        Assert.Equal(dynamic, File.ReadAllText(Ini));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.proxyguy-*"));
    }

    [Fact]
    public void LegacyBackupHasNoProvenanceAndIsNeverRestored()
    {
        const string original = "; external edits\n";
        Write("php.ini", original);
        var backup = Write("php.ini.proxyguy.bak", "; stale backup\n");
        var error = Record.Exception(() => PhpIniLease.ResolveIniPath(Ini));
        Assert.NotNull(error);
        Assert.Contains("no ownership record", PhpIniLease.SafeMessage(error));
        Assert.Equal(original, File.ReadAllText(Ini));
        Assert.Equal("; stale backup\n", File.ReadAllText(backup));
    }

    private string Artifact(string pattern) => Assert.Single(Directory.EnumerateFiles(_directory, pattern));
    private static string PhpPath(string path) => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    private string Write(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string CreateCertificate(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
        return cert.ExportCertificatePem() + "\n";
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}

using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using System.Collections.ObjectModel;

namespace ProxyGuy.Services;

public partial class PhpIntegrationManager : ObservableObject
{
    public static PhpIntegrationManager Instance { get; } = new();
    public ObservableCollection<string> PhpIniPaths { get; } = new();

    [ObservableProperty]
    private bool isEnabled;

    [ObservableProperty]
    private string? defaultCaBundlePath;

    private readonly object _gate = new();
    private FileStream? _ownership;
    private string _status = "No PHP changes have been made in this session.";
    public string Status => Volatile.Read(ref _status);

    private PhpIntegrationManager() { }

    public void StartIntegration()
    {
        lock (_gate)
        {
            if (_ownership is null) RecoverAndApply(apply: IsEnabled);
        }
    }

    public void RecoverIntegration()
    {
        lock (_gate)
        {
            // Never recover this process's currently active leases.
            if (_ownership is null) RecoverAndApply(apply: false);
        }
    }

    public void StopIntegration()
    {
        lock (_gate)
        {
            if (_ownership is null) return;
            var diagnostics = new List<string>();
            try { CreateStore().Recover(diagnostics); }
            catch (Exception ex) when (PhpIniLease.IsFileFailure(ex))
            {
                diagnostics.Add("Could not finish PHP recovery. Restart ProxyGuy to retry.");
            }
            finally
            {
                _ownership.Dispose();
                _ownership = null;
            }
            Publish(diagnostics, "No PHP changes needed restoration.");
        }
    }

    private static PhpIniLease CreateStore() =>
        new(Path.Combine(FileSystem.AppDataDirectory, "php-ini-leases"));

    private void RecoverAndApply(bool apply)
    {
        FileStream? recoveryLock = null;
        var diagnostics = new List<string>();
        try
        {
            var store = CreateStore();
            recoveryLock = store.Acquire();
            var blocked = store.Recover(diagnostics);
            if (!apply || blocked is null) return;
            var paths = PhpIniPaths.ToArray();
            if (paths.Length == 0)
            {
                diagnostics.Add("No PHP configuration files selected.");
                return;
            }

            string root;
            try
            {
                root = PhpIniLease.ReadPublicPem(Path.Combine(FileSystem.AppDataDirectory, "rootCert.pem"), requireSingle: true);
            }
            catch (Exception ex) when (PhpIniLease.IsFileFailure(ex))
            {
                diagnostics.Add("The published ProxyGuy public certificate is unavailable. No PHP integration was applied.");
                return;
            }

            _ownership = recoveryLock;
            recoveryLock = null;
            var attempted = new HashSet<string>(PhpIniLease.PathComparer);
            var fallback = DefaultCaBundlePath;
            foreach (var selected in paths)
            {
                try
                {
                    var ini = PhpIniLease.ResolveIniPath(selected);
                    if (blocked.Contains(ini) || !attempted.Add(ini)) continue;
                    store.Apply(ini, root, fallback);
                    diagnostics.Add($"{selected}: added ProxyGuy to the CA bundles. Restart PHP.");
                }
                catch (Exception ex) when (PhpIniLease.IsFileFailure(ex))
                {
                    diagnostics.Add($"{selected}: {PhpIniLease.SafeMessage(ex)}");
                }
            }
        }
        catch (Exception ex) when (PhpIniLease.IsFileFailure(ex))
        {
            diagnostics.Add(recoveryLock is null
                ? "PHP integration could not acquire its recovery lock. Close any other ProxyGuy instance and check app data access."
                : "Could not read the PHP recovery state. No new PHP changes were applied.");
        }
        finally
        {
            recoveryLock?.Dispose();
            if (diagnostics.Count > 0) Publish(diagnostics, "");
        }
    }

    internal bool AddPath(string path)
    {
        if (!PhpIniLease.IsLocalPath(path) || !Path.GetExtension(path).Equals(".ini", StringComparison.OrdinalIgnoreCase))
            return false;
        var fullPath = Path.GetFullPath(path);
        if (!PhpIniPaths.Contains(fullPath, PhpIniLease.PathComparer))
            PhpIniPaths.Add(fullPath);
        return true;
    }

    internal static IEnumerable<string> DetectPaths()
    {
        // Inspect the configured environment only. Running PHP here could load user extensions,
        // and CLI configuration would not necessarily be the web server's configuration.
        var candidates = new HashSet<string>(PhpIniLease.PathComparer);
        var phprc = Environment.GetEnvironmentVariable("PHPRC")?.Trim().Trim('"');
        if (PhpIniLease.IsLocalPath(phprc))
        {
            var candidate = Directory.Exists(phprc) ? Path.Combine(phprc!, "php.ini") : phprc!;
            if (Path.GetExtension(candidate).Equals(".ini", StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
                candidates.Add(candidate);
        }

        var executable = OperatingSystem.IsWindows() ? "php.exe" : "php";
        var path = Environment.GetEnvironmentVariable("PATH");
        if (path is not null)
        {
            foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var directory = entry.Trim('"');
                if (!PhpIniLease.IsLocalPath(directory) || !File.Exists(Path.Combine(directory, executable))) continue;
                var ini = Path.Combine(directory, "php.ini");
                if (File.Exists(ini)) candidates.Add(ini);
            }
        }
        return candidates;
    }

    private void Publish(List<string> diagnostics, string fallback)
    {
        Volatile.Write(ref _status, diagnostics.Count == 0 ? fallback : string.Join(Environment.NewLine, diagnostics));
        MainThread.BeginInvokeOnMainThread(() => OnPropertyChanged(nameof(Status)));
    }
}

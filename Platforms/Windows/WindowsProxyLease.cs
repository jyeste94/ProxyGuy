using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProxyGuy;

internal enum WindowsProxyLeaseResult
{
    NoLease,
    Acquired,
    Restored,
    Busy,
    Conflict
}

internal sealed record WindowsProxyRegistryValue(
    [property: JsonRequired] uint Type,
    [property: JsonRequired] byte[] Data)
{
    internal static bool Same(WindowsProxyRegistryValue? left, WindowsProxyRegistryValue? right) =>
        left is null ? right is null : right is not null &&
        left.Type == right.Type && left.Data.AsSpan().SequenceEqual(right.Data);
}

internal sealed record WindowsProxyRegistryValues(
    [property: JsonRequired] WindowsProxyRegistryValue? Server,
    [property: JsonRequired] WindowsProxyRegistryValue? Enable)
{
    private static readonly WindowsProxyRegistryValue Enabled = new(4, [1, 0, 0, 0]); // REG_DWORD

    internal static WindowsProxyRegistryValues Loopback(int port) =>
        new(new(1, Encoding.Unicode.GetBytes("127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + '\0')), Enabled); // REG_SZ

    internal bool Same(WindowsProxyRegistryValues other) =>
        WindowsProxyRegistryValue.Same(Server, other.Server) && WindowsProxyRegistryValue.Same(Enable, other.Enable);
}

internal enum WindowsProxyLeasePhase { Preparing, Owned, Restoring }

internal sealed record WindowsProxyLeaseJournal(
    [property: JsonRequired] int Version,
    [property: JsonRequired] int Port,
    [property: JsonRequired] WindowsProxyLeasePhase Phase,
    [property: JsonRequired] WindowsProxyRegistryValues Before);

internal interface IWindowsProxyLeaseRegistry
{
    WindowsProxyRegistryValues Read();
    // Compare and commit both values as a unit. A false result or an exception does not commit either value.
    bool TryReplace(WindowsProxyRegistryValues expected, WindowsProxyRegistryValues replacement);
    void Notify();
}

internal interface IWindowsProxyLeaseStore
{
    IDisposable? TryLock();
    WindowsProxyLeaseJournal? Read();
    void Write(WindowsProxyLeaseJournal entry);
    void Delete();
}

internal sealed class WindowsProxyLease(IWindowsProxyLeaseRegistry registry, IWindowsProxyLeaseStore store)
{
    private readonly object _gate = new();
    private IDisposable? _ownership;

    internal WindowsProxyLeaseResult Enable(int port)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);

        lock (_gate)
        {
            if (_ownership is not null)
            {
                var active = ReadOwnedJournal();
                if (registry.Read().Same(WindowsProxyRegistryValues.Loopback(active.Port)))
                    return active.Port == port ? WindowsProxyLeaseResult.Acquired : WindowsProxyLeaseResult.Busy;

                try { return RelinquishConflict(); }
                finally { ReleaseOwnership(); }
            }

            var leaseLock = store.TryLock();
            if (leaseLock is null)
                return WindowsProxyLeaseResult.Busy;

            try
            {
                if (RestoreJournal() == WindowsProxyLeaseResult.Conflict)
                    return WindowsProxyLeaseResult.Conflict;

                var result = Install(port);
                if (result == WindowsProxyLeaseResult.Acquired)
                    _ownership = leaseLock;
                return result;
            }
            finally
            {
                if (_ownership is null)
                    leaseLock.Dispose();
            }
        }
    }

    internal WindowsProxyLeaseResult Disable()
    {
        lock (_gate)
        {
            if (_ownership is null)
                return WindowsProxyLeaseResult.NoLease;

            try { return Restore(ReadOwnedJournal()); }
            finally { ReleaseOwnership(); }
        }
    }

    internal WindowsProxyLeaseResult Recover()
    {
        lock (_gate)
        {
            if (_ownership is not null)
                return WindowsProxyLeaseResult.Busy;

            using var leaseLock = store.TryLock();
            return leaseLock is null ? WindowsProxyLeaseResult.Busy : RestoreJournal();
        }
    }

    private WindowsProxyLeaseResult Install(int port)
    {
        var applied = WindowsProxyRegistryValues.Loopback(port);
        var entry = new WindowsProxyLeaseJournal(1, port, WindowsProxyLeasePhase.Preparing, registry.Read());
        store.Write(entry);

        bool installed;
        try { installed = registry.TryReplace(entry.Before, applied); }
        catch (Exception installError)
        {
            // This transaction did not commit. Do not restore an identical proxy another writer may have set.
            try { store.Delete(); }
            catch (Exception cleanupError)
            {
                throw new AggregateException("Could not install the Windows proxy lease or remove its uncommitted journal.", installError, cleanupError);
            }
            throw;
        }
        if (!installed)
            return RelinquishConflict();

        try
        {
            store.Write(entry with { Phase = WindowsProxyLeasePhase.Owned });
            if (!entry.Before.Same(applied))
                registry.Notify();
            return WindowsProxyLeaseResult.Acquired;
        }
        catch (Exception installError)
        {
            WindowsProxyLeaseResult rollback;
            try { rollback = RestoreJournal(); }
            catch (Exception rollbackError)
            {
                throw new AggregateException("Could not install or roll back the Windows proxy lease.", installError, rollbackError);
            }

            if (rollback == WindowsProxyLeaseResult.Conflict)
                throw new InvalidOperationException("Windows proxy settings changed during takeover and were left untouched.", installError);
            throw;
        }
    }

    private WindowsProxyLeaseResult RestoreJournal() =>
        store.Read() is { } entry ? Restore(entry) : WindowsProxyLeaseResult.NoLease;

    private WindowsProxyLeaseResult Restore(WindowsProxyLeaseJournal entry)
    {
        var current = registry.Read();
        var applied = WindowsProxyRegistryValues.Loopback(entry.Port);
        if (current.Same(applied))
        {
            if (!entry.Before.Same(applied))
            {
                // The journal covers both sides of the atomic registry commit, including a crash before notification.
                if (entry.Phase != WindowsProxyLeasePhase.Restoring)
                    store.Write(entry with { Phase = WindowsProxyLeasePhase.Restoring });
                if (!registry.TryReplace(applied, entry.Before))
                    return RelinquishConflict();
                registry.Notify();
            }
        }
        else if (!current.Same(entry.Before) || entry.Phase == WindowsProxyLeasePhase.Owned)
        {
            return RelinquishConflict();
        }
        else if (entry.Phase == WindowsProxyLeasePhase.Restoring)
        {
            registry.Notify();
        }
        else
        {
            // The install transaction did not commit, so there is nothing to restore or notify.
            store.Delete();
            return WindowsProxyLeaseResult.NoLease;
        }

        store.Delete();
        return WindowsProxyLeaseResult.Restored;
    }

    private WindowsProxyLeaseJournal ReadOwnedJournal() =>
        store.Read() ?? throw new InvalidDataException("The active Windows proxy lease journal is missing.");

    private WindowsProxyLeaseResult RelinquishConflict()
    {
        // Server and Enable are one setting. Restoring just one could disable an external proxy or revive a stale one.
        store.Delete();
        return WindowsProxyLeaseResult.Conflict;
    }

    private void ReleaseOwnership()
    {
        var leaseLock = _ownership;
        _ownership = null;
        leaseLock?.Dispose();
    }
}

internal sealed class FileWindowsProxyLeaseStore(string directory, Action<string, string> replaceFile) : IWindowsProxyLeaseStore
{
    private readonly string _journalPath = Path.Combine(directory, "system-proxy-lease.json");
    private readonly string _stagingPath = Path.Combine(directory, "system-proxy-lease.tmp");
    private readonly string _lockPath = Path.Combine(directory, "system-proxy-lease.lock");

    public IDisposable? TryLock()
    {
        Directory.CreateDirectory(directory);
        try { return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when (ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
        {
            return null; // Sharing or lock violation: another process holds the lease.
        }
    }

    public WindowsProxyLeaseJournal? Read()
    {
        FileStream file;
        try { file = File.OpenRead(_journalPath); }
        catch (FileNotFoundException) { return null; }

        using (file)
        {
            var entry = JsonSerializer.Deserialize<WindowsProxyLeaseJournal>(file);
            if (entry is not { Version: 1, Port: >= 1 and <= 65535, Before: not null } ||
                !Enum.IsDefined(entry.Phase) ||
                entry.Before.Server is { Data: null } || entry.Before.Enable is { Data: null })
                throw new InvalidDataException("The Windows proxy lease journal is invalid.");
            return entry;
        }
    }

    public void Write(WindowsProxyLeaseJournal entry)
    {
        using (var file = new FileStream(_stagingPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, entry);
            file.Flush(flushToDisk: true);
        }
        replaceFile(_stagingPath, _journalPath);
    }

    public void Delete() => File.Delete(_journalPath);
}

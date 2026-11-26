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

internal enum WindowsProxyLeaseStatus
{
    NoLease,
    Owned,
    Busy,
    Pending,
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

internal sealed record WindowsProxyRegistrySnapshot(WindowsProxyRegistryValues Values, WindowsProxyRegistryValue? Marker)
{
    internal bool Same(WindowsProxyRegistrySnapshot other) =>
        Values.Same(other.Values) && WindowsProxyRegistryValue.Same(Marker, other.Marker);
}

internal enum WindowsProxyLeasePhase { Preparing, Owned, Restoring }

internal sealed record WindowsProxyLeaseJournal(
    [property: JsonRequired] int Version,
    [property: JsonRequired] int Port,
    [property: JsonRequired] WindowsProxyLeasePhase Phase,
    [property: JsonRequired] WindowsProxyRegistryValues Before,
    Guid? LeaseId = null)
{
    internal WindowsProxyRegistrySnapshot Applied() =>
        new(WindowsProxyRegistryValues.Loopback(Port), LeaseId is { } id ? new(3, id.ToByteArray()) : null); // REG_BINARY
}

internal interface IWindowsProxyLeaseRegistry
{
    WindowsProxyRegistrySnapshot Read();
    // Compare and commit both proxy values and the private lease marker in the same transaction.
    // A false result or an exception leaves the transaction uncommitted.
    bool TryReplace(WindowsProxyRegistrySnapshot expected, WindowsProxyRegistrySnapshot replacement);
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
                var current = registry.Read();
                var applied = active.Applied();
                if (current.Same(applied))
                    return active.Port == port ? WindowsProxyLeaseResult.Acquired : WindowsProxyLeaseResult.Busy;

                try { return RelinquishConflict(current, applied.Marker); }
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

    // Observational only: does not change the registry or the journal.
    internal WindowsProxyLeaseStatus GetStatus()
    {
        lock (_gate)
        {
            if (_ownership is not null)
            {
                var active = ReadOwnedJournal();
                return registry.Read().Same(active.Applied()) ? WindowsProxyLeaseStatus.Owned : WindowsProxyLeaseStatus.Conflict;
            }

            using var leaseLock = store.TryLock();
            if (leaseLock is null)
                return WindowsProxyLeaseStatus.Busy;
            if (store.Read() is not { } entry)
                return WindowsProxyLeaseStatus.NoLease;
            return GetRecoveryAction(entry, entry.Applied(), registry.Read()) == RecoveryAction.Conflict
                ? WindowsProxyLeaseStatus.Conflict : WindowsProxyLeaseStatus.Pending;
        }
    }

    private enum RecoveryAction { Restore, FinishRestore, DiscardUncommitted, Conflict }

    private WindowsProxyLeaseResult Install(int port)
    {
        var before = registry.Read();
        if (before.Marker is not null)
            throw new InvalidDataException("A Windows proxy lease marker has no matching recovery journal.");

        var entry = new WindowsProxyLeaseJournal(2, port, WindowsProxyLeasePhase.Preparing, before.Values, Guid.NewGuid());
        var applied = entry.Applied();
        store.Write(entry);

        bool installed;
        try { installed = registry.TryReplace(before, applied); }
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
            if (!entry.Before.Same(applied.Values))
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
        var applied = entry.Applied();
        switch (GetRecoveryAction(entry, applied, current))
        {
            case RecoveryAction.Restore:
                if (entry.Phase != WindowsProxyLeasePhase.Restoring)
                    store.Write(entry with { Phase = WindowsProxyLeasePhase.Restoring });

                if (!registry.TryReplace(current, new(entry.Before, null)))
                {
                    var latest = registry.Read();
                    if (GetRecoveryAction(entry, applied, latest) != RecoveryAction.Conflict)
                        throw new IOException("The Windows proxy changed during recovery. Retry recovery.");
                    return RelinquishConflict(latest, applied.Marker);
                }
                if (!entry.Before.Same(current.Values))
                    registry.Notify();
                break;
            case RecoveryAction.FinishRestore:
                if (!entry.Before.Same(applied.Values))
                    registry.Notify();
                break;
            case RecoveryAction.DiscardUncommitted:
                store.Delete();
                return WindowsProxyLeaseResult.NoLease;
            default:
                return RelinquishConflict(current, applied.Marker);
        }

        store.Delete();
        return WindowsProxyLeaseResult.Restored;
    }

    private static RecoveryAction GetRecoveryAction(WindowsProxyLeaseJournal entry, WindowsProxyRegistrySnapshot applied,
        WindowsProxyRegistrySnapshot current)
    {
        // Version 1 entries predate the marker. Continue recovering old entries using the original
        // comparison of the proxy pair, but never recover an old entry over a newer lease marker.
        if (current.Same(applied))
            return RecoveryAction.Restore;
        if (current.Marker is not null || !current.Values.Same(entry.Before))
            return RecoveryAction.Conflict;

        return entry.Phase switch
        {
            WindowsProxyLeasePhase.Restoring => RecoveryAction.FinishRestore,
            WindowsProxyLeasePhase.Preparing => RecoveryAction.DiscardUncommitted,
            _ => RecoveryAction.Conflict
        };
    }

    private WindowsProxyLeaseJournal ReadOwnedJournal() =>
        store.Read() ?? throw new InvalidDataException("The active Windows proxy lease journal is missing.");

    private WindowsProxyLeaseResult RelinquishConflict(WindowsProxyRegistrySnapshot? observed = null,
        WindowsProxyRegistryValue? ownedMarker = null)
    {
        // Never write either proxy value after an external edit. Clear only the marker we own,
        // and keep the journal for another attempt if the registry changes during that cleanup.
        if (ownedMarker is not null && observed is not null &&
            WindowsProxyRegistryValue.Same(ownedMarker, observed.Marker) &&
            !registry.TryReplace(observed, observed with { Marker = null }))
            throw new IOException("The Windows proxy changed during conflict cleanup. Retry recovery.");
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
            if (entry is not { Version: 1 or 2, Port: >= 1 and <= 65535, Before: not null } ||
                (entry.Version == 1 ? entry.LeaseId is not null : entry.LeaseId is null || entry.LeaseId == Guid.Empty) ||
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

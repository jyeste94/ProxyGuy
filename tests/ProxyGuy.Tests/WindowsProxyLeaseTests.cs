using System.Text;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class WindowsProxyLeaseTests
{
    private const int Port = 9090;
    private static readonly WindowsProxyRegistryValues Applied = WindowsProxyRegistryValues.Loopback(Port);
    private static readonly WindowsProxyRegistryValues Missing = new(null, null);
    private static readonly WindowsProxyRegistryValues Existing = new(
        new(2, Encoding.Unicode.GetBytes("%EnvironmentProxy%\0")), new(11, [1, 0, 0, 0, 0, 0, 0, 0]));

    [Fact]
    public void AppliesOnlyAnIpv4LoopbackEndpointAndDwordEnable()
    {
        var server = Assert.IsType<WindowsProxyRegistryValue>(Applied.Server);
        var enable = Assert.IsType<WindowsProxyRegistryValue>(Applied.Enable);
        Assert.Equal(1u, server.Type);
        Assert.Equal("127.0.0.1:9090\0", Encoding.Unicode.GetString(server.Data));
        Assert.Equal(4u, enable.Type);
        Assert.Equal(new byte[] { 1, 0, 0, 0 }, enable.Data);
    }

    [Fact]
    public void LaunchWithoutJournalAndUnownedDisableDoNotTouchRegistry()
    {
        var registry = new MemoryRegistry(Existing);
        var store = new MemoryStore();
        var lease = new WindowsProxyLease(registry, store);

        Assert.Equal(WindowsProxyLeaseStatus.NoLease, lease.GetStatus());
        Assert.Equal(WindowsProxyLeaseResult.NoLease, lease.Recover());
        Assert.Equal(WindowsProxyLeaseResult.NoLease, lease.Disable());
        Assert.Equal(0, registry.Reads);
        Assert.Equal(0, registry.Commits);
        Assert.Equal(0, registry.Notifications);
        Assert.Null(store.Journal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ReleaseRestoresExactTypesBytesAndAbsence(bool hasServer, bool hasEnable)
    {
        var before = new WindowsProxyRegistryValues(hasServer ? Existing.Server : null, hasEnable ? Existing.Enable : null);
        var registry = new MemoryRegistry(before);
        var store = new MemoryStore();
        var lease = new WindowsProxyLease(registry, store);
        registry.BeforeReplace = () => Assert.Equal(WindowsProxyLeasePhase.Preparing, store.Journal?.Phase);

        Assert.Equal(WindowsProxyLeaseResult.Acquired, lease.Enable(Port));
        Assert.True(Applied.Same(registry.Current));
        Assert.NotNull(registry.Marker);
        Assert.Equal(WindowsProxyLeasePhase.Owned, store.Journal?.Phase);
        registry.BeforeReplace = () => Assert.Equal(WindowsProxyLeasePhase.Restoring, store.Journal?.Phase);

        Assert.Equal(WindowsProxyLeaseResult.Restored, lease.Disable());
        Assert.True(before.Same(registry.Current));
        Assert.Null(registry.Marker);
        Assert.Null(store.Journal);
        Assert.Equal(2, registry.Commits);
        Assert.Equal(2, registry.Notifications);
    }

    [Fact]
    public void IdenticalExistingProxyNeedsNoProxyValueWritesOrNotifications()
    {
        var registry = new MemoryRegistry(Applied);
        var store = new MemoryStore();
        var lease = new WindowsProxyLease(registry, store);

        Assert.Equal(WindowsProxyLeaseResult.Acquired, lease.Enable(Port));
        Assert.Equal(WindowsProxyLeaseResult.Acquired, lease.Enable(Port));
        Assert.Equal(WindowsProxyLeaseStatus.Owned, lease.GetStatus());
        Assert.Equal(WindowsProxyLeaseResult.Restored, lease.Disable());
        Assert.True(Applied.Same(registry.Current));
        Assert.Equal(0, registry.Commits);
        Assert.Equal(0, registry.Notifications);
    }

    [Fact]
    public void LiveOwnerBlocksAnotherInstanceAndOnlyOwnerCanRelease()
    {
        var registry = new MemoryRegistry(Existing);
        var store = new MemoryStore();
        var owner = new WindowsProxyLease(registry, store);
        var second = new WindowsProxyLease(registry, store);

        Assert.Equal(WindowsProxyLeaseResult.Acquired, owner.Enable(Port));
        Assert.Equal(WindowsProxyLeaseStatus.Owned, owner.GetStatus());
        Assert.Equal(WindowsProxyLeaseStatus.Busy, second.GetStatus());
        Assert.Equal(WindowsProxyLeaseResult.Busy, second.Recover());
        Assert.Equal(WindowsProxyLeaseResult.Busy, second.Enable(Port + 1));
        Assert.Equal(WindowsProxyLeaseResult.NoLease, second.Disable());
        Assert.True(Applied.Same(registry.Current));
        Assert.Equal(WindowsProxyLeaseResult.Restored, owner.Disable());
        Assert.Equal(WindowsProxyLeaseResult.Acquired, second.Enable(Port + 1));
        Assert.Equal(WindowsProxyLeaseResult.Restored, second.Disable());
        Assert.True(Existing.Same(registry.Current));
    }

    [Fact]
    public void InstallAbortsIfProxyChangesAfterSnapshot()
    {
        var registry = new MemoryRegistry(Missing);
        var store = new MemoryStore();
        var lease = new WindowsProxyLease(registry, store);
        registry.BeforeReplace = () => registry.Current = Existing;

        Assert.Equal(WindowsProxyLeaseResult.Conflict, lease.Enable(Port));
        Assert.True(Existing.Same(registry.Current));
        Assert.Equal(0, registry.Commits);
        Assert.Equal(0, registry.Notifications);
        Assert.Null(store.Journal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestorePreservesBothValuesOnExternalEdit(bool editDuringRestore)
    {
        var registry = new MemoryRegistry(Missing);
        var store = new MemoryStore();
        var lease = new WindowsProxyLease(registry, store);
        Assert.Equal(WindowsProxyLeaseResult.Acquired, lease.Enable(Port));
        var external = Applied with { Server = Existing.Server };
        if (editDuringRestore)
            registry.BeforeReplace = () => registry.Current = external;
        else
            registry.Current = external;

        Assert.Equal(WindowsProxyLeaseResult.Conflict, lease.Disable());
        Assert.Null(registry.Marker);
        Assert.True(external.Same(registry.Current));
        Assert.Equal(1, registry.Commits);
        Assert.Equal(1, registry.Notifications);
        Assert.Null(store.Journal);
    }

    [Fact]
    public void OrphanWithExternalEditIsNotRestoredOrImmediatelyOverridden()
    {
        var registry = new MemoryRegistry(Existing);
        var store = new MemoryStore();
        var owner = new WindowsProxyLease(registry, store);
        Assert.Equal(WindowsProxyLeaseResult.Acquired, owner.Enable(Port));
        store.SimulateProcessExit();
        var external = Applied with { Enable = new(4, [0, 0, 0, 0]) };
        registry.Current = external;

        Assert.Equal(WindowsProxyLeaseResult.Conflict, new WindowsProxyLease(registry, store).Enable(Port + 1));
        Assert.True(external.Same(registry.Current));
        Assert.Null(store.Journal);
        Assert.Equal(1, registry.Commits);
    }

    [Fact]
    public void AbortedRegistryTransactionDoesNotExposeAStagedValue()
    {
        var registry = new MemoryRegistry(Existing) { FailAfterStagingServer = true };
        var store = new MemoryStore();
        var lease = new WindowsProxyLease(registry, store);

        Assert.Throws<IOException>(() => { lease.Enable(Port); });
        Assert.True(Existing.Same(registry.Current));
        Assert.Equal(0, registry.Commits);
        Assert.Equal(0, registry.Notifications);
        Assert.Null(store.Journal);
        Assert.Equal(WindowsProxyLeaseResult.NoLease, lease.Recover());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JournalFailurePreventsTakeoverOrRollsBackAnAlreadyCommittedPair(bool afterCommit)
    {
        var registry = new MemoryRegistry(Missing);
        var store = new MemoryStore();
        store.BeforeWrite = entry =>
        {
            if (entry.Phase == (afterCommit ? WindowsProxyLeasePhase.Owned : WindowsProxyLeasePhase.Preparing))
                throw new IOException("Simulated disk error");
        };
        var lease = new WindowsProxyLease(registry, store);

        Assert.Throws<IOException>(() => { lease.Enable(Port); });
        Assert.True(Missing.Same(registry.Current));
        Assert.Null(store.Journal);
        Assert.Equal(afterCommit ? 2 : 0, registry.Commits);
        Assert.Equal(afterCommit ? 1 : 0, registry.Notifications);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyJournalRecoversUsingTheOriginalPairComparison(bool committed)
    {
        var registry = new MemoryRegistry(committed ? Applied : Existing);
        var store = new MemoryStore();
        store.Write(new(1, Port, WindowsProxyLeasePhase.Preparing, Existing));

        Assert.Equal(committed ? WindowsProxyLeaseResult.Restored : WindowsProxyLeaseResult.NoLease,
            new WindowsProxyLease(registry, store).Recover());
        Assert.True(Existing.Same(registry.Current));
        Assert.Null(store.Journal);
        Assert.Equal(committed ? 1 : 0, registry.Notifications);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MarkerDistinguishesCommittedTakeoverFromAnExternalWriterSettingTheSamePair(bool committed)
    {
        var journal = new WindowsProxyLeaseJournal(2, Port, WindowsProxyLeasePhase.Preparing, Existing, Guid.NewGuid());
        var registry = new MemoryRegistry(Applied) { Marker = committed ? journal.Applied().Marker : null };
        var store = new MemoryStore();
        store.Write(journal);
        var lease = new WindowsProxyLease(registry, store);

        Assert.Equal(committed ? WindowsProxyLeaseStatus.Pending : WindowsProxyLeaseStatus.Conflict, lease.GetStatus());
        Assert.True(Applied.Same(registry.Current));
        Assert.Same(journal, store.Journal);
        Assert.Equal(committed ? WindowsProxyLeaseResult.Restored : WindowsProxyLeaseResult.Conflict, lease.Recover());
        Assert.True((committed ? Existing : Applied).Same(registry.Current));
        Assert.Equal(committed ? 1 : 0, registry.Commits);
        Assert.Null(registry.Marker);
        Assert.Equal(WindowsProxyLeaseStatus.NoLease, lease.GetStatus());
    }

    [Fact]
    public void PreparingWithoutCommitIsDiscardedWithoutRegistryWrites()
    {
        var registry = new MemoryRegistry(Existing);
        var store = new MemoryStore();
        store.Write(new(2, Port, WindowsProxyLeasePhase.Preparing, Existing, Guid.NewGuid()));
        var lease = new WindowsProxyLease(registry, store);

        Assert.Equal(WindowsProxyLeaseStatus.Pending, lease.GetStatus());
        Assert.Equal(WindowsProxyLeaseResult.NoLease, lease.Recover());
        Assert.Equal(0, registry.Commits);
        Assert.Equal(0, registry.Notifications);
        Assert.Null(store.Journal);
    }

    [Fact]
    public void AnotherMarkerIsNeverClearedEvenWhenProxyValuesMatch()
    {
        var registry = new MemoryRegistry(Applied) { Marker = new(3, Guid.NewGuid().ToByteArray()) };
        var store = new MemoryStore();
        var lease = new WindowsProxyLease(registry, store);
        var foreignMarker = registry.Marker;
        store.Write(new(2, Port, WindowsProxyLeasePhase.Owned, Existing, Guid.NewGuid()));

        Assert.Equal(WindowsProxyLeaseStatus.Conflict, lease.GetStatus());
        Assert.Equal(WindowsProxyLeaseResult.Conflict, lease.Recover());
        Assert.Same(foreignMarker, registry.Marker);
        Assert.True(Applied.Same(registry.Current));
        Assert.Throws<InvalidDataException>(() => lease.Enable(Port));
        Assert.Equal(0, registry.Commits);
        Assert.Equal(0, registry.Notifications);
    }

    [Fact]
    public void ConcurrentConflictCleanupFailureLeavesJournalForRecovery()
    {
        var registry = new MemoryRegistry(Existing);
        var store = new MemoryStore();
        var owner = new WindowsProxyLease(registry, store);
        Assert.Equal(WindowsProxyLeaseResult.Acquired, owner.Enable(Port));
        registry.Current = Applied with { Server = Existing.Server };
        Assert.Equal(WindowsProxyLeaseStatus.Conflict, owner.GetStatus());

        var latest = registry.Current with { Enable = null };
        registry.BeforeReplace = () => registry.Current = latest;
        Assert.Throws<IOException>(() => owner.Disable());
        Assert.NotNull(registry.Marker);
        Assert.NotNull(store.Journal);
        Assert.True(latest.Same(registry.Current));

        var next = new WindowsProxyLease(registry, store);
        Assert.Equal(WindowsProxyLeaseStatus.Conflict, next.GetStatus());
        Assert.Equal(WindowsProxyLeaseResult.Conflict, next.Recover());
        Assert.Null(registry.Marker);
        Assert.Null(store.Journal);
        Assert.True(latest.Same(registry.Current));
    }

    [Fact]
    public void TestRecoveryAfterAnActiveOwnerExitsUnexpectedly()
    {
        var registry = new MemoryRegistry(Existing);
        var store = new MemoryStore();
        Assert.Equal(WindowsProxyLeaseResult.Acquired, new WindowsProxyLease(registry, store).Enable(Port));
        store.SimulateProcessExit();

        Assert.Equal(WindowsProxyLeaseResult.Restored, new WindowsProxyLease(registry, store).Recover());
        Assert.True(Existing.Same(registry.Current));
        Assert.Null(store.Journal);
        Assert.Equal(2, registry.Notifications);
    }

    [Fact]
    public void FailedRestoreNotificationCanBeRecoveredWithoutASecondRegistryWrite()
    {
        var registry = new MemoryRegistry(Existing);
        var store = new MemoryStore();
        var lease = new WindowsProxyLease(registry, store);
        Assert.Equal(WindowsProxyLeaseResult.Acquired, lease.Enable(Port));
        registry.FailNotifications = true;

        Assert.Throws<IOException>(() => { lease.Disable(); });
        Assert.True(Existing.Same(registry.Current));
        Assert.Equal(WindowsProxyLeasePhase.Restoring, store.Journal?.Phase);
        Assert.Null(registry.Marker);
        Assert.Equal(WindowsProxyLeaseStatus.Pending, lease.GetStatus());

        registry.FailNotifications = false;
        Assert.Equal(WindowsProxyLeaseResult.Restored, new WindowsProxyLease(registry, store).Recover());
        Assert.Equal(2, registry.Commits);
        Assert.Equal(2, registry.Notifications);
        Assert.Null(store.Journal);
    }

    [Fact]
    public void FileJournalKeepsLastCompleteRecordIfAtomicReplacementFails()
    {
        InTemporaryDirectory(directory =>
        {
            var failMove = false;
            var store = new FileWindowsProxyLeaseStore(directory, (source, destination) =>
            {
                if (failMove)
                    throw new IOException("Simulated rename failure");
                File.Move(source, destination, overwrite: true);
            });
            using var ownership = store.TryLock();
            Assert.NotNull(ownership);
            var unusual = new WindowsProxyRegistryValues(new(0, [0, 1, 255]), null);
            var entry = new WindowsProxyLeaseJournal(2, Port, WindowsProxyLeasePhase.Preparing, unusual, Guid.NewGuid());
            store.Write(entry);

            failMove = true;
            Assert.Throws<IOException>(() => store.Write(entry with { Phase = WindowsProxyLeasePhase.Owned }));
            var fromDisk = Assert.IsType<WindowsProxyLeaseJournal>(store.Read());
            Assert.Equal(WindowsProxyLeasePhase.Preparing, fromDisk.Phase);
            Assert.Equal(Port, fromDisk.Port);
            Assert.Equal(entry.LeaseId, fromDisk.LeaseId);
            Assert.True(unusual.Same(fromDisk.Before));

            failMove = false;
            store.Write(entry with { Phase = WindowsProxyLeasePhase.Restoring });
            Assert.Equal(WindowsProxyLeasePhase.Restoring, store.Read()?.Phase);
            store.Delete();
            Assert.Null(store.Read());
        });
    }

    [Fact]
    public void WindowsFileLockBlocksAnotherStoreUntilReleased()
    {
        if (!OperatingSystem.IsWindows())
            return;

        InTemporaryDirectory(directory =>
        {
            static void Replace(string source, string destination) => File.Move(source, destination, overwrite: true);
            var first = new FileWindowsProxyLeaseStore(directory, Replace);
            var second = new FileWindowsProxyLeaseStore(directory, Replace);
            using (var owner = first.TryLock())
            {
                Assert.NotNull(owner);
                Assert.Null(second.TryLock());
            }
            using var next = second.TryLock();
            Assert.NotNull(next);
        });
    }

    [Fact]
    public void IncompleteJournalFailsClosedWithoutRegistryAccess()
    {
        InTemporaryDirectory(directory =>
        {
            File.WriteAllText(Path.Combine(directory, "system-proxy-lease.json"),
                """{"Version":1,"Port":9090,"Phase":1,"Before":{"Server":null}}""");
            var store = new FileWindowsProxyLeaseStore(directory, (source, destination) => File.Move(source, destination, overwrite: true));
            var registry = new MemoryRegistry(Applied);
            var lease = new WindowsProxyLease(registry, store);

            Assert.Throws<System.Text.Json.JsonException>(() => { lease.Recover(); });
            Assert.Equal(0, registry.Reads);
            Assert.Equal(0, registry.Commits);
            Assert.True(File.Exists(Path.Combine(directory, "system-proxy-lease.json")));
        });
    }

    private static void InTemporaryDirectory(Action<string> test)
    {
        var directory = Directory.CreateTempSubdirectory("ProxyGuy-lease-tests-");
        try { test(directory.FullName); }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class MemoryRegistry(WindowsProxyRegistryValues initial) : IWindowsProxyLeaseRegistry
    {
        internal WindowsProxyRegistryValues Current { get; set; } = initial;
        internal WindowsProxyRegistryValue? Marker { get; set; }
        internal Action? BeforeReplace { get; set; }
        internal bool FailAfterStagingServer { get; init; }
        internal bool FailNotifications { get; set; }
        internal int Reads { get; private set; }
        internal int Commits { get; private set; }
        internal int Notifications { get; private set; }

        public WindowsProxyRegistrySnapshot Read()
        {
            Reads++;
            return new(Current, Marker);
        }

        public bool TryReplace(WindowsProxyRegistrySnapshot expected, WindowsProxyRegistrySnapshot replacement)
        {
            BeforeReplace?.Invoke();
            if (!new WindowsProxyRegistrySnapshot(Current, Marker).Same(expected))
                return false;
            if (expected.Same(replacement))
                return true;

            var staged = Current with { Server = replacement.Values.Server };
            if (FailAfterStagingServer)
                throw new IOException("Simulated error after staging the first value");
            Current = staged with { Enable = replacement.Values.Enable };
            Marker = replacement.Marker;
            if (!expected.Values.Same(replacement.Values))
                Commits++;
            return true;
        }

        public void Notify()
        {
            if (FailNotifications)
                throw new IOException("Simulated WinINet failure");
            Notifications++;
        }
    }

    private sealed class MemoryStore : IWindowsProxyLeaseStore
    {
        private LeaseLock? _lock;
        internal WindowsProxyLeaseJournal? Journal { get; private set; }
        internal Action<WindowsProxyLeaseJournal>? BeforeWrite { get; set; }

        public IDisposable? TryLock() => _lock is null ? _lock = new LeaseLock(this) : null;
        public WindowsProxyLeaseJournal? Read() => Journal;

        public void Write(WindowsProxyLeaseJournal entry)
        {
            BeforeWrite?.Invoke(entry);
            Journal = entry;
        }

        public void Delete() => Journal = null;
        internal void SimulateProcessExit() => _lock = null;

        private sealed class LeaseLock(MemoryStore store) : IDisposable
        {
            public void Dispose()
            {
                if (ReferenceEquals(store._lock, this))
                    store._lock = null;
            }
        }
    }
}

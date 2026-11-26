using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Win32;
using ProxyGuy;

internal static class Program
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly WindowsProxyRegistryValues Missing = new(null, null);
    private static readonly WindowsProxyRegistryValues Prior = new(Text("http=proxy.invalid:8080;https=secure.invalid:8443"), Dword(1));
    private static readonly WindowsProxyRegistryValues Unusual = new(Text("%ProxyGuy_Disposable_Test%\0", type: 2),
        new(11, [1, 0, 0, 0, 0, 0, 0, 0]));

    private static int Main(string[] args)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException();
            if (args.Length == 1)
                Validate(args[0]);
            else if (args is [var directory, var id, var command, var port] && Guid.TryParseExact(id, "N", out var sandbox))
                Worker(directory, sandbox, command, int.Parse(port, System.Globalization.CultureInfo.InvariantCulture));
            else
                throw new ArgumentException("Expected a temporary directory or a sandbox worker command.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void Validate(string directory)
    {
        var id = Guid.NewGuid();
        var keyName = KeyName(id);
        using var key = Registry.CurrentUser.CreateSubKey(keyName);
        try
        {
            var registry = RegistryAdapter(id);
            var journalDirectory = Path.Combine(directory, id.ToString("N"));
            var store = Store(journalDirectory);
            var probe = new WindowsProxyLease(registry, store);
            Console.WriteLine($"Sandbox: HKCU\\{keyName} (no WinINet broadcast or personal Internet Settings access)");

            foreach (var (label, values, bypass, pac, autodetect) in new[]
            {
                ("without a previous proxy", Missing, false, false, false),
                ("with an enabled previous proxy", Prior, false, false, false),
                ("with exclusions and unusual prior raw types/bytes", Unusual, true, false, false),
                ("with PAC", Missing, true, true, false),
                ("with autodetect", Prior with { Enable = Dword(0) }, false, false, true)
            })
            {
                Seed(registry, values);
                const string bypassValue = "intranet.invalid;*.test;<local>";
                const string pacValue = "http://pac.invalid/disposable.pac";
                SetOptional(key, "ProxyOverride", bypass ? bypassValue : null);
                SetOptional(key, "AutoConfigURL", pac ? pacValue : null);
                using var connections = key.CreateSubKey("Connections");
                var flags = 1 | (pac ? 4 : 0) | (autodetect ? 8 : 0);
                var defaultSettings = ConnectionSettings(flags, bypass ? bypassValue : "", pac ? pacValue : "");
                var savedSettings = ConnectionSettings(1, "", "");
                connections.SetValue("DefaultConnectionSettings", defaultSettings, RegistryValueKind.Binary);
                connections.SetValue("SavedLegacySettings", savedSettings, RegistryValueKind.Binary);

                using var owner = new WorkerProcess(journalDirectory, id, "owner");
                var port = owner.ReadPort();
                AssertState(registry, WindowsProxyRegistryValues.Loopback(port), hasMarker: true);
                AssertNonOwnedValues();
                owner.Stop(WindowsProxyLeaseResult.Restored);
                AssertState(registry, values);
                AssertNonOwnedValues();
                Equal(WindowsProxyLeaseStatus.NoLease, probe.GetStatus());
                Console.WriteLine($"PASS: exact restoration on normal process exit {label}");

                void AssertNonOwnedValues()
                {
                    Equal(bypass ? bypassValue : null, key.GetValue("ProxyOverride") as string);
                    Equal(pac ? pacValue : null, key.GetValue("AutoConfigURL") as string);
                    Assert(connections.GetValue("DefaultConnectionSettings") is byte[] actual && defaultSettings.AsSpan().SequenceEqual(actual),
                        "Default connection settings changed.");
                    Assert(connections.GetValue("SavedLegacySettings") is byte[] legacy && savedSettings.AsSpan().SequenceEqual(legacy),
                        "Saved connection settings changed.");
                }
            }

            Seed(registry, Prior);
            using (var owner = new WorkerProcess(journalDirectory, id, "owner"))
            {
                var port = owner.ReadPort();
                using var contender = new WorkerProcess(journalDirectory, id, "contender");
                Equal("Busy", contender.Read());
                contender.Exit();
                Equal(WindowsProxyLeaseStatus.Busy, probe.GetStatus());
                AssertState(registry, WindowsProxyRegistryValues.Loopback(port), hasMarker: true);

                const string external = "external.invalid:8181";
                key.SetValue("ProxyServer", external, RegistryValueKind.String);
                owner.Stop(WindowsProxyLeaseResult.Conflict);
                AssertState(registry, new(Text(external), Dword(1)));
                Equal(WindowsProxyLeaseStatus.NoLease, probe.GetStatus());
            }
            Console.WriteLine("PASS: cross-process exclusion while live; foreign write survives conflict and cleanup");

            Seed(registry, Prior);
            using (var binder = new WorkerProcess(journalDirectory, id, "bind"))
            {
                var port = binder.ReadPort();
                using var contender = new WorkerProcess(journalDirectory, id, "occupied", port);
                Equal("AddressAlreadyInUse", contender.Read());
                contender.Exit();
                AssertState(registry, Prior);
                Equal(WindowsProxyLeaseStatus.NoLease, probe.GetStatus());
                binder.Stop(WindowsProxyLeaseResult.NoLease);
            }
            Console.WriteLine("PASS: real held TCP socket rejects startup before lease acquisition (standalone listener)");

            var replaceCount = 0;
            var blockedStore = new FileWindowsProxyLeaseStore(journalDirectory, (source, destination) =>
            {
                if (++replaceCount == 2)
                {
                    // After the registry commit, deny deletion/replacement of the current journal with a real file handle.
                    using var blocker = File.Open(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
                    WindowsProxyHelper.ReplaceJournal(source, destination);
                    throw new InvalidOperationException("Windows unexpectedly replaced a journal held without delete sharing.");
                }
                WindowsProxyHelper.ReplaceJournal(source, destination);
            });
            WithListener(0, port =>
            {
                try { new WindowsProxyLease(registry, blockedStore).Enable(port); }
                catch (Win32Exception ex) when (ex.NativeErrorCode is 5 or 32)
                {
                    Console.WriteLine($"Observed native MoveFileExW error {ex.NativeErrorCode} after registry commit");
                    return;
                }
                throw new InvalidOperationException("Expected a native journal replacement failure.");
            });
            AssertState(registry, Prior);
            Equal(WindowsProxyLeaseStatus.NoLease, probe.GetStatus());
            Console.WriteLine("PASS: real startup exception after acquisition rolls back and clears the journal");

            using (var owner = new WorkerProcess(journalDirectory, id, "owner"))
            {
                var port = owner.ReadPort();
                owner.Kill();
                AssertState(registry, WindowsProxyRegistryValues.Loopback(port), hasMarker: true);
                Equal(WindowsProxyLeaseStatus.Pending, probe.GetStatus());
                using var restarted = new WorkerProcess(journalDirectory, id, "owner");
                var nextPort = restarted.ReadPort();
                AssertState(registry, WindowsProxyRegistryValues.Loopback(nextPort), hasMarker: true);
                restarted.Stop(WindowsProxyLeaseResult.Restored);
            }
            AssertState(registry, Prior);
            Equal(WindowsProxyLeaseStatus.NoLease, probe.GetStatus());
            Console.WriteLine("PASS: force-terminated live owner; fresh process can re-acquire, then restore exact pre-crash state");

            using (var beforeCommit = new WorkerProcess(journalDirectory, id, "before-install-commit"))
            {
                var port = beforeCommit.ReadPort();
                beforeCommit.Kill();
                AssertState(registry, Prior);
                Equal(WindowsProxyLeaseStatus.Pending, probe.GetStatus());
                Seed(registry, WindowsProxyRegistryValues.Loopback(port));
                Equal(WindowsProxyLeaseStatus.Conflict, probe.GetStatus());
                RecoverInNewProcess(WindowsProxyLeaseStatus.Conflict, WindowsProxyLeaseResult.Conflict);
                AssertState(registry, WindowsProxyRegistryValues.Loopback(port));
            }
            Console.WriteLine("PASS: force-terminated before commit; an external writer's identical endpoint is not restored over");

            Seed(registry, Prior);
            using (var afterCommit = new WorkerProcess(journalDirectory, id, "after-install-commit"))
            {
                var port = afterCommit.ReadPort();
                afterCommit.Kill();
                AssertState(registry, WindowsProxyRegistryValues.Loopback(port), hasMarker: true);
                RecoverInNewProcess(WindowsProxyLeaseStatus.Pending, WindowsProxyLeaseResult.Restored);
                AssertState(registry, Prior);
            }
            Console.WriteLine("PASS: force-terminated after native install commit before journal promotion; explicit recovery restores exact state");

            using (var afterRestore = new WorkerProcess(journalDirectory, id, "after-restore-commit"))
            {
                afterRestore.ReadPort();
                afterRestore.Send("stop");
                Equal("restored-registry", afterRestore.Read());
                afterRestore.Kill();
                AssertState(registry, Prior);
                RecoverInNewProcess(WindowsProxyLeaseStatus.Pending, WindowsProxyLeaseResult.Restored);
                AssertState(registry, Prior);
                Equal(WindowsProxyLeaseStatus.NoLease, probe.GetStatus());
            }
            Console.WriteLine("PASS: force-terminated after native restore commit; explicit recovery completes pending notification callback and journal cleanup");

            void RecoverInNewProcess(WindowsProxyLeaseStatus status, WindowsProxyLeaseResult result)
            {
                using var recovered = new WorkerProcess(journalDirectory, id, "recover");
                Equal(status.ToString(), recovered.Read());
                Equal(result.ToString(), recovered.Read());
                recovered.Exit();
            }
        }
        finally
        {
            key.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(keyName);
        }
        using var leftover = Registry.CurrentUser.OpenSubKey(keyName);
        Assert(leftover is null, "Sandbox registry cleanup did not complete.");
        Console.WriteLine("PASS: disposable HKCU key removed");
    }

    private static void Worker(string directory, Guid id, string command, int port)
    {
        var installedPort = 0;
        var replaceCount = 0;
        var notifications = 0;
        var registry = RegistryAdapter(id, () =>
        {
            if (command == "after-restore-commit" && ++notifications == 2)
                Pause("restored-registry");
        });
        var store = new FileWindowsProxyLeaseStore(directory, (source, target) =>
        {
            ++replaceCount;
            if (command == "after-install-commit" && replaceCount == 2)
                Pause(installedPort);
            WindowsProxyHelper.ReplaceJournal(source, target);
            if (command == "before-install-commit" && replaceCount == 1)
                Pause(installedPort);
        });
        var lease = new WindowsProxyLease(registry, store);
        switch (command)
        {
            case "recover":
                Say(lease.GetStatus());
                Say(lease.Recover());
                return;
            case "contender":
                WithListener(port, actual =>
                {
                    Equal(WindowsProxyLeaseStatus.Busy, lease.GetStatus());
                    Equal(WindowsProxyLeaseResult.Busy, lease.Recover());
                    var result = lease.Enable(actual);
                    Equal(WindowsProxyLeaseResult.Busy, result);
                    Say(result);
                });
                return;
            case "occupied":
                try { WithListener(port, actual => lease.Enable(actual)); }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    Say(ex.SocketErrorCode);
                    return;
                }
                throw new InvalidOperationException("The listener unexpectedly acquired the occupied port.");
            case "bind":
            case "owner":
            case "before-install-commit":
            case "after-install-commit":
            case "after-restore-commit":
                WithListener(port, actual =>
                {
                    installedPort = actual;
                    if (command != "bind")
                        Equal(WindowsProxyLeaseResult.Acquired, lease.Enable(actual));
                    Say(actual);
                    Equal("stop", Console.ReadLine());
                    Say(lease.Disable());
                });
                return;
            default:
                throw new ArgumentException($"Unknown sandbox worker command: {command}");
        }
    }

    private static void WithListener(int port, Action<int> whenListening)
    {
        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
            whenListening(((IPEndPoint)listener.LocalEndpoint).Port);
        }
        finally { listener.Stop(); }
    }

    private static void Pause(object message)
    {
        Say(message);
        throw new InvalidOperationException($"Expected the coordinator to terminate this process, got '{Console.ReadLine()}'.");
    }

    private static void Say(object message)
    {
        Console.WriteLine(message);
        Console.Out.Flush();
    }

    private static string KeyName(Guid id) => $@"Software\ProxyGuy-LeaseValidation-{id:N}";

    private static WindowsProxyHelper.CurrentUserProxyRegistry RegistryAdapter(Guid id, Action? notify = null) =>
        new(KeyName(id), notify ?? (static () => { }));

    private static FileWindowsProxyLeaseStore Store(string directory) => new(directory, WindowsProxyHelper.ReplaceJournal);

    private static void Seed(IWindowsProxyLeaseRegistry registry, WindowsProxyRegistryValues values)
    {
        var before = registry.Read();
        Assert(before.Marker is null, "Fixture setup found an unexpected lease marker.");
        Assert(registry.TryReplace(before, new(values, null)), "Could not seed the disposable registry values.");
        AssertState(registry, values);
    }

    private static void AssertState(IWindowsProxyLeaseRegistry registry, WindowsProxyRegistryValues values, bool hasMarker = false)
    {
        var current = registry.Read();
        Assert(current.Values.Same(values), "Registry pair differs in value presence, raw type, or bytes.");
        Equal(hasMarker, current.Marker is not null);
    }

    private static WindowsProxyRegistryValue Text(string text, uint type = 1) => new(type, Encoding.Unicode.GetBytes(text + '\0'));
    private static WindowsProxyRegistryValue Dword(byte value) => new(4, [value, 0, 0, 0]);

    private static void SetOptional(RegistryKey key, string name, string? value)
    {
        if (value is null)
            key.DeleteValue(name, throwOnMissingValue: false);
        else
            key.SetValue(name, value, RegistryValueKind.String);
    }

    private static byte[] ConnectionSettings(int flags, string bypass, string pac)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0x46);
        writer.Write(1);
        writer.Write(flags);
        foreach (var text in new[] { "", bypass, pac })
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
        writer.Write(new byte[32]);
        return stream.ToArray();
    }

    private static void Assert(bool condition, string explanation)
    {
        if (!condition)
            throw new InvalidOperationException(explanation);
    }

    private static void Equal<T>(T expected, T actual) =>
        Assert(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected '{expected}', observed '{actual}'.");

    private sealed class WorkerProcess : IDisposable
    {
        private readonly Process _process;

        internal WorkerProcess(string directory, Guid id, string command, int port = 0)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            start.ArgumentList.Add(directory);
            start.ArgumentList.Add(id.ToString("N"));
            start.ArgumentList.Add(command);
            start.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _process = Process.Start(start) ?? throw new InvalidOperationException("Could not start sandbox worker.");
        }

        internal string Read() => _process.StandardOutput.ReadLineAsync().WaitAsync(Timeout).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException($"Sandbox worker {_process.Id} closed its output unexpectedly.");

        internal int ReadPort() => int.Parse(Read(), System.Globalization.CultureInfo.InvariantCulture);

        internal void Send(string command) => _process.StandardInput.WriteLine(command);

        internal void Stop(WindowsProxyLeaseResult expected)
        {
            Send("stop");
            Equal(expected.ToString(), Read());
            Exit();
        }

        internal void Exit()
        {
            Assert(_process.WaitForExit((int)Timeout.TotalMilliseconds), $"Sandbox worker {_process.Id} did not exit.");
            Equal(0, _process.ExitCode);
        }

        internal void Kill()
        {
            _process.Kill();
            Assert(_process.WaitForExit((int)Timeout.TotalMilliseconds), $"Sandbox worker {_process.Id} survived termination.");
        }

        public void Dispose()
        {
            try { if (!_process.HasExited) Kill(); }
            finally { _process.Dispose(); }
        }
    }
}

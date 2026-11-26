#if WINDOWS
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace ProxyGuy;

internal static class WindowsProxyHelper
{
    private const string InternetSettings = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    private static class ProductionLease
    {
        internal static readonly WindowsProxyLease Instance = CreateLease();
    }

    internal static WindowsProxyLeaseResult Enable(int port) => ProductionLease.Instance.Enable(port);
    internal static WindowsProxyLeaseResult Disable() => ProductionLease.Instance.Disable();
    internal static WindowsProxyLeaseResult Recover() => ProductionLease.Instance.Recover();
    internal static WindowsProxyLeaseStatus GetStatus() => ProductionLease.Instance.GetStatus();

    private static WindowsProxyLease CreateLease()
    {
        // One stable directory for this Windows user, including across app versions and logon sessions.
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(appData))
            throw new IOException("Windows local app data is unavailable.");

        return new WindowsProxyLease(new CurrentUserProxyRegistry(InternetSettings, NotifyWinInet),
            new FileWindowsProxyLeaseStore(Path.Combine(appData, "ProxyGuy"), ReplaceJournal));
    }

    internal static void ReplaceJournal(string source, string target)
    {
        const uint ReplaceExisting = 1;
        const uint WriteThrough = 8;
        if (!MoveFileExW(source, target, ReplaceExisting | WriteThrough))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not replace the Windows proxy lease journal.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existingFile, string newFile, uint flags);

    private static void NotifyWinInet()
    {
        const int SettingsChanged = 39;
        const int Refresh = 37;
        var changed = InternetSetOptionW(IntPtr.Zero, SettingsChanged, IntPtr.Zero, 0);
        var changeError = changed ? 0 : Marshal.GetLastPInvokeError();
        var refreshed = InternetSetOptionW(IntPtr.Zero, Refresh, IntPtr.Zero, 0);
        if (!changed || !refreshed)
            throw new Win32Exception(changed ? Marshal.GetLastPInvokeError() : changeError,
                "Could not notify WinINet of the Windows proxy settings change.");
    }

    [DllImport("wininet.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetOptionW(IntPtr internet, int option, IntPtr buffer, int length);

    internal sealed class CurrentUserProxyRegistry(string subKey, Action notify) : IWindowsProxyLeaseRegistry
    {
        internal const string MarkerName = "ProxyGuy.ProxyLease";
        private const string Server = "ProxyServer";
        private const string Enable = "ProxyEnable";
        private const int FileNotFound = 2;
        private const int MoreData = 234;
        private const int TransactionalConflict = 6800;

        public WindowsProxyRegistrySnapshot Read()
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKey)
                ?? throw new IOException("The Windows proxy registry key is unavailable.");
            return Read(key.Handle);
        }

        public bool TryReplace(WindowsProxyRegistrySnapshot expected, WindowsProxyRegistrySnapshot replacement)
        {
            try { return TryReplaceTransaction(expected, replacement); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == TransactionalConflict) { return false; }
        }

        private bool TryReplaceTransaction(WindowsProxyRegistrySnapshot expected, WindowsProxyRegistrySnapshot replacement)
        {
            // A non-transacted writer can invalidate this transaction. Do not fall back to
            // sequential registry writes: a changed proxy pair must never be partly restored.
            const uint DoNotPromote = 1;
            const uint QueryAndSetValue = 3;
            using var transaction = CreateTransaction(IntPtr.Zero, IntPtr.Zero, DoNotPromote, 0, 0, 0, "ProxyGuy system proxy lease");
            if (transaction.IsInvalid)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not begin a Windows proxy registry transaction.");

            Check(RegOpenKeyTransactedW(Registry.CurrentUser.Handle, subKey, 0, QueryAndSetValue,
                out var key, transaction, IntPtr.Zero));
            using (key)
            {
                if (!Read(key).Same(expected))
                    return false;
                if (expected.Same(replacement))
                    return true;

                WriteIfChanged(key, Server, expected.Values.Server, replacement.Values.Server);
                WriteIfChanged(key, Enable, expected.Values.Enable, replacement.Values.Enable);
                WriteIfChanged(key, MarkerName, expected.Marker, replacement.Marker);
                if (!CommitTransaction(transaction))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not commit the Windows proxy registry transaction.");
                return true;
            }
        }

        public void Notify() => notify();

        private static WindowsProxyRegistrySnapshot Read(SafeRegistryHandle key) =>
            new(new(ReadValue(key, Server), ReadValue(key, Enable)), ReadValue(key, MarkerName));

        private static WindowsProxyRegistryValue? ReadValue(SafeRegistryHandle key, string name)
        {
            // Read raw type and bytes (including terminators and unexpanded strings), rather than RegistryKey.GetValue.
            uint size = 0;
            var status = RegQueryValueExW(key, name, IntPtr.Zero, out var type, null, ref size);
            if (status == FileNotFound)
                return null;
            Check(status);

            while (true)
            {
                var data = new byte[size];
                status = RegQueryValueExW(key, name, IntPtr.Zero, out type, data, ref size);
                if (status == FileNotFound)
                    return null;
                if (status == MoreData)
                    continue;
                Check(status);
                if (size > data.Length)
                    continue;
                if (size < data.Length)
                    Array.Resize(ref data, (int)size);
                return new(type, data);
            }
        }

        private static void WriteIfChanged(SafeRegistryHandle key, string name, WindowsProxyRegistryValue? before,
            WindowsProxyRegistryValue? after)
        {
            if (WindowsProxyRegistryValue.Same(before, after))
                return;
            Check(after is null
                ? RegDeleteValueW(key, name)
                : RegSetValueExW(key, name, 0, after.Type, after.Data, (uint)after.Data.Length));
        }

        private static void Check(int status)
        {
            if (status != 0)
                throw new Win32Exception(status);
        }

        [DllImport("ktmw32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateTransaction(IntPtr attributes, IntPtr unitOfWork, uint options,
            uint isolationLevel, uint isolationFlags, uint timeout, string description);

        [DllImport("ktmw32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CommitTransaction(SafeFileHandle transaction);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegOpenKeyTransactedW(SafeRegistryHandle root, string subKey, uint options, uint access,
            out SafeRegistryHandle result, SafeFileHandle transaction, IntPtr reserved);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegQueryValueExW(SafeRegistryHandle key, string value, IntPtr reserved,
            out uint type, [Out] byte[]? data, ref uint size);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegSetValueExW(SafeRegistryHandle key, string value, uint reserved, uint type,
            byte[] data, uint size);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegDeleteValueW(SafeRegistryHandle key, string value);
    }
}
#endif

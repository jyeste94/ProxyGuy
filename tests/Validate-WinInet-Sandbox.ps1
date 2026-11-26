# Run INSIDE a disposable Windows Sandbox, with networking disabled. This script refuses other hosts.
# Use a local production-config executable (not a validation build), and configure the desired prior LAN
# settings with Internet Options before each run. No root certificate is installed or trusted here.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$App,
    [Parameter(Mandatory)][ValidateSet('Stop','Close','Terminate','Conflict','PortOccupied','InitializationFailure')][string]$Scenario,
    [Parameter(Mandatory)][string]$Report,
    [ValidateRange(1024,65535)][int]$Port = 19090,
    [switch]$ExpectProxy,
    [switch]$ExpectPac,
    [switch]$ExpectAutodetect,
    [switch]$ExpectBypass
)
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or [Environment]::UserName -cne 'WDAGUtilityAccount') {
    throw 'Refusing non-Sandbox host. Start a disposable Windows Sandbox with networking disabled.'
}
$sandboxHost = (Get-CimInstance Win32_ComputerSystem).DNSHostName
$sandboxId = [Guid]::Empty
if (![Guid]::TryParse($sandboxHost, [ref]$sandboxId)) {
    throw 'Refusing an unrecognized Sandbox hostname; the full DNS hostname must be a Sandbox GUID.'
}
$App = (Resolve-Path -LiteralPath $App).Path
if (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $App) 'ProxyGuy.Validation')) { throw 'The validation build does not enable WinINet.' }
if ([IO.Path]::GetFileName($App) -ne 'ProxyGuy.exe' -or (Get-Process ProxyGuy -ErrorAction SilentlyContinue)) {
    throw 'Use ProxyGuy.exe and start with no running instance.'
}
$Report = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Report)
if (Test-Path -LiteralPath $Report) { throw 'Choose a new evidence file.' }
$profileDir = Join-Path $env:LOCALAPPDATA 'ProxyGuy'
$journal = Join-Path $profileDir 'system-proxy-lease.json'
$staging = Join-Path $profileDir 'system-proxy-lease.tmp'
if ((Test-Path -LiteralPath $journal) -or (Test-Path -LiteralPath $staging)) { throw 'Use a fresh Sandbox, without a pending proxy lease.' }
Add-Type @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
public static class ProxyGuySandboxWinInet {
    [StructLayout(LayoutKind.Sequential)] struct List { public int Size; public IntPtr Connection; public int Count, Error; public IntPtr Options; }
    [StructLayout(LayoutKind.Explicit)] struct Value { [FieldOffset(0)] public int Flags; [FieldOffset(0)] public IntPtr String; [FieldOffset(0)] public long Time; }
    [StructLayout(LayoutKind.Sequential)] struct Option { public int Id; public Value Value; }
    [DllImport("wininet.dll", EntryPoint="InternetQueryOptionW", SetLastError=true)] static extern bool Query(IntPtr h, int id, ref List options, ref int size);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr allocation);
    public static object[] Effective() {
        int stride = Marshal.SizeOf(typeof(Option));
        var list = new List { Size = Marshal.SizeOf(typeof(List)), Count = 4, Options = Marshal.AllocHGlobal(4 * stride) };
        try {
            for (int i = 0; i < 4; i++) Marshal.StructureToPtr(new Option { Id = i + 1 }, IntPtr.Add(list.Options, i * stride), false);
            int size = list.Size;
            if (!Query(IntPtr.Zero, 75, ref list, ref size)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var result = new object[4];
            for (int i = 0; i < 4; i++) {
                var option = (Option)Marshal.PtrToStructure(IntPtr.Add(list.Options, i * stride), typeof(Option));
                if (i == 0) result[i] = option.Value.Flags;
                else if (option.Value.String != IntPtr.Zero) {
                    try { result[i] = Marshal.PtrToStringUni(option.Value.String); }
                    finally { GlobalFree(option.Value.String); }
                }
            }
            return result;
        } finally { Marshal.FreeHGlobal(list.Options); }
    }
}
'@
function Get-Values([Microsoft.Win32.RegistryKey]$Key, [string[]]$Names) {
    $result = [ordered]@{}
    foreach ($name in $Names) {
        if ($Key -and $Key.GetValueNames() -contains $name) {
            $value = $Key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            if ($value -is [byte[]]) { $value = [Convert]::ToBase64String($value) }
            $result[$name] = [ordered]@{ kind = $Key.GetValueKind($name).ToString(); value = $value }
        } else { $result[$name] = $null }
    }
    $result
}
function Get-State {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Internet Settings')
    try {
        $connections = $key.OpenSubKey('Connections')
        try {
            $effective = [ProxyGuySandboxWinInet]::Effective()
            [ordered]@{
                settings = Get-Values $key @('ProxyEnable','ProxyServer','ProxyOverride','AutoConfigURL','AutoDetect','ProxyGuy.ProxyLease')
                connections = Get-Values $connections @('DefaultConnectionSettings','SavedLegacySettings')
                wininet = [ordered]@{ flags = $effective[0]; proxy = $effective[1]; bypass = $effective[2]; pac = $effective[3] }
                journal = if (Test-Path -LiteralPath $journal -PathType Leaf) { Get-Content -LiteralPath $journal -Raw | ConvertFrom-Json }
            }
        } finally { if ($connections) { $connections.Dispose() } }
    } finally { if ($key) { $key.Dispose() } }
}
function Confirm([bool]$Condition, [string]$Failure) { if (!$Condition) { throw $Failure } }
function Same-State($Before, $After) {
    ($Before | ConvertTo-Json -Depth 10 -Compress) -ceq ($After | ConvertTo-Json -Depth 10 -Compress)
}
function Confirm-NoListener {
    Confirm (!(Get-NetTCPConnection -LocalAddress 127.0.0.1 -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)) 'The test listener is still bound.'
}
$evidence = [ordered]@{ scenario = $Scenario; port = $Port; startedUtc = [DateTime]::UtcNow.ToString('o'); result = 'failed' }
$original = $null; $recovery = $null; $binder = $null; $blocked = $false
try {
    Confirm-NoListener
    $before = Get-State
    $evidence.before = $before
    Confirm ($null -eq $before.settings['ProxyGuy.ProxyLease']) 'Unexpected lease marker.'
    if ($ExpectProxy) { Confirm (($before.wininet.flags -band 2) -and $before.wininet.proxy) 'No effective pre-existing proxy.' }
    if ($ExpectPac) { Confirm (($before.wininet.flags -band 4) -and $before.wininet.pac) 'No effective pre-existing PAC.' }
    if ($ExpectAutodetect) { Confirm ($before.wininet.flags -band 8) 'WinINet autodetection is not enabled.' }
    if ($ExpectBypass) { Confirm ([bool]$before.wininet.bypass) 'No effective pre-existing exclusion list.' }
    if ($Scenario -eq 'PortOccupied') {
        $binder = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $Port)
        $binder.Start()
    }
    if ($Scenario -eq 'InitializationFailure') {
        [void][IO.Directory]::CreateDirectory($staging)
        $blocked = $true
    }
    $original = Start-Process -FilePath $App -PassThru
    $evidence.pid = $original.Id
    $evidence.processStartUtc = $original.StartTime.ToUniversalTime().ToString('o')
    [void](Read-Host "In ProxyGuy Settings set port $Port and enable System proxy on start. Click Start proxy, then press Enter here")
    $evidence.afterStart = $owned = Get-State
    if ($Scenario -in 'PortOccupied','InitializationFailure') {
        Confirm (!$original.HasExited) 'App exited while reporting a startup error.'
        Confirm (Same-State $before $owned) 'Failed start changed WinINet settings or the lease journal.'
        $listener = Get-NetTCPConnection -LocalAddress 127.0.0.1 -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
        Confirm (!$listener -or $listener.OwningProcess -ne $original.Id) 'Failed start left an app listener open.'
        [void](Read-Host 'Verify the startup error in ProxyGuy, close the window normally, then press Enter')
    } else {
        $endpoint = "127.0.0.1:$Port"
        Confirm ($owned.settings.ProxyServer.value -ceq $endpoint -and $owned.settings.ProxyEnable.value -eq 1 -and
            $owned.settings['ProxyGuy.ProxyLease'] -and $owned.journal.Port -eq $Port) 'Application did not acquire the expected lease.'
        Confirm (($owned.wininet.flags -band 2) -and $owned.wininet.proxy -ceq $endpoint) 'WinINet does not report the ProxyGuy endpoint.'
        $listener = Get-NetTCPConnection -LocalAddress 127.0.0.1 -LocalPort $Port -State Listen
        Confirm ($listener.OwningProcess -eq $original.Id) 'The app does not own the expected listener.'
        switch ($Scenario) {
            Stop { [void](Read-Host 'Click Stop proxy in the app, then press Enter (leave the window open)') }
            Close { [void](Read-Host 'Close the app window normally, then press Enter') }
            Terminate {
                $original.Kill()
                Confirm ($original.WaitForExit(15000)) 'The original process did not terminate.'
                $evidence.orphan = Get-State
                Confirm (Same-State $owned $evidence.orphan) 'Termination changed the owned settings or recovery journal.'
                $recovery = Start-Process -FilePath $App -PassThru
                $evidence.recoveryPid = $recovery.Id
                [void](Read-Host 'Wait for the second launch to complete recovery without starting capture, then press Enter')
            }
            Conflict {
                [void](Read-Host 'Set a different proxy via Windows Internet Options and apply it (do not stop ProxyGuy yet), then press Enter')
                $evidence.foreign = Get-State
                Confirm ($evidence.foreign.settings.ProxyServer.value -and
                    $evidence.foreign.settings.ProxyServer.value -cne $endpoint) 'No external change was observed.'
                [void](Read-Host 'Click Stop proxy in ProxyGuy; check the conflict notice, then press Enter')
            }
        }
    }
    if ($binder) { $binder.Stop(); $binder = $null }
    $after = Get-State
    $evidence.after = $after
    $expected = $before
    if ($Scenario -eq 'Conflict') {
        $expected = $evidence.foreign
        $expected.settings['ProxyGuy.ProxyLease'] = $null
        $expected.journal = $null
    }
    Confirm (Same-State $expected $after) 'Registry values/types, connection blobs, effective WinINet or recovery journal differ.'
    Confirm-NoListener
    if ($Scenario -in 'Close','PortOccupied','InitializationFailure') {
        Confirm ($original.WaitForExit(15000) -and $original.ExitCode -eq 0) 'The original app did not exit normally.'
    }
    $evidence.result = 'passed'
} catch {
    $evidence.error = $_.Exception.Message
    throw
} finally {
    if ($binder) { $binder.Stop() }
    if ($blocked) { [IO.Directory]::Delete($staging) }
    foreach ($process in @($original,$recovery)) {
        if ($process) {
            if (!$process.HasExited) { [void]$process.CloseMainWindow(); [void]$process.WaitForExit(3000) }
            $process.Dispose()
        }
    }
    $evidence.finishedUtc = [DateTime]::UtcNow.ToString('o')
    $evidence | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $Report -Encoding UTF8
}

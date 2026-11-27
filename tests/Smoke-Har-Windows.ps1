# Run from Windows PowerShell 5.1 on an unlocked, dedicated Windows test desktop.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$App,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [ValidateRange(1024, 65535)][int]$ProxyPort = 19091,
    [ValidateSet('Workspace','Request','Authority')][string]$ExportCase = 'Workspace'
)
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or $PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::UserInteractive) {
    throw 'Run this test in Windows PowerShell 5.1 on an interactive desktop.'
}
$App = (Resolve-Path -LiteralPath $App).Path
$marker = Join-Path (Split-Path -Parent $App) 'ProxyGuy.Validation'
if (![IO.File]::Exists($marker) -or [IO.File]::ReadAllText($marker).Trim() -ne 'local-only-v1') {
    throw 'Use a separate build with -p:ProxyGuyValidation=true.'
}
if (Get-Process ProxyGuy -ErrorAction SilentlyContinue) { throw 'Use a desktop without another ProxyGuy process.' }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'OutputDirectory must not exist.' }
$out = (New-Item -ItemType Directory -Path ($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory))).FullName
$profile = [IO.Directory]::CreateDirectory((Join-Path $out 'profile')).FullName
$utf8 = [Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText((Join-Path $profile 'settings.json'), (@{
    Version = 1; Workspace = @{ Port = $ProxyPort; TakeOverSystemProxy = $false; Theme = 'Light'; WindowMaximized = $true }
} | ConvertTo-Json -Depth 4), $utf8)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
if (!('ProxyGuyHarDialogNative' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'WindowsHarDialogNative.cs') }
Add-Type -ReferencedAssemblies System.Drawing @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

public sealed class HarSmokeOrigin : IDisposable {
    private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    private readonly Task server;
    public int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }
    public HarSmokeOrigin() { listener.Start(); server = Serve(); }
    private async Task Serve() {
        while (true) {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { return; }
            using (client) {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                Stream stream = client.GetStream();
                ReadHeaders(stream);
                byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
                stream.Write(response, 0, response.Length);
            }
        }
    }
    public static void Capture(int proxyPort, int originPort, string path) {
        using (var client = new TcpClient(AddressFamily.InterNetwork)) {
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            client.Connect(IPAddress.Loopback, proxyPort);
            string authority = "127.0.0.1:" + originPort;
            string request = "GET http://" + authority + path + "?secret=HAR-test-secret HTTP/1.1\r\nHost: " + authority +
                "\r\nAuthorization: Bearer HAR-test-secret\r\nConnection: close\r\n\r\n";
            Stream stream = client.GetStream();
            byte[] bytes = Encoding.ASCII.GetBytes(request);
            stream.Write(bytes, 0, bytes.Length);
            if (!ReadHeaders(stream).StartsWith("HTTP/1.1 200 ") || stream.ReadByte() != 'o' || stream.ReadByte() != 'k')
                throw new IOException("Unexpected response from isolated loopback fixture: " + path);
        }
    }
    private static string ReadHeaders(Stream stream) {
        var headers = new StringBuilder();
        int suffix = 0;
        while (headers.Length < 16384) {
            int value = stream.ReadByte();
            if (value < 0) break;
            headers.Append((char)value);
            suffix = unchecked((suffix << 8) | value);
            if (suffix == 0x0D0A0D0A) return headers.ToString();
        }
        throw new IOException("Incomplete loopback HTTP headers.");
    }
    public void Dispose() { listener.Stop(); server.GetAwaiter().GetResult(); }
}

public static class HarSmokeWindows {
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    public static void Screenshot(IntPtr window, string path) {
        Rect rect;
        if (!GetWindowRect(window, out rect)) throw new InvalidOperationException("Could not find window bounds.");
        using (var image = new Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top))
        using (var graphics = Graphics.FromImage(image)) {
            var dc = graphics.GetHdc();
            try {
                if (!PrintWindow(window, dc, 2)) throw new InvalidOperationException("Could not capture window.");
            } finally { graphics.ReleaseHdc(dc); }
            image.Save(path, ImageFormat.Png);
        }
    }
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flag);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    public static void Click(IntPtr owner, int x, int y, bool right) {
        IntPtr previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try {
            if (GetAncestor(GetForegroundWindow(), 3) != owner ||
                GetAncestor(WindowFromPoint(new Point { X = x, Y = y }), 3) != owner)
                throw new InvalidOperationException("The pointer target is not owned by the foreground workspace.");
            if (!SetCursorPos(x, y)) throw new InvalidOperationException("Could not position cursor on the workspace.");
            mouse_event(right ? 0x0008u : 2u, 0, 0, 0, UIntPtr.Zero);
            mouse_event(right ? 0x0010u : 4u, 0, 0, 0, UIntPtr.Zero);
        } finally { if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous); }
    }
}
'@

$a = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]
$invoke = [System.Windows.Automation.InvokePattern]::Pattern
$value = [System.Windows.Automation.ValuePattern]::Pattern
$selection = [System.Windows.Automation.SelectionItemPattern]::Pattern
$raw = [System.Windows.Automation.TreeWalker]::RawViewWalker
$process = $null
$handle = [IntPtr]::Zero
$originA = $null
$originB = $null
$stage = 'startup'

function Wait-For([string]$Description, [scriptblock]$Probe) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($process -and $process.HasExited) { throw "ProxyGuy exited unexpectedly ($($process.ExitCode))." }
        try { if ($result = & $Probe) { return $result } }
        catch [System.Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 35
    } while ($clock.ElapsedMilliseconds -lt 12000)
    throw "Not observed before deadline ($stage): $Description"
}
function Find-Control($Root, $Property, $Value) {
    $Root.FindFirst($scope::Descendants, [System.Windows.Automation.PropertyCondition]::new($Property, $Value))
}
function Find-Id([string]$Id) { Find-Control $script:window ($a::AutomationIdProperty) $Id }
function Find-Name([string]$Name) { Find-Control $script:window ($a::NameProperty) $Name }
function Invoke-Name([string]$Name, [switch]$IncludePopups) {
    $command = Wait-For "invokable '$Name'" {
        $roots = @($script:window)
        if ($IncludePopups) {
            foreach ($owned in [ProxyGuyHarDialogNative]::OwnedWindows($handle)) { $roots += $a::FromHandle($owned) }
        }
        $condition = [System.Windows.Automation.PropertyCondition]::new($a::NameProperty, $Name)
        foreach ($root in $roots) {
            foreach ($item in $root.FindAll($scope::Descendants, $condition)) {
                $pattern = $null
                if ($item.Current.IsEnabled -and $item.TryGetCurrentPattern($invoke, [ref]$pattern)) {
                    if ($IncludePopups) { return $item }
                    return $pattern
                }
            }
        }
    }
    if ($IncludePopups) {
        $bounds = $command.Current.BoundingRectangle
        if ($command.Current.IsOffscreen -or $bounds.IsEmpty) { throw "Menu item '$Name' is not visible." }
        [HarSmokeWindows]::Click($handle, [int]($bounds.X + $bounds.Width / 2), [int]($bounds.Y + $bounds.Height / 2), $false)
    } else { $command.Invoke() }
}
function Select-Row([string]$Name, [bool]$Add) {
    $table = Wait-For 'request table' { Find-Id 'TrafficRequests' }
    $element = Wait-For "row '$Name'" { Find-Control $table ($a::NameProperty) $Name }
    while ($element) {
        $pattern = $null
        if ($element.TryGetCurrentPattern($selection, [ref]$pattern)) {
            if ($Add) { $pattern.AddToSelection() } else { $pattern.Select() }
            return
        }
        $element = $raw.GetParent($element)
    }
    throw "No SelectionItemPattern for $Name."
}
function Invoke-RowMenu([string]$ListId, [string]$Row, [string]$Command) {
    $element = Wait-For "row '$Row' in $ListId" {
        $list = Find-Id $ListId
        if ($list) { Find-Control $list ($a::NameProperty) $Row }
        elseif ($ListId -eq 'TrafficDomains') { Find-Name $Row }
    }
    $null = [HarSmokeWindows]::SetForegroundWindow($handle)
    Wait-For 'foreground workspace' { [HarSmokeWindows]::GetForegroundWindow() -eq $handle } | Out-Null
    $bounds = $element.Current.BoundingRectangle
    if ($element.Current.IsOffscreen -or $bounds.IsEmpty) { throw "Row '$Row' is not visible." }
    [HarSmokeWindows]::Click($handle, [int]($bounds.X + $bounds.Width / 2), [int]($bounds.Y + $bounds.Height / 2), $true)
    Invoke-Name $Command -IncludePopups
}
function Find-DialogButton($Dialog, [string]$Id) {
    $condition = [System.Windows.Automation.AndCondition]::new([System.Windows.Automation.Condition[]]@(
        [System.Windows.Automation.PropertyCondition]::new($a::AutomationIdProperty, $Id),
        [System.Windows.Automation.PropertyCondition]::new($a::ClassNameProperty, 'Button')))
    $Dialog.FindFirst($scope::Descendants, $condition)
}
function Find-FileNameField($Dialog) {
    foreach ($id in 'FileNameControlHost','1148') {
        $hostField = Find-Control $Dialog ($a::AutomationIdProperty) $id
        if (!$hostField) { continue }
        # Modern Save As may expose a real edit HWND as a Pane instead of a UIA Edit.
        $edit = Find-Control $hostField ($a::ClassNameProperty) 'Edit'
        if (!$edit) { $edit = Find-Control $hostField ($a::ControlTypeProperty) ([System.Windows.Automation.ControlType]::Edit) }
        if ($edit) { return $edit }
    }
}
function Find-SaveDialog {
    foreach ($candidate in [ProxyGuyHarDialogNative]::OwnedWindows($handle)) {
        $dialog = $a::FromHandle($candidate)
        if ($dialog.Current.ClassName -ne '#32770') { continue }
        $file = Find-FileNameField $dialog
        $save = Find-DialogButton $dialog '1'
        $cancel = Find-DialogButton $dialog '2'
        if ($file -and $save -and $cancel) {
            return @{ Handle = $candidate; FileName = $file; Save = $save; Cancel = $cancel }
        }
    }
}
function Wait-SaveDialog {
    try {
        $dialog = Wait-For 'Save As HWND owned by the workspace with filename, Save and Cancel controls' { Find-SaveDialog }
        Wait-For 'visible Save As foreground window' { [HarSmokeWindows]::GetForegroundWindow() -eq $dialog.Handle } | Out-Null
        return $dialog
    } catch {
        $owned = [ProxyGuyHarDialogNative]::OwnedWindows($handle) -join ', '
        throw "$($_.Exception.Message); workspace=$handle, foreground=$([HarSmokeWindows]::GetForegroundWindow()), owned HWNDs=[$owned]"
    }
}
function Set-SaveFileName($Dialog, [string]$Path) {
    $pattern = $null
    if ($Dialog.FileName.TryGetCurrentPattern($value, [ref]$pattern)) {
        $pattern.SetValue($Path)
        Wait-For 'filename control contains the authorized path' { $pattern.Current.Value -ceq $Path } | Out-Null
    } else {
        $edit = [IntPtr]$Dialog.FileName.Current.NativeWindowHandle
        [ProxyGuyHarDialogNative]::SetFileName($handle, $Dialog.Handle, $edit, $Path)
        if ([ProxyGuyHarDialogNative]::ReadFileName($handle, $Dialog.Handle, $edit, $Path.Length + 2) -cne $Path) {
            throw 'Native filename control did not contain the authorized path.'
        }
    }
}
function Invoke-SaveButton($Dialog, $Button) {
    $pattern = $null
    if ($Button.TryGetCurrentPattern($invoke, [ref]$pattern)) { $pattern.Invoke() }
    else { [ProxyGuyHarDialogNative]::Click($handle, $Dialog.Handle, [IntPtr]$Button.Current.NativeWindowHandle) }
}
function Confirm-Save($Dialog, [string]$Path) {
    Set-SaveFileName $Dialog $Path
    Invoke-SaveButton $Dialog $Dialog.Save
}
function Check-Har([string]$Path, [string[]]$Expected) {
    Wait-For 'destination published after save' { [IO.File]::Exists($Path) -and !(Find-SaveDialog) } | Out-Null
    $null = [ProxyGuyHarDialogNative]::LeaveHover($handle)
    $json = [IO.File]::ReadAllText($Path)
    if ($json.Contains('HAR-test-secret')) { throw 'Default HAR export leaked the synthetic secret.' }
    $har = ConvertFrom-Json -InputObject $json
    if ($har.log.version -ne '1.2' -or $har.log.creator.name -ne 'ProxyGuy' -or $har.log.entries.Count -ne $Expected.Count) {
        throw "Unexpected HAR header or entry count: $Path"
    }
    for ($i = 0; $i -lt $Expected.Count; ++$i) {
        $entry = $har.log.entries[$i]
        if ($entry.request.url -cne $Expected[$i] -or $entry.request.method -cne 'GET' -or $entry.response.status -ne 200) {
            throw "Unexpected HAR entry $i in ${Path}: $($entry.request.url), $($entry.response.status)"
        }
    }
    Write-Output "PASS $stage ($($Expected.Count) independently parsed HAR entries)"
}
function Check-IdleNotice([string]$Text) {
    try {
        Wait-For $Text {
            $notice = Find-Id 'WorkspaceNotice'
            if ($notice -and $notice.Current.Name -eq $Text -and !(Find-SaveDialog)) { $true }
        } | Out-Null
    } catch {
        $notice = Find-Id 'WorkspaceNotice'
        throw "$($_.Exception.Message); actual workspace notice: '$($notice.Current.Name)'"
    }
}
function Capture($Origin, [string]$Path) { [HarSmokeOrigin]::Capture($ProxyPort, $Origin.Port, $Path) }

function Complete-Smoke {
    $script:stage = 'graceful shutdown'
    if (@(Get-ChildItem -LiteralPath $out -Filter '.ProxyGuy-export-*.tmp' -Recurse -Force).Count) { throw 'Export left a temporary file.' }
    if (!$process.CloseMainWindow() -or !$process.WaitForExit(12000) -or $process.ExitCode -ne 0) { throw 'Isolated ProxyGuy did not exit normally.' }
    Write-Output "PASS native HAR UI ($ExportCase): $out"
}

try {
    $probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $ProxyPort)
    try { $probe.Start() } finally { $probe.Stop() }
    $originA = [HarSmokeOrigin]::new()
    $originB = [HarSmokeOrigin]::new()
    $launch = [Diagnostics.ProcessStartInfo]::new($App)
    $launch.UseShellExecute = $false
    $launch.WorkingDirectory = $out
    $launch.EnvironmentVariables['PROXYGUY_VALIDATION_DIR'] = $profile
    foreach ($key in 'PROXYGUY_METRICS_PATH','PROXYGUY_LIFECYCLE_PATH','PROXYGUY_RUN_ID') { $launch.EnvironmentVariables.Remove($key) }
    $process = [Diagnostics.Process]::Start($launch)
    $null = $process.Handle
    $handle = Wait-For 'workspace handle' { $process.Refresh(); if ($process.MainWindowHandle -ne [IntPtr]::Zero) { $process.MainWindowHandle } }
    $script:window = $a::FromHandle($handle)
    Invoke-Name 'Start proxy'
    Wait-For 'manual proxy listener' { $status = Find-Id 'WorkspaceStatus'; $status -and $status.Current.Name -like "*$ProxyPort*Manual proxy*" } | Out-Null
    Capture $originA '/alpha'
    Capture $originB '/beta'
    Capture $originA '/gamma'
    Wait-For 'three retained completed requests' { (Find-Id 'WorkspaceTrafficCounts').Current.Name -like '3 visible / 3 retained*0 active*' } | Out-Null
    $alpha = "http://127.0.0.1:$($originA.Port)/alpha"
    $beta = "http://127.0.0.1:$($originB.Port)/beta"
    $gamma = "http://127.0.0.1:$($originA.Port)/gamma"

    # Context flyouts are separate Windows UIA roots. Open each in a fresh isolated app;
    # keep all repeated save, overwrite and cancellation checks in one workspace run.
    if ($ExportCase -ne 'Workspace') {
        if ($ExportCase -eq 'Request') {
            $stage = 'single request'
            $saved = Join-Path $out 'one.har'
            Invoke-RowMenu 'TrafficRequests' '/alpha?secret=HAR-test-secret' 'Export as HAR'
            $expected = @($alpha)
        } else {
            $stage = 'authority'
            $saved = Join-Path $out 'authority.har'
            Invoke-RowMenu 'TrafficDomains' "127.0.0.1:$($originA.Port)" 'Export domain traffic'
            $expected = @($alpha,$gamma)
        }
        Confirm-Save (Wait-SaveDialog) $saved
        Check-Har $saved $expected
        Complete-Smoke
        return
    }

    $stage = 'multiple selection'
    Select-Row '/alpha?secret=HAR-test-secret' $false
    Select-Row '/beta?secret=HAR-test-secret' $true
    Wait-For '2 selected' { (Find-Id 'WorkspaceTrafficCounts').Current.Name -like '*2 selected*' } | Out-Null
    Invoke-Name 'Tools'
    Invoke-Name 'Selected HAR'
    $selected = Join-Path $out 'selected.har'
    Confirm-Save (Wait-SaveDialog) $selected
    Check-Har $selected @($alpha,$beta)

    $stage = 'filtered projection'
    $search = (Find-Id 'TrafficSearch').GetCurrentPattern($value)
    $search.SetValue('path:/beta')
    Wait-For 'single visible filtered entry' { (Find-Id 'WorkspaceTrafficCounts').Current.Name -like '1 visible / 3 retained*' } | Out-Null
    $filtered = Join-Path $out 'filtered.har'
    Invoke-Name 'Filtered HAR'
    Confirm-Save (Wait-SaveDialog) $filtered
    Check-Har $filtered @($beta)
    $search.SetValue('')
    Wait-For 'filter cleared' { (Find-Id 'WorkspaceTrafficCounts').Current.Name -like '3 visible / 3 retained*' } | Out-Null

    $stage = 'session under capture'
    $session = Join-Path $out 'session.har'
    Invoke-Name 'Session HAR'
    $dialog = Wait-SaveDialog
    Capture $originA '/after-snapshot'
    Confirm-Save $dialog $session
    Check-Har $session @($alpha,$beta,$gamma)
    Wait-For 'added request visible after save' { (Find-Id 'WorkspaceTrafficCounts').Current.Name -like '4 visible / 4 retained*0 active*' } | Out-Null
    $after = "http://127.0.0.1:$($originA.Port)/after-snapshot"

    $stage = 'cancel picker'
    $canceled = Join-Path $out 'canceled.har'
    Invoke-Name 'Session HAR'
    $dialog = Wait-SaveDialog
    Set-SaveFileName $dialog $canceled
    Invoke-SaveButton $dialog $dialog.Cancel
    Check-IdleNotice 'Export canceled.'
    if ([IO.File]::Exists($canceled)) { throw 'Cancel created a file.' }
    Write-Output 'PASS cancel picker leaves no destination'

    $stage = 'overwrite consent'
    $original = [IO.File]::ReadAllText($session)
    Invoke-Name 'Session HAR'
    Confirm-Save (Wait-SaveDialog) $session
    Invoke-Name 'Keep existing file'
    Check-IdleNotice 'Export canceled.'
    if ([IO.File]::ReadAllText($session) -cne $original) { throw 'Declining overwrite changed the file.' }
    Invoke-Name 'Session HAR'
    Confirm-Save (Wait-SaveDialog) $session
    Invoke-Name 'Replace file'
    Wait-For 'replacement published after consent' { [IO.File]::ReadAllText($session) -cne $original } | Out-Null
    Check-Har $session @($alpha,$beta,$gamma,$after)

    $stage = 'permission denied'
    $denied = [IO.Directory]::CreateDirectory((Join-Path $out 'denied')).FullName
    $acl = Get-Acl -LiteralPath $denied
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $deny = [Security.AccessControl.FileSystemAccessRule]::new($identity, [Security.AccessControl.FileSystemRights]::WriteData, [Security.AccessControl.AccessControlType]::Deny)
    $acl.AddAccessRule($deny)
    Set-Acl -LiteralPath $denied -AclObject $acl
    try {
        Invoke-Name 'Session HAR'
        Confirm-Save (Wait-SaveDialog) (Join-Path $denied 'forbidden.har')
        Check-IdleNotice "Couldn't write the export: access was denied."
        if (@(Get-ChildItem -LiteralPath $denied -Force).Count -ne 0) { throw 'Denied export left an artifact.' }
        Write-Output 'PASS permission denied leaves no destination'
    } finally {
        $acl.RemoveAccessRuleSpecific($deny)
        Set-Acl -LiteralPath $denied -AclObject $acl
    }

    Complete-Smoke
} catch {
    [IO.File]::WriteAllText((Join-Path $out 'failure.txt'), "${stage}: $($_ | Out-String)", $utf8)
    if ($handle -ne [IntPtr]::Zero -and !$process.HasExited) {
        try {
            [HarSmokeWindows]::Screenshot($handle, (Join-Path $out 'failure.png'))
            $script:window.FindAll($scope::Descendants, [System.Windows.Automation.Condition]::TrueCondition) |
                ForEach-Object { try { "$($_.Current.AutomationId)`t$($_.Current.Name)" } catch [System.Windows.Automation.ElementNotAvailableException] {} } |
                Set-Content -Encoding UTF8 -LiteralPath (Join-Path $out 'failure-uia.txt')
        } catch { Write-Warning "Could not collect failure evidence: $($_.Exception.Message)" }
    }
    throw
} finally {
    if ($process -and !$process.HasExited) {
        try {
            $dialog = Find-SaveDialog
            if ($dialog) { [ProxyGuyHarDialogNative]::Dismiss($handle, $dialog.Handle) }
        } catch { Write-Warning "Couldn't dismiss owned Save As dialog: $($_.Exception.Message)" }
        $null = $process.CloseMainWindow()
        if (!$process.WaitForExit(4000)) { $process.Kill(); $process.WaitForExit(); Write-Warning 'Forced cleanup of the isolated ProxyGuy process.' }
    }
    if ($process) { $process.Dispose() }
    if ($originB) { $originB.Dispose() }
    if ($originA) { $originA.Dispose() }
}

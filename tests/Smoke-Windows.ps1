# Run on an interactive Windows desktop, using a build with an isolated ApplicationId.
param(
    [Parameter(Mandatory=$true)][string]$App,
    [int]$ProxyPort = 9090,
    [string]$ScreenshotDirectory
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type -ReferencedAssemblies System.Drawing @'
using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Drawing;
public sealed class ProxyGuySmokeOrigin : IDisposable {
    readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    volatile bool stopped;
    public int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }
    public ProxyGuySmokeOrigin() { listener.Start(); Task.Run((Func<Task>)Accept); }
    async Task Accept() {
        while (!stopped) {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); }
            catch (SocketException) { if (stopped) return; throw; }
            catch (ObjectDisposedException) { return; }
            var _ = Task.Run(() => Handle(client));
        }
    }
    static void Handle(TcpClient client) {
        using (client) {
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            var stream = client.GetStream();
            var header = new StringBuilder();
            int suffix = 0;
            while (header.Length < 8192) {
                int next = stream.ReadByte();
                if (next < 0) return;
                header.Append((char)next);
                suffix = (suffix << 8) | next;
                if (suffix == 0x0D0A0D0A) break;
            }
            string[] lines = header.ToString().Split(new string[] { "\r\n" }, StringSplitOptions.None);
            string path = lines[0].Split(' ')[1];
            int length = 0;
            foreach (string line in lines)
                if (line.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(line.Substring(15).Trim(), out length);
            var input = new byte[length];
            for (int read = 0; read < length;) {
                int count = stream.Read(input, read, length-read);
                if (count == 0) return;
                read += count;
            }
            if (path == "/smoke-chunk") {
                Write(stream, "HTTP/1.1 200 OK\r\nConnection: close\r\nTransfer-Encoding: chunked\r\nContent-Type: text/plain\r\n\r\n5\r\nhello\r\n0\r\n\r\n");
                return;
            }
            if (path == "/smoke-empty") {
                Write(stream, "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n");
                return;
            }
            string status = path == "/smoke-error" ? "503 Service Unavailable" : "200 OK";
            byte[] body = path == "/smoke-post" ? input : Encoding.UTF8.GetBytes("{\"smoke\":true}");
            string encoding = "";
            if (path == "/smoke-gzip") {
                using (var compressed = new MemoryStream()) {
                    using (var zipper = new GZipStream(compressed, CompressionLevel.Optimal, true)) zipper.Write(body,0,body.Length);
                    body = compressed.ToArray();
                }
                encoding = "Content-Encoding: gzip\r\n";
            }
            Write(stream, "HTTP/1.1 " + status + "\r\nConnection: close\r\nX-Smoke: first\r\nX-Smoke: second\r\nContent-Type: application/json\r\n" + encoding + "Content-Length: " + body.Length + "\r\n\r\n");
            stream.Write(body, 0, body.Length);
        }
    }
    static void Write(Stream stream, string text) {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        stream.Write(bytes,0,bytes.Length);
    }
    public void Dispose() { stopped = true; listener.Stop(); }
}
public static class ProxyGuySmokeScreenshot {
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    public static void Save(IntPtr hwnd, string path) {
        Rect rect;
        if (!GetWindowRect(hwnd,out rect)) throw new InvalidOperationException("Cannot read window bounds.");
        using (var bitmap = new Bitmap(rect.Right-rect.Left,rect.Bottom-rect.Top)) {
            using (var graphics = Graphics.FromImage(bitmap)) {
                var hdc = graphics.GetHdc();
                try { if (!PrintWindow(hwnd,hdc,2)) throw new InvalidOperationException("Cannot render app window."); }
                finally { graphics.ReleaseHdc(hdc); }
            }
            bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }
}
'@
function Wait-For([string]$Description, [scriptblock]$Probe) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        $result = & $Probe
        if ($result) { return $result }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out: $Description"
}
function Find-Name([string]$Name) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $Name)
    return $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
function Find-Id([string]$Id) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    return $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
function Select-Item($Element) {
    $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
    while ($Element) {
        $pattern = $null
        if ($Element.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) {
            $pattern.Select()
            return
        }
        $Element = $walker.GetParent($Element)
    }
    throw 'Cannot select this UI element.'
}
function Set-Theme([string]$Theme) {
    $settings = Wait-For 'settings toolbar button' { Find-Id 'WorkspaceSettingsButton' }
    $settings.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $option = Wait-For "theme option $Theme" { Find-Id "WorkspaceTheme$Theme" }
    $option.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-For "active theme $Theme" { Find-Name "($Theme)" } | Out-Null
    $settings.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-For 'settings closed' { !(Find-Id 'WorkspaceThemeLight') } | Out-Null
    Write-Output "Theme selected: $Theme"
}
function Invoke-Button([string]$Name) {
    $element = Wait-For "button '$Name'" { Find-Name $Name }
    $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Save-Shot([string]$Name) {
    if ($ScreenshotDirectory) {
        # UI Automation sees state changes before DWM has presented the corresponding frame.
        Start-Sleep -Milliseconds 300
        $directory = [IO.Directory]::CreateDirectory($ScreenshotDirectory).FullName
        [ProxyGuySmokeScreenshot]::Save($process.MainWindowHandle, [IO.Path]::Combine($directory, "$Name.png"))
    }
}
function Send-Request([string]$Path, [string[]]$Options) {
    $result = & curl.exe --silent --show-error --max-time 8 --noproxy sentinel.invalid --proxy "http://127.0.0.1:$ProxyPort" @Options "http://127.0.0.1:$($origin.Port)$Path"
    if ($LASTEXITCODE -ne 0) { throw "curl failed for $Path ($LASTEXITCODE)" }
    return ($result -join "`n")
}
function Assert-Equal($Actual, $Expected, [string]$Description) {
    if ($Actual -ne $Expected) { throw "${Description}: expected '$Expected', got '$Actual'" }
}
if (Get-Process ProxyGuy -ErrorAction SilentlyContinue) { throw 'Close any running ProxyGuy before smoke testing.' }
$origin = New-Object ProxyGuySmokeOrigin
$process = $null
try {
    $process = Start-Process -FilePath (Resolve-Path $App).Path -PassThru
    $handle = Wait-For 'ProxyGuy window' {
        $process.Refresh(); if ($process.HasExited) { throw "ProxyGuy exited early ($($process.ExitCode))." }
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) { $process.MainWindowHandle }
    }
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
    Wait-For 'workspace start button' { Find-Name 'Start proxy' } | Out-Null
    Wait-For 'workspace preferences ready' { (Find-Name 'Start proxy').Current.IsEnabled } | Out-Null
    Set-Theme 'Light'
    Save-Shot 'proxyguy-empty'
    Invoke-Button 'Start proxy'
    Wait-For 'running proxy' { Find-Name 'Stop proxy' } | Out-Null
    Assert-Equal (Send-Request '/smoke-get' @()) '{"smoke":true}' 'GET response'
    Assert-Equal (Send-Request '/smoke-post' @('--data-binary','roundtrip')) 'roundtrip' 'POST bytes'
    Assert-Equal (Send-Request '/smoke-chunk' @()) 'hello' 'chunked response'
    Assert-Equal (Send-Request '/smoke-gzip' @('--compressed')) '{"smoke":true}' 'gzip response'
    Assert-Equal (Send-Request '/smoke-empty' @('--write-out','%{http_code}')) '204' 'empty status'
    Assert-Equal (Send-Request '/smoke-error' @('--output','NUL','--write-out','%{http_code}')) '503' 'error status'
    foreach ($route in 'get','post','chunk','gzip','empty','error') {
        Wait-For "recorded /smoke-$route" { Find-Name "/smoke-$route" } | Out-Null
    }
    Save-Shot 'proxyguy-capture'
    $search = (Find-Id 'TrafficSearch').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $search.SetValue('method:POST')
    Wait-For 'method filter' { (Find-Name '/smoke-post') -and !(Find-Name '/smoke-get') } | Out-Null
    $search.SetValue('response-body:smoke')
    Wait-For 'body filter' { (Find-Name '/smoke-get') -and !(Find-Name '/smoke-post') -and !(Find-Name '/smoke-gzip') } | Out-Null
    Invoke-Button 'Reset'
    Wait-For 'reset filters' { Find-Name '/smoke-post' } | Out-Null
    Invoke-Button 'Columns'
    $columnWidth = (Wait-For 'column width input' { Find-Id 'TrafficColumnWidth' }).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    Invoke-Button 'Defaults'
    Wait-For 'default column width' { $columnWidth.Current.Value -eq '48' } | Out-Null
    Wait-For 'ID header restored before resize' { (Find-Id 'TrafficColumnIdHeader').Current.BoundingRectangle.Width -gt 0 } | Out-Null
    Start-Sleep -Milliseconds 150
    $initialWidth = (Find-Id 'TrafficColumnIdHeader').Current.BoundingRectangle.Width
    $columnWidth.SetValue('88')
    Start-Sleep -Milliseconds 120
    Invoke-Button 'Set width'
    Wait-For 'committed new column width' { $columnWidth.Current.Value -eq '88' } | Out-Null
    Wait-For 'resized ID column' { (Find-Id 'TrafficColumnIdHeader').Current.BoundingRectangle.Width -gt $initialWidth + 10 } | Out-Null
    Write-Output "ID header resized: $initialWidth -> $((Find-Id 'TrafficColumnIdHeader').Current.BoundingRectangle.Width) px"
    Invoke-Button 'Defaults'
    Invoke-Button 'Columns'
    Select-Item (Find-Name '/smoke-get')
    Invoke-Button 'Response'
    Invoke-Button 'Headers'
    Wait-For 'first repeated response header value' { Find-Name 'first' } | Out-Null
    Wait-For 'second repeated response header value' { Find-Name 'second' } | Out-Null
    Invoke-Button 'Pretty'
    $editor = Wait-For 'inspector viewer' { Find-Id 'InspectorCode' }
    $valuePattern = $editor.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    Wait-For 'formatted JSON body' { $valuePattern.Current.Value -like '*"smoke": true*' } | Out-Null
    Invoke-Button 'JSON Tree'
    Wait-For 'JSON tree ready' { (Find-Name 'Expand All').Current.IsEnabled } | Out-Null
    Invoke-Button 'Expand All'
    Wait-For 'expanded JSON tree' { (Find-Name 'Collapse All').Current.IsEnabled } | Out-Null
    Wait-For 'JSON tree property' {
        $tree = Find-Id 'InspectorJsonTree'
        if (!$tree) { return }
        foreach ($node in $tree.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
            if ($node.Current.Name -ceq '"smoke"') { return $node }
        }
    } | Out-Null
    Set-Theme 'Dark'
    Save-Shot 'proxyguy-dark-inspector'
    Set-Theme 'Light'
    Invoke-Button 'Pause recording'
    Wait-For 'paused recording' { Find-Name 'Resume recording' } | Out-Null
    Assert-Equal (Send-Request '/smoke-paused' @()) '{"smoke":true}' 'response while recording paused'
    Start-Sleep -Milliseconds 400
    if (Find-Name '/smoke-paused') { throw 'Request sent during pause was recorded.' }
    Invoke-Button 'Resume recording'
    Invoke-Button 'Stop proxy'
    Wait-For 'stopped proxy' { Find-Name 'Start proxy' } | Out-Null
    Invoke-Button 'Start proxy'
    Wait-For 'restarted proxy' { Find-Name 'Stop proxy' } | Out-Null
    Assert-Equal (Send-Request '/smoke-restart' @()) '{"smoke":true}' 'response after restart'
    Wait-For 'request after restart' { Find-Name '/smoke-restart' } | Out-Null
    $null = $process.CloseMainWindow()
    if (!$process.WaitForExit(15000)) { throw 'App did not close.' }
    if ($process.ExitCode -ne 0) { throw "App closed with $($process.ExitCode)." }
    $client = [Net.Sockets.TcpClient]::new()
    try {
        try { $client.Connect('127.0.0.1', $ProxyPort) }
        catch [Net.Sockets.SocketException] { Write-Output 'PASS: loopback HTTP, filters, column width, duplicate headers, JSON inspector/tree, themes, pause, restart and close'; return }
        throw 'Listener is still reachable after the app closed.'
    }
    finally { $client.Dispose() }
}
finally {
    $origin.Dispose()
    if ($process -and !$process.HasExited) {
        $null = $process.CloseMainWindow()
        if (!$process.WaitForExit(4000)) { Stop-Process -Id $process.Id -Force }
    }
}

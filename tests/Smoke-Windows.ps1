# Run on an interactive Windows desktop using a separate ProxyGuyValidation build.
param(
    [Parameter(Mandatory=$true)][string]$App,
    [int]$ProxyPort = 9090,
    [string]$ScreenshotDirectory,
    [switch]$VerifyTools
)
$ErrorActionPreference = 'Stop'
$App = (Resolve-Path $App).Path
$marker = Join-Path (Split-Path $App) 'ProxyGuy.Validation'
if (!(Test-Path $marker) -or (Get-Content -Raw $marker).Trim() -ne 'local-only-v1') { throw 'Supply a dedicated ProxyGuyValidation build.' }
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
            if (path == "/smoke-close-delimited") {
                Write(stream, "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: text/plain\r\n\r\nclose-delimited-unique");
                return;
            }
            if (path == "/smoke-large") {
                Write(stream, "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: text/plain\r\nContent-Length: 2097152\r\n\r\n");
                Write(stream, "large-body-start ");
                byte[] block = Encoding.ASCII.GetBytes(new string('x', 4096));
                for (int left = 2097152 - 17; left > 0; left -= block.Length)
                    stream.Write(block, 0, Math.Min(left, block.Length));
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
        if ($process -and $process.HasExited) { throw "ProxyGuy exited early ($($process.ExitCode))." }
        $result = & $Probe
        if ($result) { return $result }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out: $Description"
}
function Find-Control($Property, [string]$Value) {
    $automation = [System.Windows.Automation.AutomationElement]
    $root = $automation::FromHandle($handle)
    $condition = [System.Windows.Automation.PropertyCondition]::new($Property, $Value)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
function Find-Name([string]$Name) {
    Find-Control ([System.Windows.Automation.AutomationElement]::NameProperty) $Name
}
function Find-Id([string]$Id) {
    Find-Control ([System.Windows.Automation.AutomationElement]::AutomationIdProperty) $Id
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
function Read-Code {
    $editor = Find-Id 'InspectorCode'
    if (!$editor) { return '' }
    $pattern = $null
    if ($editor.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$pattern)) { return $pattern.DocumentRange.GetText(4096) }
    if ($editor.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) { return $pattern.Current.Value }
    return ''
}
function Invoke-In([string]$Scope, [string]$Name) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $Name)
    $element = Wait-For "$Name within $Scope" {
        $container = Find-Id $Scope
        if ($container) { $container.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition) }
    }
    $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Invoke-Id([string]$Id) {
    (Wait-For $Id { Find-Id $Id }).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Reveal-Control([string]$Id) {
    $target = Wait-For $Id { Find-Id $Id }
    if (!$target.Current.IsOffscreen) { return $target }
    $ancestor = [System.Windows.Automation.TreeWalker]::RawViewWalker.GetParent($target)
    $scroll = $null
    while ($ancestor) {
        if ($ancestor.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$scroll) -and $scroll.Current.VerticallyScrollable) { break }
        $ancestor = [System.Windows.Automation.TreeWalker]::RawViewWalker.GetParent($ancestor)
    }
    if (!$ancestor) { throw "No scroll container for $Id." }
    for ($page = 0; $page -lt 6 -and $target.Current.IsOffscreen; $page++) {
        $scroll.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount, [System.Windows.Automation.ScrollAmount]::LargeIncrement)
        Start-Sleep -Milliseconds 150
        $target = Find-Id $Id
    }
    return (Wait-For "$Id visible" { $node = Find-Id $Id; if ($node -and !$node.Current.IsOffscreen) { $node } })
}
function Back-ToTraffic {
    $back = Wait-For 'tool back button' {
        $control = Find-Id 'NavViewBackButton'
        if (!$control) { $control = Find-Id 'BackButton' }
        if (!$control) { $control = Find-Name 'Back' }
        if (!$control) { $control = Find-Name ('Atr{0}s' -f [char]225) }
        if (!$control) { $control = Find-Name 'Navigate back' }
        $control
    }
    $back.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-For 'traffic workspace after tool' { Find-Id 'TrafficSearch' } | Out-Null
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
$profile = Join-Path ([IO.Path]::GetTempPath()) ('proxyguy-http-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($profile)
$oldProfile = $env:PROXYGUY_VALIDATION_DIR
$env:PROXYGUY_VALIDATION_DIR = $profile
$mapPath = Join-Path $profile 'map.json'
[IO.File]::WriteAllText($mapPath, '{"mapped":true}')
@{Version=1; Workspace=@{Port=$ProxyPort; TakeOverSystemProxy=$false; Theme='Light'; BodyCapture=@{MaxWireBytes=1048576; MaxDecodedBytes=65536}};
    MapLocalRules=@(@{Name='Smoke Map'; UrlPattern='/smoke-map'; LocalFilePath=$mapPath; StatusCode=201; Method='GET'; ContentTypeOverride='application/json'});
    BreakpointRules=@(@{UrlPattern='/smoke-break'; IsEnabled=$true})} |
    ConvertTo-Json -Depth 6 | Set-Content -Encoding ASCII (Join-Path $profile 'settings.json')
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
    Invoke-Button 'Settings'
    Wait-For 'dedicated capture settings' { Find-Name 'Apply capture' } | Out-Null
    Save-Shot 'settings'
    Invoke-Button 'Settings'
    Wait-For 'settings closed after screenshot' { !(Find-Id 'WorkspaceThemeLight') } | Out-Null
    Invoke-Button 'Start proxy'
    Wait-For 'running proxy' { Find-Name 'Stop proxy' } | Out-Null
    Assert-Equal (Send-Request '/smoke-get' @()) '{"smoke":true}' 'GET response'
    Assert-Equal (Send-Request '/smoke-post' @('--data-binary','roundtrip')) 'roundtrip' 'POST bytes'
    Assert-Equal (Send-Request '/smoke-chunk' @()) 'hello' 'chunked response'
    Assert-Equal (Send-Request '/smoke-gzip' @('--compressed')) '{"smoke":true}' 'gzip response'
    Assert-Equal (Send-Request '/smoke-close-delimited' @()) 'close-delimited-unique' 'unknown-length response'
    Assert-Equal (Send-Request '/smoke-large' @('--output','NUL','--write-out','%{size_download}')) '2097152' 'large forwarding keeps all bytes'
    Assert-Equal (Send-Request '/smoke-empty' @('--write-out','%{http_code}')) '204' 'empty status'
    Assert-Equal (Send-Request '/smoke-error' @('--output','NUL','--write-out','%{http_code}')) '503' 'error status'
    foreach ($route in 'get','post','chunk','gzip','empty','error') {
        Wait-For "recorded /smoke-$route" { Find-Name "/smoke-$route" } | Out-Null
    }
    Save-Shot 'proxyguy-capture'
    Invoke-Id 'WorkspaceFiltersButton'
    Wait-For 'advanced search choices' { Find-Name 'Save search' } | Out-Null
    Save-Shot 'advanced-filters'
    Invoke-Id 'WorkspaceFiltersButton'
    $search = (Find-Id 'TrafficSearch').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $search.SetValue('method:POST')
    Wait-For 'method filter' { (Find-Name '/smoke-post') -and !(Find-Name '/smoke-get') } | Out-Null
    $search.SetValue('response-body:smoke')
    Wait-For 'decoded compressed body filter' { (Find-Name '/smoke-get') -and (Find-Name '/smoke-gzip') -and !(Find-Name '/smoke-post') } | Out-Null
    $search.SetValue('response-body:hello')
    Wait-For 'decoded chunked body filter' { (Find-Name '/smoke-chunk') -and !(Find-Name '/smoke-get') } | Out-Null
    $search.SetValue('response-body:close-delimited-unique')
    Wait-For 'close-delimited body filter' { (Find-Name '/smoke-close-delimited') -and !(Find-Name '/smoke-chunk') } | Out-Null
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
    Wait-For 'formatted JSON body' { (Read-Code) -like '*"smoke": true*' } | Out-Null
    Wait-For 'JSON syntax selection' { (Find-Id 'InspectorCodeSyntax').Current.Name -eq 'JSON' } | Out-Null
    Save-Shot 'json-code'
    Invoke-Button 'Collapse All'
    Wait-For 'JSON fold hides inner line' { (Read-Code) -notlike '*"smoke": true*' } | Out-Null
    Invoke-Button 'Expand All'
    Wait-For 'JSON expands inner line' { (Read-Code) -like '*"smoke": true*' } | Out-Null
    Invoke-Button 'Maximize pane'
    Wait-For 'maximized inspector' { (Find-Name 'Restore panes') -and !(Find-Id 'TrafficRequests') } | Out-Null
    Save-Shot 'inspector-expanded'
    Invoke-Button 'Restore panes'
    Wait-For 'restored traffic table' { Find-Id 'TrafficRequests' } | Out-Null
    Invoke-Button 'Timing'
    Wait-For 'response timing projection' { Find-Name 'Headers to completion' } | Out-Null
    Invoke-Button 'Hex'
    Wait-For 'hex on a text message' { (Read-Code) -like '*7B 22 73 6D*' } | Out-Null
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
    $search.SetValue('url:smoke-large')
    Wait-For 'isolated large request row' { (Find-Name '/smoke-large') -and !(Find-Name '/smoke-get') } | Out-Null
    Select-Item (Find-Name '/smoke-large')
    Invoke-Button 'Body'
    Wait-For 'bounded large preview' { (Read-Code) -like '*large-body-start*' } | Out-Null
    Wait-For 'decoded prefix label' { Find-Name 'Decoded prefix only' } | Out-Null
    Save-Shot 'large-response'
    Invoke-Button 'Reset'
    Invoke-Button 'Structure'
    Invoke-In 'UrlStructure' "127.0.0.1:$($origin.Port)"
    Save-Shot 'url-structure'
    Invoke-In 'UrlStructure' '/smoke-gzip'
    Invoke-In 'UrlStructure' 'This endpoint'
    Wait-For 'structure filters without clearing ledger' { (Find-Name '/smoke-gzip') -and !(Find-Name '/smoke-get') } | Out-Null
    Invoke-Button 'Sequence'
    Wait-For 'sequence restored' { Find-Name '/smoke-get' } | Out-Null
    Invoke-Button 'Tools'
    Wait-For 'diagnostics row' { Find-Name 'Test local proxy' } | Out-Null
    Save-Shot 'diagnostics'
    Invoke-Button 'Test local proxy'
    Wait-For 'local self-test displayed' { Find-Name '/proxyguy-local-test' } | Out-Null
    Invoke-Button 'Tools'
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
    if ($VerifyTools) {
        Invoke-Button 'Map Local'
        Wait-For 'active persisted Map Local rule displayed' { Find-Name '/smoke-map' } | Out-Null
        Save-Shot 'map-local'
        Assert-Equal (Send-Request '/smoke-map' @('--write-out','%{http_code}')) '{"mapped":true}201' 'mapped bytes and status'
        Back-ToTraffic

        Invoke-Button 'Breakpoints'
        Wait-For 'Breakpoints rule page' { Find-Name 'Paused Requests' } | Out-Null
        $breakUrl = "http://127.0.0.1:$($origin.Port)/smoke-break"
        $breakFile = Join-Path $profile 'breakpoint.out'
        $breakClient = Start-Process curl.exe -PassThru -WindowStyle Hidden -RedirectStandardOutput $breakFile `
            -ArgumentList @('--silent','--show-error','--max-time','12','--noproxy','sentinel.invalid','--proxy',"http://127.0.0.1:$ProxyPort",$breakUrl)
        $null = $breakClient.Handle
        Select-Item (Wait-For 'suspended local request' { Find-Name $breakUrl })
        Save-Shot 'breakpoints'
        Invoke-Button 'Resume'
        if (!$breakClient.WaitForExit(15000) -or $breakClient.ExitCode -ne 0) { throw 'The resumed breakpoint did not forward.' }
        Assert-Equal (Get-Content -Raw $breakFile) '{"smoke":true}' 'breakpoint resumes the original request'
        Back-ToTraffic

        Invoke-Button 'Compose'
        $composeUrl = Wait-For 'composer URL editor' { Find-Id 'ComposerUrl' }
        Save-Shot 'composer'
        $composeUrl.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue("http://127.0.0.1:$($origin.Port)/smoke-compose")
        Wait-For 'Composer Send starts disabled' { $button = Find-Name 'Enviar'; $button -and !$button.Current.IsEnabled } | Out-Null
        $authorization = Reveal-Control 'ComposerAuthorize'
        $authorization.SetFocus()
        $toggle = $authorization.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        $toggle.Toggle()
        Wait-For 'checked Composer consent' { $toggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On } | Out-Null
        Wait-For 'Composer Send enabled only after consent' { (Find-Name 'Enviar').Current.IsEnabled } | Out-Null
        Invoke-Button 'Enviar'
        Wait-For 'Composer received success' { (Find-Id 'ComposerStatus').Current.Name -like 'HTTP 200*' } | Out-Null
        Reveal-Control 'ComposerStatus' | Out-Null
        Save-Shot 'composer-result'
        Invoke-Id 'ComposerClose'
        Wait-For 'closed Composer back to traffic' { Find-Id 'TrafficSearch' } | Out-Null
        Write-Output 'PASS: Map Local bytes/status, Breakpoint pause/resume, and Composer consent plus local response'
    }
    $null = $process.CloseMainWindow()
    if (!$process.WaitForExit(15000)) { throw 'App did not close.' }
    if ($process.ExitCode -ne 0) { throw "App closed with $($process.ExitCode)." }
    $client = [Net.Sockets.TcpClient]::new()
    try {
        try { $client.Connect('127.0.0.1', $ProxyPort) }
        catch [Net.Sockets.SocketException] { Write-Output 'PASS: HTTP, streamed and compressed bodies, structure navigation, CodeViewer/JSON tree, local test, themes, pause, restart and close'; return }
        throw 'Listener is still reachable after the app closed.'
    }
    finally { $client.Dispose() }
}
catch {
    if ($process -and !$process.HasExited) {
        try { Save-Shot 'failure' } catch { Write-Warning "Failure screenshot unavailable: $($_.Exception.Message)" }
    }
    throw
}
finally {
    $origin.Dispose()
    if ($process -and !$process.HasExited) {
        $null = $process.CloseMainWindow()
        if (!$process.WaitForExit(4000)) { Stop-Process -Id $process.Id -Force }
    }
    if ($ScreenshotDirectory -and (Test-Path (Join-Path $profile 'crash_log.txt'))) {
        $null = [IO.Directory]::CreateDirectory($ScreenshotDirectory)
        Copy-Item -LiteralPath (Join-Path $profile 'crash_log.txt') -Destination (Join-Path $ScreenshotDirectory 'proxyguy.log')
    }
    $env:PROXYGUY_VALIDATION_DIR = $oldProfile
    Remove-Item -LiteralPath $profile -Recurse -Force
}

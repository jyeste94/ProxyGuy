# Requires a separate -p:ProxyGuyValidation=true build and an interactive desktop.
param(
    [Parameter(Mandatory=$true)][string]$App,
    [Parameter(Mandatory=$true)][string]$Fixture,
    [string]$PreviousApp,
    [string]$PreviousDotnetRoot,
    [string]$Screenshot
)
$ErrorActionPreference = 'Stop'
$App = (Resolve-Path $App).Path
$Fixture = (Resolve-Path $Fixture).Path
$marker = Join-Path (Split-Path $App) 'ProxyGuy.Validation'
if (!(Test-Path $marker) -or (Get-Content -Raw $marker).Trim() -ne 'local-only-v1') { throw 'Supply a dedicated ProxyGuyValidation build.' }
if ($PreviousApp) {
    $PreviousApp = (Resolve-Path -LiteralPath $PreviousApp).Path
    $previousMarker = Join-Path (Split-Path $PreviousApp) 'ProxyGuy.Validation'
    if (!(Test-Path -LiteralPath $previousMarker) -or (Get-Content -Raw -LiteralPath $previousMarker).Trim() -ne 'local-only-v1') {
        throw 'PreviousApp must be a dedicated validation build.'
    }
}
if (Get-Process ProxyGuy -ErrorAction SilentlyContinue) { throw 'Close the running ProxyGuy before smoke testing.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
if ($Screenshot) {
    Add-Type -ReferencedAssemblies System.Drawing @'
using System;
using System.Drawing;
using System.Runtime.InteropServices;
public static class ProxyGuyTlsShot {
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    public static void Save(IntPtr hwnd, string path) {
        Rect rect;
        if (!GetWindowRect(hwnd,out rect)) throw new InvalidOperationException("Cannot get window bounds.");
        using (var bmp = new Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top)) {
            using (var g = Graphics.FromImage(bmp)) {
                var hdc = g.GetHdc();
                try { if (!PrintWindow(hwnd,hdc,2)) throw new InvalidOperationException("Cannot capture app window."); }
                finally { g.ReleaseHdc(hdc); }
            }
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }
}
'@
}
function Wait-For([string]$Description, [scriptblock]$Probe) {
    $until = [DateTime]::UtcNow.AddSeconds(20)
    do {
        if ($process -and $process.HasExited) { throw "ProxyGuy exited early ($($process.ExitCode))." }
        $result = & $Probe
        if ($result) { return $result }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $until)
    throw "Timed out waiting for $Description"
}
function Find-Ui([string]$Value, [switch]$Id) {
    $type = [System.Windows.Automation.AutomationElement]
    $property = if ($Id) { $type::AutomationIdProperty } else { $type::NameProperty }
    $condition = [System.Windows.Automation.PropertyCondition]::new($property, $Value)
    return $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
function Click([string]$Name) {
    (Wait-For "button $Name" { Find-Ui $Name }).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Search([string]$Query) {
    (Wait-For 'traffic search' { Find-Ui TrafficSearch -Id }).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Query)
}
function Select-Row([string]$Name) {
    $element = Wait-For "traffic row $Name" { Find-Ui $Name }
    $walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
    while ($element) {
        $pattern = $null
        if ($element.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) { $pattern.Select(); return }
        $element = $walker.GetParent($element)
    }
    throw "Cannot select $Name"
}
function Inspector-Text {
    $element = Find-Ui InspectorCode -Id
    if (!$element) { return '' }
    $pattern = $null
    if ($element.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$pattern)) { return $pattern.DocumentRange.GetText(4096) }
    if ($element.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) { return $pattern.Current.Value }
    return ''
}
function Stop-App($Process) {
    if (!$Process.HasExited) {
        $null = $Process.CloseMainWindow()
        if (!$Process.WaitForExit(10000)) { Stop-Process -Id $Process.Id -Force; throw 'ProxyGuy did not close normally.' }
    }
    if ($Process.ExitCode -ne 0) { throw "ProxyGuy exited $($Process.ExitCode)." }
}
# Opens the selected validation executable with its own runtime root and waits for its workspace.
function Open-App([string]$Executable = $App, [string]$DotnetRoot) {
    $oldRoot = $env:DOTNET_ROOT_X64
    try {
        if ($DotnetRoot) { $env:DOTNET_ROOT_X64 = $DotnetRoot }
        $script:process = Start-Process -FilePath $Executable -PassThru
    } finally {
        $env:DOTNET_ROOT_X64 = $oldRoot
    }
    $hwnd = Wait-For 'ProxyGuy window' {
        $process.Refresh()
        if ($process.HasExited) { throw "App exited $($process.ExitCode)." }
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) { $process.MainWindowHandle }
    }
    $script:window = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    Wait-For 'initialized application' { (Find-Ui 'Start proxy').Current.IsEnabled } | Out-Null
}
$profile = Join-Path ([IO.Path]::GetTempPath()) ('proxyguy-https-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory $profile
$manifest = Join-Path $profile 'origin.json'
$preferences = Join-Path $profile 'settings.json'
$pem = Join-Path $profile 'rootCert.pem'
$protected = Join-Path $profile 'rootCert.protected'
$oldProfile = $env:PROXYGUY_VALIDATION_DIR
$env:PROXYGUY_VALIDATION_DIR = $profile
$process = $origin = $portHolder = $null
try {
    $origin = Start-Process dotnet.exe -ArgumentList ('"' + $Fixture + '" origin "' + $manifest + '"') -WindowStyle Hidden -PassThru
    Wait-For 'HTTPS fixture' { if ($origin.HasExited) { throw "Fixture exited $($origin.ExitCode)." }; Test-Path $manifest } | Out-Null
    $root = (Get-Content -Raw $manifest | ConvertFrom-Json).Root
    $portHolder = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $portHolder.Server.ExclusiveAddressUse = $true
    $portHolder.Start()
    $port = $portHolder.LocalEndpoint.Port
    @{Version=1; Workspace=@{Port=$port; TakeOverSystemProxy=$false; Theme='Light'}; SslRules=@(@{HostPattern='localhost'; IsEnabled=$true; OriginRoot=$root})} |
        ConvertTo-Json -Depth 5 | Set-Content -Encoding ASCII $preferences

    Open-App
    Click 'Start proxy'
    Wait-For 'occupied-port error surfaced' { Find-Ui "Cannot listen on 127.0.0.1:$port. Try a different port." } | Out-Null
    if (Find-Ui 'Stop proxy') { throw 'App reported listening on an occupied port.' }
    $portHolder.Stop()
    $portHolder = $null
    if ($PreviousApp) {
        Stop-App $process
        Open-App $PreviousApp $PreviousDotnetRoot
        Click 'Start proxy'
        Wait-For 'previous version fixture CA' { (Test-Path $protected) -and (Test-Path $pem) } | Out-Null
        Stop-App $process
        $previousKey = (Get-FileHash $protected -Algorithm SHA256).Hash
        $previousPublic = (Get-FileHash $pem -Algorithm SHA256).Hash
        Open-App
    }
    Click 'Start proxy'
    Wait-For 'listener operating manually' { (Find-Ui WorkspaceStatus -Id).Current.Name -like "Recording*127.0.0.1:$port*Manual proxy" } | Out-Null
    if (!(Test-Path $protected) -or !(Test-Path $pem) -or (Test-Path (Join-Path $profile 'rootCert.pfx'))) { throw 'Expected protected key and public PEM only.' }
    $keyFingerprint = (Get-FileHash $protected -Algorithm SHA256).Hash
    $publicFingerprint = (Get-FileHash $pem -Algorithm SHA256).Hash
    if ($PreviousApp -and ($previousKey -ne $keyFingerprint -or $previousPublic -ne $publicFingerprint)) {
        throw 'Upgrade replaced the previous protected CA or public identity.'
    }
    & dotnet.exe $Fixture captured $manifest $pem $port
    if ($LASTEXITCODE -ne 0) { throw 'HTTPS request fixture failed.' }

    Search 'url:tls-post'
    Select-Row '/tls-post'
    Click 'Request'
    Click 'Headers'
    Wait-For 'captured request header' { Find-Ui 'request-header' } | Out-Null
    Click 'Pretty'
    Wait-For 'captured request JSON' { (Inspector-Text) -like '*request-body*' } | Out-Null
    Click 'Response'
    Click 'Headers'
    foreach ($value in 'first','second') { Wait-For "captured response header $value" { Find-Ui $value } | Out-Null }
    Click 'Pretty'
    Wait-For 'captured response JSON' { (Inspector-Text) -like '*request-body*' } | Out-Null
    Wait-For 'HTTPS JSON syntax mode' { (Find-Ui InspectorCodeSyntax -Id).Current.Name -eq 'JSON' } | Out-Null
    if ($Screenshot) {
        $target = [IO.Path]::GetFullPath($Screenshot)
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        Start-Sleep -Milliseconds 300
        [ProxyGuyTlsShot]::Save($process.MainWindowHandle, $target)
    }
    Search 'method:CONNECT'
    Wait-For 'CONNECT rows visible' { Find-Ui 'CONNECT' } | Out-Null
    Search 'url:tls-opaque-ip'
    Wait-For 'opaque IP not decoded' { (Find-Ui WorkspaceTrafficCounts -Id).Current.Name -like '0 visible / *' } | Out-Null
    if (Find-Ui '/tls-opaque-ip') { throw 'Opaque IP request unexpectedly appeared as HTTP.' }
    Stop-App $process
    $process = $null

    $settings = Get-Content -Raw $preferences | ConvertFrom-Json
    $settings.SslRules[0].IsEnabled = $false
    $settings.SslRules[0].OriginRoot = $null
    [IO.File]::WriteAllText($preferences, ($settings | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
    Open-App
    Click 'Start proxy'
    Wait-For 'restarted isolated listener' { (Find-Ui WorkspaceStatus -Id).Current.Name -like "Recording*127.0.0.1:$port*Manual proxy" } | Out-Null
    if ((Get-FileHash $protected -Algorithm SHA256).Hash -ne $keyFingerprint -or (Get-FileHash $pem -Algorithm SHA256).Hash -ne $publicFingerprint) {
        throw 'CA identity or protected key changed across a normal restart.'
    }
    & dotnet.exe $Fixture opaque $manifest $pem $port
    if ($LASTEXITCODE -ne 0) { throw 'Encrypted forwarding after rule removal failed.' }
    Wait-For 'one encrypted CONNECT retained' { (Find-Ui WorkspaceTrafficCounts -Id).Current.Name -like '1 visible / 1 retained*1 domains*0 active' } | Out-Null
    if (Find-Ui '/tls-disabled') { throw 'Disabled host was decrypted.' }
    Stop-App $process
    $process = $null
    if ($PreviousApp) {
        Open-App $PreviousApp $PreviousDotnetRoot
        Click 'Start proxy'
        Wait-For 'previous version reads upgraded preferences' { (Find-Ui WorkspaceStatus -Id).Current.Name -like "Recording*127.0.0.1:$port*Manual proxy" } | Out-Null
        if ((Get-FileHash $protected -Algorithm SHA256).Hash -ne $previousKey -or (Get-FileHash $pem -Algorithm SHA256).Hash -ne $previousPublic) {
            throw 'Rollback replaced the protected CA or public identity.'
        }
        & dotnet.exe $Fixture opaque $manifest $pem $port
        if ($LASTEXITCODE -ne 0) { throw 'Previous version failed encrypted forwarding after rollback.' }
        Stop-App $process
        $process = $null
        Write-Output 'PASS: previous CA and isolated v1 profile survive upgrade and rollback'
    }
    Write-Output 'PASS: occupied-port handling, persisted protected CA, per-client trust, captured HTTPS headers and JSON bodies, rule disable/removal and encrypted fallback'
} finally {
    if ($Screenshot -and $process -and !$process.HasExited -and $process.MainWindowHandle -ne [IntPtr]::Zero) {
        $failedTarget = [IO.Path]::ChangeExtension([IO.Path]::GetFullPath($Screenshot), '.failure.png')
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($failedTarget))
        [ProxyGuyTlsShot]::Save($process.MainWindowHandle, $failedTarget)
    }
    if ($process -and !$process.HasExited) { Stop-Process -Id $process.Id -Force; $null = $process.WaitForExit(5000) }
    if ($origin -and !$origin.HasExited) { Stop-Process -Id $origin.Id -Force; $null = $origin.WaitForExit(5000) }
    if ($portHolder) { $portHolder.Stop() }
    $env:PROXYGUY_VALIDATION_DIR = $oldProfile
    if ($Screenshot -and (Test-Path (Join-Path $profile 'crash_log.txt'))) {
        $logOutput = [IO.Path]::ChangeExtension([IO.Path]::GetFullPath($Screenshot), '.log')
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($logOutput))
        Copy-Item -LiteralPath (Join-Path $profile 'crash_log.txt') -Destination $logOutput
    }
    Remove-Item -LiteralPath $profile -Recurse -Force
}

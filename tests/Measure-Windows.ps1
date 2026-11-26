# Run from Windows PowerShell on an interactive, unlocked Windows desktop.
# This script only launches an isolated build made with -p:ProxyGuyValidation=true.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$App,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [ValidateRange(1, 65535)][int]$ProxyPort = 19090,
    [ValidateSet('All','A','B','C','None')][string]$Scenario = 'All',
    [switch]$Smoke,
    [switch]$ScrollAtCapacity,
    [switch]$FilterAt100k,
    [switch]$SkipExport,
    [ValidateRange(0, 1440)][int]$SustainedMinutes = 0,
    [ValidateRange(0, 1000)][int]$Cycles = 0,
    [string]$DotnetCountersPath
)
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or $PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::UserInteractive) {
    throw 'UI Automation requires Windows PowerShell 5.1 and an interactive Windows desktop.'
}
if (!$Smoke -and $SustainedMinutes -gt 0 -and $SustainedMinutes -lt 30) {
    throw 'Use at least 30 sustained minutes outside smoke mode.'
}
if ($ScrollAtCapacity -and $FilterAt100k) {
    throw 'Run the 50,000-row scroll and 100,000-row filter in separate runs so each has its own retention policy.'
}
$retentionLimit = if ($FilterAt100k) { 100000 } else { 50000 }
$App = (Resolve-Path -LiteralPath $App).Path
$marker = Join-Path (Split-Path -Parent $App) 'ProxyGuy.Validation'
if (![IO.File]::Exists($marker) -or [IO.File]::ReadAllText($marker).Trim() -ne 'local-only-v1') {
    throw 'Refusing to launch: build a separate output with -p:ProxyGuyValidation=true (ProxyGuy.Validation marker required).'
}
if (Get-Process ProxyGuy -ErrorAction SilentlyContinue) { throw 'Close existing ProxyGuy instances before measuring.' }
$lease = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ProxyGuy\system-proxy-lease.json'
if (Test-Path -LiteralPath $lease) { throw 'An existing Windows proxy lease was found. The benchmark will not touch it.' }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'OutputDirectory must not already exist.' }
$out = ([IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory))).FullName.TrimEnd('\')
$profileDirectory = [IO.Directory]::CreateDirectory((Join-Path $out 'profile')).FullName
$utf8 = New-Object System.Text.UTF8Encoding($false)
$settingsJson = @{ Version = 1; Workspace = @{ Port = $ProxyPort; RetentionLimit = $retentionLimit; TakeOverSystemProxy = $false; Theme = 'Light' } } |
    ConvertTo-Json -Depth 5
[IO.File]::WriteAllText((Join-Path $profileDirectory 'settings.json'), $settingsJson, $utf8)
$metrics = Join-Path $out 'app-metrics.jsonl'
$uiLog = Join-Path $out 'ui-actions.jsonl'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class ProxyGuyMeasureWindows {
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr window, uint command);
}
'@
$dotnet = (Get-Command dotnet.exe).Source
$harnessOutput = Join-Path $out 'harness'
& $dotnet build (Join-Path $PSScriptRoot 'WindowsLoad\WindowsLoad.csproj') -c Release -o $harnessOutput *> (Join-Path $out 'harness-build.log')
if ($LASTEXITCODE -ne 0) { throw "Benchmark harness build failed; see $out\harness-build.log." }
$harness = Join-Path $harnessOutput 'WindowsLoad.dll'
if ($DotnetCountersPath) { $DotnetCountersPath = (Resolve-Path -LiteralPath $DotnetCountersPath).Path }
else {
    $tool = Get-Command dotnet-counters.exe -ErrorAction SilentlyContinue
    if ($tool) { $DotnetCountersPath = $tool.Source }
}
$a = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]
$invoke = [System.Windows.Automation.InvokePattern]::Pattern
$value = [System.Windows.Automation.ValuePattern]::Pattern
$selection = [System.Windows.Automation.SelectionItemPattern]::Pattern
$scroll = [System.Windows.Automation.ScrollPattern]::Pattern
$textPattern = [System.Windows.Automation.TextPattern]::Pattern
$raw = [System.Windows.Automation.TreeWalker]::RawViewWalker
$clock = [System.Diagnostics.Stopwatch]
$clockFrequency = $clock::Frequency
$children = New-Object 'System.Collections.Generic.List[System.Diagnostics.Process]'
$workloads = New-Object 'System.Collections.Generic.List[object]'
$actionStates = @{}
$script:window = $null
$script:measurement = $null
$process = $null
$counters = $null
$summary = [ordered]@{
    utcStarted = [DateTime]::UtcNow.ToString('o'); appExe = $App; proxyPort = $ProxyPort; smoke = [bool]$Smoke
    os = [Environment]::OSVersion.VersionString; machine = $env:COMPUTERNAME; logicalProcessors = [Environment]::ProcessorCount
    processor = $env:PROCESSOR_IDENTIFIER; powershell = $PSVersionTable.PSVersion.ToString(); qpcFrequency = $clockFrequency
    timeZone = [TimeZoneInfo]::Local.Id; utcOffset = [DateTimeOffset]::Now.Offset.ToString()
    scrollAtCapacity = [bool]$ScrollAtCapacity; filterAt100k = [bool]$FilterAt100k; retainedLimit = $retentionLimit
    sustainedMinutes = $SustainedMinutes; exportRequested = !$Smoke -and !$SkipExport
    cyclesRequested = $Cycles; cyclesVerified = 0; externalCounters = 'not installed'; inAppMetrics = 'not observed'
    frameTimes = 'not measured by this harness'; workloads = $workloads; actionStates = $actionStates
}

function Start-Logged([string]$Executable, [string[]]$Arguments, [string]$LogName) {
    $quoted = ($Arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $child = Start-Process -FilePath $Executable -ArgumentList $quoted -WorkingDirectory $out -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $out "$LogName.stdout.log") -RedirectStandardError (Join-Path $out "$LogName.stderr.log")
    $null = $child.Handle # Keep a process handle so Windows PowerShell can read the real exit code.
    $children.Add($child)
    return $child
}

function Wait-Observed([string]$Description, [scriptblock]$Probe, [int]$Milliseconds = 4000) {
    $deadline = $clock::GetTimestamp() + [long]($clockFrequency * $Milliseconds / 1000)
    if ($script:measurement) { $deadline = [Math]::Min($deadline, [long]$script:measurement.endTicks) }
    do {
        try {
            $observed = & $Probe
            if ($observed) { return $observed }
        } catch [System.Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 30
    } while ($clock::GetTimestamp() -lt $deadline)
    throw "Not observed before deadline: $Description"
}

function Find-By($Root, $Property, [string]$Text) {
    $condition = [System.Windows.Automation.PropertyCondition]::new($Property, $Text)
    return $Root.FindFirst($scope::Descendants, $condition)
}
function Find-InWorkspace($Property, [string]$Text) {
    $element = Find-By $script:window $Property $Text
    if ($element) { return $element }
    if (!$process -or $process.HasExited) { return }
    # Popup transitions may invalidate a cached automation root even when the HWND is unchanged.
    $script:window = $a::FromHandle($script:workspaceHandle)
    return (Find-By $script:window $Property $Text)
}
function Find-Name([string]$Text) { Find-InWorkspace ($a::NameProperty) $Text }
function Find-Id([string]$Id) { Find-InWorkspace ($a::AutomationIdProperty) $Id }
function Invoke-Name([string]$Name) {
    $element = Wait-Observed $Name { Find-Name $Name }
    $element.GetCurrentPattern($invoke).Invoke()
}

function Clear-Traffic {
    (Wait-Observed 'Clear control' { Find-Id 'WorkspaceClearButton' }).GetCurrentPattern($invoke).Invoke()
    (Wait-Observed 'visible Clear confirmation' { Find-Id 'WorkspaceConfirmClear' }).GetCurrentPattern($invoke).Invoke()
    Wait-Observed 'Clear confirmation closed' { Find-Id 'WorkspaceClearButton' } | Out-Null
}

function Get-MeasuredRows {
    $root = Find-Id 'TrafficRequests'
    if (!$root) { throw 'The WinUI request table did not expose TrafficRequests.' }
    $texts = [System.Windows.Automation.PropertyCondition]::new($a::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    foreach ($item in $root.FindAll($scope::Descendants, $texts)) {
        if (!$item.Current.IsOffscreen -and $item.Current.Name -like '/measure/*/*') { $item }
    }
}

function Select-Row($Element) {
    while ($Element) {
        $pattern = $null
        if ($Element.TryGetCurrentPattern($selection, [ref]$pattern)) { $pattern.Select(); return }
        $Element = $raw.GetParent($Element)
    }
    throw 'No SelectionItemPattern on the row or ancestors.'
}

function Wait-Tick([long]$Tick) {
    while (($remaining = $Tick - $clock::GetTimestamp()) -gt 0) {
        Start-Sleep -Milliseconds ([Math]::Max(1, [int][Math]::Min(70, ($remaining * 1000d / $clockFrequency))))
    }
}

function Invoke-Measured([string]$Name, [scriptblock]$Action) {
    if ($process.HasExited) { throw "WinUI exited during $($script:measurement.scenario) with code $($process.ExitCode)." }
    $start = $clock::GetTimestamp()
    $utc = [DateTime]::UtcNow.ToString('o')
    $state = 'not-run-window-ended'; $detail = $null
    if ($start -ge $script:measurement.startTicks -and $start -lt $script:measurement.endTicks) {
        try { $detail = & $Action; $state = 'observed' }
        catch { $state = 'not-observed'; $detail = $_.Exception.Message }
    }
    $end = $clock::GetTimestamp()
    if ($state -eq 'observed' -and $end -ge $script:measurement.endTicks) { $state = 'observed-after-window' }
    $record = [ordered]@{
        scenario = $script:measurement.scenario; action = $Name; utc = $utc; endUtc = [DateTime]::UtcNow.ToString('o')
        startTicks = $start; endTicks = $end
        frequency = $clockFrequency; durationMs = ($end - $start) * 1000d / $clockFrequency; state = $state; detail = $detail
    }
    $actionStates[$state] = 1 + $actionStates[$state]
    [IO.File]::AppendAllText($uiLog, (($record | ConvertTo-Json -Compress -Depth 5) + "`r`n"), $utf8)
}

function Set-BenchTheme([string]$Theme) {
    $settings = Wait-Observed 'Settings button' { Find-Id 'WorkspaceSettingsButton' }
    if (!(Find-Id 'WorkspaceThemeDark')) { $settings.GetCurrentPattern($invoke).Invoke() }
    (Wait-Observed "$Theme theme option" { Find-Id "WorkspaceTheme$Theme" }).GetCurrentPattern($invoke).Invoke()
    Wait-Observed "$Theme theme selected" { Find-Name "($Theme)" } | Out-Null
    $settings.GetCurrentPattern($invoke).Invoke()
    Wait-Observed 'Settings closed' { !(Find-Id 'WorkspaceThemeDark') } | Out-Null
    return $Theme
}

function Measure-Filters {
    $box = (Wait-Observed 'traffic search' { Find-Id 'TrafficSearch' }).GetCurrentPattern($value)
    try {
        foreach ($text in 'm','me','meth','method:','method:P','method:PO','method:POST') { $box.SetValue($text) }
        Wait-Observed 'POST filter hides the GET-only workload' {
            $counts = Get-WorkspaceCounts
            $box.Current.Value -eq 'method:POST' -and $counts -and $counts.visible -eq 0 -and $counts.retained -gt 0
        } | Out-Null
    } finally { $box.SetValue('') }
    Wait-Observed 'requests appear after filter reset' { Get-MeasuredRows | Select-Object -First 1 } | Out-Null
    'rapid prefixes, empty POST projection, then restored GET rows'
}

function Measure-Domain([string]$Authority) {
    $row = Wait-Observed "sidebar row $Authority" {
        $domains = Find-Id 'TrafficDomains'
        if ($domains) { Find-By $domains ($a::NameProperty) $Authority }
    }
    Select-Row $row
    Wait-Observed "Active: $Authority" { Find-Name "Active: $Authority" } | Out-Null
    return $Authority
}
function Measure-Selection {
    $rows = @(Get-MeasuredRows | Select-Object -First 20)
    if ($rows.Count -lt 2) { throw 'Fewer than two realized request rows are accessible.' }
    Select-Row $rows[0]
    Invoke-Name 'Response'
    Invoke-Name 'Body'
    Wait-Observed 'read-only response body viewer' { Find-Id 'InspectorCode' } | Out-Null
    $paths = @($rows | ForEach-Object { $_.Current.Name })
    $selectionStarted = $clock::GetTimestamp()
    foreach ($row in $rows) { Select-Row $row }
    $path = $paths[-1]
    $sequence = [int]($path.Substring($path.LastIndexOf('/') + 1))
    $expected = $originInfo.Urls[$sequence % $originInfo.Urls.Count] + $path
    $wantedBodyPath = '"path"\s*:\s*"' + [Regex]::Escape($path) + '"'
    Wait-Observed 'latest selection owns the inspector metadata' { Find-Name $expected } | Out-Null
    $metadataObserved = $clock::GetTimestamp()
    Wait-Observed 'latest selection owns the JSON response body' {
        $editor = Find-Id 'InspectorCode'
        if (!$editor) { return }
        $pattern = $null
        $bodyText = if ($editor.TryGetCurrentPattern($value, [ref]$pattern) -and $pattern.Current.Value) {
            $pattern.Current.Value
        } elseif ($editor.TryGetCurrentPattern($textPattern, [ref]$pattern)) {
            $pattern.DocumentRange.GetText(-1)
        }
        $bodyText -and $bodyText -cmatch $wantedBodyPath -and $bodyText.Contains('proxyguy-local-benchmark')
    } | Out-Null
    return @{
        requestsSelected = $rows.Count; inspectorUrl = $expected; selectionStartedTicks = $selectionStarted
        metadataObservedTicks = $metadataObserved; bodyObservedTicks = $clock::GetTimestamp()
    }
}

function Measure-Scroll {
    $row = Wait-Observed 'realized request row' { Get-MeasuredRows | Select-Object -First 1 }
    $beforePath = $row.Current.Name
    $pattern = $null
    while ($row) {
        if ($row.TryGetCurrentPattern($scroll, [ref]$pattern) -and $pattern.Current.VerticallyScrollable) { break }
        $row = $raw.GetParent($row)
    }
    if (!$row) { throw 'The request table does not expose a vertically scrollable UIA ScrollPattern.' }
    $before = $pattern.Current.VerticalScrollPercent
    $amount = if ($before -gt 90) { [System.Windows.Automation.ScrollAmount]::LargeDecrement } else { [System.Windows.Automation.ScrollAmount]::LargeIncrement }
    $pattern.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount, $amount)
    $afterPath = (Wait-Observed 'vertical position and first realized row changed' {
        if ($pattern.Current.VerticalScrollPercent -eq $before) { return }
        $current = Get-MeasuredRows | Select-Object -First 1
        if ($current -and $current.Current.Name -ne $beforePath) { $current }
    }).Current.Name
    return @{ before = $before; after = $pattern.Current.VerticalScrollPercent; beforePath = $beforePath; afterPath = $afterPath }
}

function Find-DialogButton($Dialog, [bool]$Confirm) {
    $id = if ($Confirm) { '1' } else { '2' }
    $names = if ($Confirm) { @('Save', 'Guardar') } else { @('Cancel', 'Cancelar') }
    foreach ($name in $names) {
        if ($button = Find-By $Dialog ($a::NameProperty) $name) { return $button }
    }
    $button = Find-By $Dialog ($a::AutomationIdProperty) $id
    $pattern = $null
    if ($button -and $button.TryGetCurrentPattern($invoke, [ref]$pattern)) { return $button }
}

function Find-OwnedSaveDialog {
    $windows = $a::RootElement.FindAll($scope::Children, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($candidate in $windows) {
        $handle = [IntPtr]$candidate.Current.NativeWindowHandle
        if ($handle -eq [IntPtr]::Zero) { continue }
        $owned = $candidate.Current.ProcessId -eq $process.Id
        while (!$owned -and ($handle = [ProxyGuyMeasureWindows]::GetWindow($handle, 4)) -ne [IntPtr]::Zero) {
            $owned = $handle -eq $script:workspaceHandle
        }
        if ($owned -and (Get-SaveFileName $candidate) -and (Find-DialogButton $candidate $true)) { return $candidate }
    }
}

function Get-SaveFileName($Dialog) {
    $field = Find-By $Dialog ($a::AutomationIdProperty) 'FileNameControlHost'
    if (!$field) { $field = Find-By $Dialog ($a::AutomationIdProperty) '1001' }
    if (!$field) { $field = Find-By $Dialog ($a::NameProperty) 'File name:' }
    if (!$field) { $field = Find-By $Dialog ($a::NameProperty) 'Nombre de archivo:' }
    if (!$field) { return }
    $pattern = $null
    if ($field.TryGetCurrentPattern($value, [ref]$pattern)) { return $field }
    $edit = [System.Windows.Automation.PropertyCondition]::new($a::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
    return $field.FindFirst($scope::Descendants, $edit)
}

function Measure-Export {
    $path = Join-Path $out 'during-capture.har'
    Invoke-Name 'Tools'
    try {
        Invoke-Name 'Session HAR'
        $dialog = Wait-Observed 'ProxyGuy-owned Save As dialog' { Find-OwnedSaveDialog } 8000
        (Get-SaveFileName $dialog).GetCurrentPattern($value).SetValue($path)
        (Find-DialogButton $dialog $true).GetCurrentPattern($invoke).Invoke()
        Wait-Observed 'HAR written and completed' {
            if (!(Test-Path -LiteralPath $path)) { return }
            $entry = Get-Item -LiteralPath $path
            if ($entry.Length -gt 0 -and (Find-Name 'Session HAR').Current.IsEnabled) { $entry }
        } 8000 | Out-Null
        return @{ artifact = $path; bytes = (Get-Item -LiteralPath $path).Length }
    } finally {
        if ($owned = Find-OwnedSaveDialog) {
            $cancel = Find-DialogButton $owned $false
            if ($cancel) { $cancel.GetCurrentPattern($invoke).Invoke() }
        }
        $tools = Find-Name 'Tools'
        if ($tools -and (Find-Name 'Session HAR')) { $tools.GetCurrentPattern($invoke).Invoke() }
    }
}

function Measure-Clear {
    $before = (Wait-Observed 'request before Clear' { Get-MeasuredRows | Select-Object -First 1 }).Current.Name
    Clear-Traffic
    Wait-Observed 'old request evicted while new requests arrive' {
        if (!(Find-Name $before)) { Get-MeasuredRows | Select-Object -First 1 }
    } | Out-Null
    return @{ removed = $before; repopulated = $true }
}

function Get-WorkspaceCounts {
    $node = Find-Id 'WorkspaceTrafficCounts'
    if (!$node) { return }
    $caption = $node.Current.Name
    if ($caption -match '^(.+?) visible / (.+?) retained .*? ([0-9][0-9., ]*) active') {
        return @{
            visible = [int]($Matches[1] -replace '[^0-9]')
            retained = [int]($Matches[2] -replace '[^0-9]')
            active = [int]($Matches[3] -replace '[^0-9]')
            caption = $caption
        }
    }
}

function Get-RetentionLabel([int]$Count) {
    $counts = Get-WorkspaceCounts
    if ($counts -and $counts.retained -eq $Count) { return $counts.caption }
}

function Get-Percentiles([double[]]$Samples) {
    if (!$Samples.Count) { return $null }
    [Array]::Sort($Samples)
    return @{
        count = $Samples.Count
        p50 = $Samples[[int][Math]::Ceiling(0.50 * $Samples.Count) - 1]
        p95 = $Samples[[int][Math]::Ceiling(0.95 * $Samples.Count) - 1]
        p99 = $Samples[[int][Math]::Ceiling(0.99 * $Samples.Count) - 1]
        max = $Samples[-1]
    }
}

function Save-ResourceSummary([string]$Folder, $Window) {
    $csv = Join-Path $Folder 'processes.csv'
    if (!(Test-Path -LiteralPath $csv)) { return }
    $inWindow = Import-Csv -LiteralPath $csv | Where-Object { [long]$_.ticks -ge $Window.startTicks -and [long]$_.ticks -lt $Window.endTicks }
    $roles = [ordered]@{}
    foreach ($role in ($inWindow | Group-Object role)) {
        $cpu = foreach ($row in $role.Group) {
            if ($row.cpuIntervalStartTicks -and [long]$row.cpuIntervalStartTicks -ge $Window.startTicks) {
                [double]::Parse($row.cpuPercentOfOneCore, [Globalization.CultureInfo]::InvariantCulture)
            }
        }
        $roles[$role.Name] = @{
            pid = [int]$role.Group[0].pid; firstTicks = [long]$role.Group[0].ticks; lastTicks = [long]$role.Group[-1].ticks
            cpuPercentOfOneCore = Get-Percentiles $cpu
            workingSetBytes = Get-Percentiles @($role.Group | ForEach-Object { [double]$_.workingSetBytes })
            privateBytes = Get-Percentiles @($role.Group | ForEach-Object { [double]$_.privateBytes })
        }
    }
    [IO.File]::WriteAllText((Join-Path $Folder 'resources.json'), ($roles | ConvertTo-Json -Depth 6), $utf8)
}

function Invoke-Scenario([string]$Name, [int]$Rate, [int]$Seconds, [scriptblock]$Interactions) {
    $folder = [IO.Directory]::CreateDirectory((Join-Path $out $Name)).FullName
    $generator = Start-Logged $dotnet @($harness, 'load', $folder, $originPath, "$ProxyPort", $Name, "$Rate", "$Seconds") "$Name-generator"
    $windowFile = Join-Path $folder 'window.json'
    $script:measurement = Wait-Observed 'generator clock window' {
        if ($generator.HasExited) { throw "Generator exited with $($generator.ExitCode); see $Name-generator.stderr.log." }
        if (Test-Path -LiteralPath $windowFile) { Get-Content -LiteralPath $windowFile -Raw | ConvertFrom-Json }
    }
    $scenarioWindow = $script:measurement
    if ($script:measurement.frequency -ne $clockFrequency) { throw 'Incompatible stopwatch clocks across processes.' }
    $sampleStop = Join-Path $folder 'sample-stop'
    $rolePids = @("app:$($process.Id)", "origin:$($originProcess.Id)", "generator:$($generator.Id)", "uia:$PID", 'sampler:self')
    if ($counters -and !$counters.HasExited) { $rolePids += "external-counters:$($counters.Id)" }
    $sampler = Start-Logged $dotnet (@($harness, 'sample', (Join-Path $folder 'processes.csv'), $sampleStop) + $rolePids) "$Name-sampler"
    try {
        Write-Host "$Name`: $Rate req/s for ${Seconds}s, generator PID $($generator.Id)"
        Wait-Tick ($script:measurement.startTicks + [long]($clockFrequency * 0.5))
        & $Interactions
        if (!$generator.WaitForExit(($Seconds + 24) * 1000)) { throw "Generator did not finish $Name." }
        if ($generator.ExitCode -ne 0) { throw "Generator failed in $Name; see $Name-generator.stderr.log." }
        $result = Get-Content -LiteralPath (Join-Path $folder 'summary.json') -Raw | ConvertFrom-Json
        $workloads.Add($result)
        Write-Host "  $($result.started)/$($result.planned) started; $($result.validated) validated; $($result.clientErrors) client errors; $($result.originArrivals) origin arrivals."
        if ($process.HasExited) { throw "WinUI exited during $Name with code $($process.ExitCode)." }
    } finally {
        $script:measurement = $null
        [IO.File]::WriteAllText($sampleStop, '')
        if (!$sampler.WaitForExit(4000) -or $sampler.ExitCode -ne 0) { Write-Warning "Process sampler did not complete; see $Name-sampler.stderr.log." }
    }
    Save-ResourceSummary $folder $scenarioWindow
    $expectExactRetention = $Name -in @('A-100', 'B-500')
    try {
        $drained = Wait-Observed 'idle capture and expected retained request count after load' {
            $counts = Get-WorkspaceCounts
            if ($counts -and $counts.active -eq 0 -and (!$expectExactRetention -or $counts.retained -eq $result.started)) { $counts }
        }
        $result | Add-Member -NotePropertyName 'uiAfterDrain' -NotePropertyValue $drained
    } catch {
        $result | Add-Member -NotePropertyName 'uiAfterDrain' -NotePropertyValue (Get-WorkspaceCounts)
        $result | Add-Member -NotePropertyName 'uiAfterDrainIssue' -NotePropertyValue $_.Exception.Message
    }
}

function Prove-ManualListener {
    Invoke-Name 'Start proxy'
    Wait-Observed 'listener running' { Find-Name 'Stop proxy' } | Out-Null
    Wait-Observed "manual loopback listener on $ProxyPort" {
        $status = Find-Id 'WorkspaceStatus'
        $status -and $status.Current.Name -like "*127.0.0.1:$ProxyPort*Manual proxy*"
    } | Out-Null
}

function Stop-Listener {
    Invoke-Name 'Stop proxy'
    Wait-Observed 'listener stopped' { Find-Name 'Start proxy' } | Out-Null
}

function Invoke-CycleProbe([string]$Scenario, [int]$Sequence) {
    $path = "/measure/$Scenario/$Sequence"
    $expected = '{"path":"' + $path + '","kind":"proxyguy-local-benchmark"}'
    $received = & curl.exe --fail --silent --show-error --max-time 8 --noproxy sentinel.invalid --proxy "http://127.0.0.1:$ProxyPort" "$($originInfo.Urls[0])$path"
    if ($LASTEXITCODE -ne 0 -or ($received -join "`n") -cne $expected) { throw "Lifecycle transport/body failed for $path." }
    return $path
}

try {
    $originPath = Join-Path $out 'origin.json'
    $originProcess = Start-Logged $dotnet @($harness, 'origin', $out) 'origin'
    $originInfo = Wait-Observed 'controlled loopback origin' {
        if ($originProcess.HasExited) { throw 'Origin exited early; see origin.stderr.log.' }
        if (Test-Path -LiteralPath $originPath) { Get-Content -LiteralPath $originPath -Raw | ConvertFrom-Json }
    }
    $summary.origin = $originInfo
    $launch = New-Object System.Diagnostics.ProcessStartInfo($App)
    $launch.WorkingDirectory = Split-Path -Parent $App
    $launch.UseShellExecute = $false
    $launch.EnvironmentVariables['PROXYGUY_VALIDATION_DIR'] = $profileDirectory
    $launch.EnvironmentVariables['PROXYGUY_METRICS_PATH'] = $metrics
    $process = [System.Diagnostics.Process]::Start($launch)
    $summary.appPid = $process.Id
    $handle = Wait-Observed 'real WinUI window' {
        $process.Refresh()
        if ($process.HasExited) { throw "App exited early ($($process.ExitCode))." }
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) { $process.MainWindowHandle }
    } 30000
    $script:window = $a::FromHandle($handle)
    $script:workspaceHandle = $handle
    $bounds = $script:window.Current.BoundingRectangle
    $summary.window = @{ x = $bounds.X; y = $bounds.Y; width = $bounds.Width; height = $bounds.Height }
    if ($DotnetCountersPath) {
        $counters = Start-Logged $DotnetCountersPath @('collect', '--process-id', "$($process.Id)", '--refresh-interval', '1', '--format', 'csv', `
            '--counters', 'System.Runtime[gc-heap-size,alloc-rate,gen-0-gc-count,gen-1-gc-count,gen-2-gc-count]', '--output', (Join-Path $out 'runtime-counters.csv')) 'external-counters'
        $summary.externalCounters = 'launched; no samples confirmed yet'
    }
    Wait-Observed 'Start proxy button enabled' { (Find-Name 'Start proxy').Current.IsEnabled } 15000 | Out-Null
    Prove-ManualListener
    if ($Scenario -in @('All','A')) {
        $preflightPath = Invoke-CycleProbe 'preflight' 0
        Wait-Observed 'preflight request rendered in WinUI' { Find-Name $preflightPath } | Out-Null
        Clear-Traffic
    }
    $authorities = @($originInfo.Urls | ForEach-Object { ([Uri]$_).Authority })

    if ($Scenario -in @('All','A')) {
        Invoke-Scenario 'A-100' 100 $(if ($Smoke) { 8 } else { 60 }) {
            Invoke-Measured 'rapid-filter' { Measure-Filters }
            Invoke-Measured 'domain-first' { Measure-Domain $authorities[0] }
            Invoke-Measured 'domain-second' { Measure-Domain $authorities[1] }
            Invoke-Measured 'domain-all' {
                Invoke-Name 'All'; Wait-Observed 'All authorities selected' { Find-Name 'All authorities' } | Out-Null
            }
            Invoke-Measured 'json-request-selection-burst' { Measure-Selection }
            Invoke-Measured 'scroll-large-increment' { Measure-Scroll }
            Invoke-Measured 'theme-dark' { Set-BenchTheme 'Dark' }
            if (!$Smoke -and !$SkipExport) {
                Wait-Tick ($script:measurement.startTicks + [long]($clockFrequency * 30))
                Invoke-Measured 'session-har-export' { Measure-Export }
            }
            Invoke-Measured 'theme-light' { Set-BenchTheme 'Light' }
        }
    }
    if ($Scenario -in @('All','B')) {
        if ($Scenario -eq 'All') { Clear-Traffic }
        Invoke-Scenario 'B-500' 500 $(if ($Smoke) { 8 } else { 30 }) {
            foreach ($fraction in 0.1, 0.3, 0.5, 0.7) {
                Wait-Tick ($script:measurement.startTicks + [long]($fraction * ($script:measurement.endTicks - $script:measurement.startTicks)))
                Invoke-Measured 'rapid-filter' { Measure-Filters }
                Invoke-Measured 'json-request-selection-burst' { Measure-Selection }
                Invoke-Measured 'scroll-large-increment' { Measure-Scroll }
            }
        }
    }
    if ($Scenario -in @('All','C')) {
        if ($Scenario -eq 'All') { Clear-Traffic }
        Invoke-Scenario 'C-1000' 1000 $(if ($Smoke) { 4 } else { 10 }) {
            Wait-Tick ($script:measurement.startTicks + [long](0.7 * ($script:measurement.endTicks - $script:measurement.startTicks)))
            Invoke-Measured 'clear-and-repopulate' { Measure-Clear }
        }
    }

    if ($ScrollAtCapacity) {
        if ($workloads.Count -gt 0) { Clear-Traffic }
        Invoke-Scenario 'prefill-50k' 500 110 { }
        $retention = Wait-Observed 'actual 50,000 retained rows' { Get-RetentionLabel 50000 } 15000
        $summary.retentionBeforeScroll = $retention
        Invoke-Scenario 'scroll-50k' 100 $(if ($Smoke) { 8 } else { 20 }) {
            foreach ($fraction in 0.15, 0.4, 0.65, 0.8) {
                Wait-Tick ($script:measurement.startTicks + [long]($fraction * ($script:measurement.endTicks - $script:measurement.startTicks)))
                Invoke-Measured '50k-scroll' {
                    $count = Get-RetentionLabel 50000
                    if (!$count) { throw 'The UI did not report 50,000 retained requests.' }
                    @{ retained = $count; scroll = (Measure-Scroll) }
                }
            }
        }
    }

    if ($FilterAt100k) {
        if ($workloads.Count -gt 0) { Clear-Traffic }
        Invoke-Scenario 'prefill-100k' 500 210 { }
        $summary.retentionBeforeFilter = Wait-Observed 'actual 100,000 retained rows' { Get-RetentionLabel 100000 } 15000
        Invoke-Scenario 'filter-100k' 100 $(if ($Smoke) { 8 } else { 30 }) {
            foreach ($fraction in 0.05, 0.25, 0.45, 0.65, 0.8) {
                Wait-Tick ($script:measurement.startTicks + [long]($fraction * ($script:measurement.endTicks - $script:measurement.startTicks)))
                Invoke-Measured '100k-filter' {
                    $count = Get-RetentionLabel 100000
                    if (!$count) { throw 'The UI did not report 100,000 retained requests.' }
                    @{ retained = $count; filter = (Measure-Filters) }
                }
            }
        }
    }

    if ($SustainedMinutes -gt 0) {
        if ($workloads.Count -gt 0) { Clear-Traffic }
        Invoke-Scenario 'sustained' 100 ($SustainedMinutes * 60) {
            for ($minute = 0; $minute -lt $SustainedMinutes; $minute++) {
                Wait-Tick ($script:measurement.startTicks + $clockFrequency * (5 + 60 * $minute))
                Invoke-Measured 'sustained-scroll' { Measure-Scroll }
                Invoke-Measured 'sustained-selection' { Measure-Selection }
            }
        }
    }

    if ($Cycles -gt 0) {
        if ($workloads.Count -gt 0) { Clear-Traffic }
        Stop-Listener
        for ($cycle = 1; $cycle -le $Cycles; $cycle++) {
            $tag = "cycle-$cycle"
            $cycleStart = $clock::GetTimestamp()
            Prove-ManualListener
            $before = Invoke-CycleProbe $tag 0
            Wait-Observed 'pre-pause row' { Find-Name $before } | Out-Null
            Invoke-Name 'Pause recording'
            Wait-Observed 'recording paused' { Find-Name 'Resume recording' } | Out-Null
            $during = Invoke-CycleProbe $tag 1
            Invoke-Name 'Resume recording'
            Wait-Observed 'recording resumed' { Find-Name 'Pause recording' } | Out-Null
            $after = Invoke-CycleProbe $tag 2
            Wait-Observed 'post-resume row' { Find-Name $after } | Out-Null
            $rows = Wait-Observed 'two completed, retained requests in the cycle' {
                $counts = Get-WorkspaceCounts
                if ($counts -and $counts.retained -eq 2 -and $counts.active -eq 0) { $counts }
            }
            if (Find-Name $during) { throw "Request $during was recorded during pause." }
            Clear-Traffic
            Wait-Observed 'cycle rows cleared' { !(Find-Name $before) -and !(Find-Name $after) } | Out-Null
            Stop-Listener
            $summary.cyclesVerified = $cycle
            $row = @{ cycle = $cycle; startTicks = $cycleStart; endTicks = $clock::GetTimestamp(); frequency = $clockFrequency; beforeClear = $rows }
            [IO.File]::AppendAllText((Join-Path $out 'cycles.jsonl'), (($row | ConvertTo-Json -Compress) + "`r`n"), $utf8)
        }
    }

    if (Test-Path -LiteralPath (Join-Path $out 'during-capture.har')) {
        $har = Get-Content -Raw -LiteralPath (Join-Path $out 'during-capture.har') | ConvertFrom-Json
        $summary.exportEntries = @($har.log.entries).Count
    }
    $failures = @($workloads | Where-Object {
        $_.unsent -ne 0 -or $_.clientErrors -ne 0 -or $_.originArrivals -ne $_.started -or
        (-not $_.uiAfterDrain -or $_.uiAfterDrain.active -ne 0) -or
        ($_.scenario -in @('A-100', 'B-500') -and $_.uiAfterDrain.retained -ne $_.started)
    })
    if ($failures.Count) { throw "Load was incomplete or inconsistent in: $($failures.scenario -join ', '). See exact summaries at $out." }
    $unverifiedActions = @($actionStates.Keys | Where-Object { $_ -ne 'observed' })
    if ($unverifiedActions.Count) { throw "UI interactions unverified ($($unverifiedActions -join ', ')); see $uiLog." }
} catch {
    $summary.error = $_.Exception.Message
    throw
} finally {
    if ($process -and !$process.HasExited) {
        $null = $process.CloseMainWindow()
        if (!$process.WaitForExit(15000)) { $process.Kill(); $summary.appExit = 'forced' }
        else { $summary.appExit = $process.ExitCode }
    } elseif ($process) { $summary.appExit = $process.ExitCode }
    if ($counters) {
        if (!$counters.WaitForExit(10000)) { $counters.Kill(); $summary.externalCounters = 'forced stop; collector may not have flushed' }
        elseif ($counters.ExitCode -eq 0 -and (Test-Path -LiteralPath (Join-Path $out 'runtime-counters.csv'))) {
            $summary.externalCounters = 'runtime-counters.csv; verify sample timestamps and counter names'
        } else { $summary.externalCounters = "collector exited $($counters.ExitCode); see external-counters logs" }
    }
    foreach ($child in $children) { if (!$child.HasExited) { $child.Kill() }; $child.Dispose() }
    $cache = Join-Path $profileDirectory 'cache\proxyguy-body-sessions'
    if (Test-Path -LiteralPath $cache) {
        $summary.bodyCacheFilesAfterExit = @(Get-ChildItem -LiteralPath $cache -File -Force -Recurse).Count
    }
    if (Test-Path -LiteralPath $metrics) { $summary.inAppMetrics = 'app-metrics.jsonl' }
    $summary.utcFinished = [DateTime]::UtcNow.ToString('o')
    $summary | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $out 'run.json') -Encoding UTF8
    Write-Host "Measurement artifacts: $out"
}

# Run from Windows PowerShell on an interactive, unlocked Windows desktop.
# This script only launches an isolated build made with -p:ProxyGuyValidation=true.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$App,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [ValidateRange(1, 65535)][int]$ProxyPort = 19090,
    [ValidateSet('All','A','B','C','None')][string]$Scenario = 'All',
    [switch]$Smoke,
    [switch]$ProveLab,
    [switch]$ProveHar,
    [switch]$ScrollAtCapacity,
    [switch]$VerifyScrollAnchor,
    [switch]$FilterAt100k,
    [switch]$SkipExport,
    [ValidateRange(0, 1440)][int]$SustainedMinutes = 0,
    [ValidateSet('50000','100000')][int]$RetentionLimit,
    [ValidateRange(0, 1000)][int]$Cycles = 0,
    [string]$DotnetCountersPath
)
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or $PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::UserInteractive) {
    throw 'UI Automation requires Windows PowerShell 5.1 and an interactive Windows desktop.'
}
if (($ProveLab -or $ProveHar) -and ($SustainedMinutes -gt 0 -or $ScrollAtCapacity -or $FilterAt100k -or $Cycles -gt 0 -or
        ($PSBoundParameters.ContainsKey('Scenario') -and $Scenario -ne 'None') -or ($ProveLab -and $ProveHar))) {
    throw '-ProveLab and -ProveHar are separate standalone checks.'
}
if ($ProveHar -and $SkipExport) { throw '-ProveHar requires the native picker.' }
if ($ProveLab -or $ProveHar -or ($SustainedMinutes -gt 0 -and !$PSBoundParameters.ContainsKey('Scenario'))) { $Scenario = 'None' }
if (!$Smoke -and $SustainedMinutes -gt 0 -and $SustainedMinutes -lt 30) {
    throw 'Use at least 30 sustained minutes outside smoke mode.'
}
if ($ScrollAtCapacity -and $FilterAt100k) {
    throw 'Run the 50,000-row scroll and 100,000-row filter in separate runs so each has its own retention policy.'
}
if ($VerifyScrollAnchor -and !$ScrollAtCapacity) { throw '-VerifyScrollAnchor requires -ScrollAtCapacity.' }
$capacityModeLimit = if ($ScrollAtCapacity) { 50000 } elseif ($FilterAt100k) { 100000 }
if ($RetentionLimit -and $capacityModeLimit -and $RetentionLimit -ne $capacityModeLimit) {
    throw 'RetentionLimit must match the selected scroll or filter capacity.'
}
$retentionLimit = if ($RetentionLimit) { $RetentionLimit } elseif ($capacityModeLimit) { $capacityModeLimit } else { 50000 }
if ($Scenario -eq 'None' -and !$ProveLab -and !$ProveHar -and !$SustainedMinutes -and !$Cycles -and !$capacityModeLimit) {
    throw '-Scenario None requires another workload, -ProveLab, -ProveHar or -Cycles.'
}
$App = (Resolve-Path -LiteralPath $App).Path
$marker = Join-Path (Split-Path -Parent $App) 'ProxyGuy.Validation'
if (![IO.File]::Exists($marker) -or [IO.File]::ReadAllText($marker).Trim() -ne 'local-only-v1') {
    throw 'Refusing to launch: build a separate output with -p:ProxyGuyValidation=true (ProxyGuy.Validation marker required).'
}
if (Test-Path -LiteralPath $OutputDirectory) { throw 'OutputDirectory must not already exist.' }
$out = (New-Item -ItemType Directory -Path ($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory))).FullName
$profileDirectory = [IO.Directory]::CreateDirectory((Join-Path $out 'profile')).FullName
$utf8 = New-Object System.Text.UTF8Encoding($false)
$settingsJson = @{ Version = 1; Workspace = @{ Port = $ProxyPort; RetentionLimit = $retentionLimit; TakeOverSystemProxy = $false; Theme = 'Light' } } |
    ConvertTo-Json -Depth 5
[IO.File]::WriteAllText((Join-Path $profileDirectory 'settings.json'), $settingsJson, $utf8)
$metrics = Join-Path $out 'app-metrics.jsonl'
$uiLog = Join-Path $out 'ui-actions.jsonl'
$lifecycleLog = Join-Path $out 'app-lifecycle.jsonl'
$harnessJournal = Join-Path $out 'harness-journal.jsonl'
$runId = [Guid]::NewGuid().ToString('D')
$abortName = "Local\ProxyGuy.WindowsMeasure.Abort.$runId"
$labRequested = [bool]$ProveLab -or $SustainedMinutes -gt 0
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
$children = New-Object 'System.Collections.Generic.List[object]'
$identities = [ordered]@{}
$cleanupErrors = New-Object 'System.Collections.Generic.List[string]'
$workloads = New-Object 'System.Collections.Generic.List[object]'
$actionStates = @{}
$script:window = $null
$script:measurement = $null
$process = $null
$counters = $null
$originProcess = $null
$watchdog = $null
$lease = $null
$leaseHeld = $false
$abort = $null
$script:abortRecorded = $false
$workloadsVerified = $false
$summary = [ordered]@{
    runId = $runId; status = 'invalid'; utcStarted = [DateTime]::UtcNow.ToString('o'); appExe = $App
    proxyPort = $ProxyPort; smoke = [bool]$Smoke; proveLab = [bool]$ProveLab
    os = [Environment]::OSVersion.VersionString; machine = $env:COMPUTERNAME; logicalProcessors = [Environment]::ProcessorCount
    processor = $env:PROCESSOR_IDENTIFIER; powershell = $PSVersionTable.PSVersion.ToString(); qpcFrequency = $clockFrequency
    timeZone = [TimeZoneInfo]::Local.Id; utcOffset = [DateTimeOffset]::Now.Offset.ToString()
    scrollAtCapacity = [bool]$ScrollAtCapacity; filterAt100k = [bool]$FilterAt100k; retainedLimit = $retentionLimit
    verifyScrollAnchor = [bool]$VerifyScrollAnchor
    sustainedMinutes = $SustainedMinutes; labVerificationRequested = $labRequested
    exportRequested = $ProveHar -or (!$Smoke -and !$SkipExport -and ($Scenario -in @('All','A') -or ($SustainedMinutes -gt 0 -and $retentionLimit -eq 100000)))
    cyclesRequested = $Cycles; cyclesVerified = 0; externalCounters = 'not installed'; inAppMetrics = 'not observed'
    frameTimes = 'not measured by this harness'; workloads = $workloads; actionStates = $actionStates
    processIdentities = $identities; harnessJournal = 'harness-journal.jsonl'; watchdogJournal = 'watchdog.jsonl'
    cleanupErrors = $cleanupErrors
}

function Write-Harness([string]$Event, $Detail) {
    $record = [ordered]@{
        event = $Event; runId = $runId; utc = [DateTime]::UtcNow.ToString('o'); ticks = $clock::GetTimestamp()
        scenario = if ($script:measurement) { $script:measurement.scenario }; detail = $Detail
    }
    [IO.File]::AppendAllText($harnessJournal, (($record | ConvertTo-Json -Compress -Depth 8) + "`r`n"), $utf8)
}

function Get-ProcessIdentity([Diagnostics.Process]$Child) {
    $null = $Child.Handle # Pin the original process handle before recording identity or using it for cleanup.
    $start = $Child.StartTime.ToUniversalTime()
    [ordered]@{ pid = $Child.Id; processStartUtc = $start.ToString('o'); startUtcTicks = $start.Ticks; sessionId = $Child.SessionId }
}

function Format-Identity($Identity) { '{0}:{1}' -f $Identity.pid, $Identity.startUtcTicks }

function Add-OwnedProcess([string]$Role, [Diagnostics.Process]$Child) {
    $entry = [pscustomobject]@{ role = $Role; process = $Child; identity = $null; exitRecorded = $false; forceKilled = $false }
    $children.Add($entry)
    $entry.identity = Get-ProcessIdentity $Child
    $identities[$Role] = $entry.identity
    Write-Harness 'ProcessStarted' @{ role = $Role; identity = $entry.identity }
}

function Record-OwnedExit($Entry) {
    if ($Entry.exitRecorded -or !$Entry.process.HasExited) { return }
    Write-Harness 'ProcessExitObserved' @{
        role = $Entry.role; identity = $Entry.identity; exitCode = $Entry.process.ExitCode
        exitUtc = $Entry.process.ExitTime.ToUniversalTime().ToString('o')
    }
    $Entry.exitRecorded = $true
}

function Signal-RunAbort([string]$Reason) {
    if ($abort) { $null = $abort.Set() }
    if (!$script:abortRecorded) {
        $script:abortRecorded = $true
        Write-Harness 'RunAborted' @{ reason = $Reason }
    }
}

function Assert-RunActive {
    if ($process -and $process.HasExited) {
        $reason = "Original app PID $($process.Id) exited unexpectedly (code $($process.ExitCode))."
    } elseif ($originProcess -and $originProcess.HasExited) {
        $reason = "Origin PID $($originProcess.Id) exited unexpectedly (code $($originProcess.ExitCode))."
    } elseif ($watchdog -and ($watchdog.HasExited -or $abort.WaitOne(0))) {
        $reason = 'Watchdog stopped or signaled abort; see watchdog.jsonl and watchdog.stderr.log.'
    } else { return }
    Signal-RunAbort $reason
    throw $reason
}

function Stop-Owned($Entry, [int]$GraceMilliseconds, [string]$Reason) {
    $child = $Entry.process
    if (!$child.HasExited -and !$child.WaitForExit($GraceMilliseconds)) {
        # Only kill a directly launched, retained process; never enumerate or kill by PID/name/tree.
        try { Write-Harness 'RunnerKillRequested' @{ role = $Entry.role; identity = $Entry.identity; reason = $Reason } }
        finally {
            try { $child.Kill(); $Entry.forceKilled = $true }
            catch [InvalidOperationException], [ComponentModel.Win32Exception] { if (!$child.HasExited) { throw } }
            $child.WaitForExit()
        }
        Write-Harness 'RunnerKillFinished' @{ role = $Entry.role; identity = $Entry.identity }
    }
    Record-OwnedExit $Entry
}

function Watch-Cleanup([scriptblock]$Action) {
    try { & $Action }
    catch {
        $cleanupErrors.Add($_.Exception.Message)
        Write-Warning $_.Exception.Message
    }
}
function Start-Logged([string]$Executable, [string[]]$Arguments, [string]$LogName) {
    $quoted = ($Arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $child = Start-Process -FilePath $Executable -ArgumentList $quoted -WorkingDirectory $out -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $out "$LogName.stdout.log") -RedirectStandardError (Join-Path $out "$LogName.stderr.log")
    Add-OwnedProcess $LogName $child
    return $child
}

function Wait-Observed([string]$Description, [scriptblock]$Probe, [int]$Milliseconds = 4000) {
    $deadline = $clock::GetTimestamp() + [long]($clockFrequency * $Milliseconds / 1000)
    if ($script:measurement) { $deadline = [Math]::Min($deadline, [long]$script:measurement.endTicks) }
    do {
        Assert-RunActive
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
        Assert-RunActive
        Start-Sleep -Milliseconds ([Math]::Max(1, [int][Math]::Min(70, ($remaining * 1000d / $clockFrequency))))
    }
    Assert-RunActive
}

function Invoke-Measured([string]$Name, [scriptblock]$Action) {
    Assert-RunActive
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
        runId = $runId; scenario = $script:measurement.scenario; action = $Name; utc = $utc; endUtc = [DateTime]::UtcNow.ToString('o')
        startTicks = $start; endTicks = $end
        frequency = $clockFrequency; durationMs = ($end - $start) * 1000d / $clockFrequency; state = $state; detail = $detail
    }
    $actionStates[$state] = 1 + $actionStates[$state]
    [IO.File]::AppendAllText($uiLog, (($record | ConvertTo-Json -Compress -Depth 5) + "`r`n"), $utf8)
    Assert-RunActive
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

function Get-TrafficScroll($row) {
    $pattern = $null
    while ($row) {
        if ($row.TryGetCurrentPattern($scroll, [ref]$pattern) -and $pattern.Current.VerticallyScrollable) { break }
        $row = $raw.GetParent($row)
    }
    if (!$row) { throw 'The request table does not expose a vertically scrollable UIA ScrollPattern.' }
    return $pattern
}

function Measure-Scroll {
    $row = Wait-Observed 'realized request row' { Get-MeasuredRows | Select-Object -First 1 }
    $beforePath = $row.Current.Name
    $pattern = Get-TrafficScroll $row
    $before = $pattern.Current.VerticalScrollPercent
    $amount = if ($before -gt 90) { [System.Windows.Automation.ScrollAmount]::LargeDecrement } else { [System.Windows.Automation.ScrollAmount]::LargeIncrement }
    $pattern.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount, $amount)
    $after = Wait-Observed 'vertical position and first realized row changed' {
        $current = Get-MeasuredRows | Select-Object -First 1
        if (!$current) { return }
        $position = $pattern.Current.VerticalScrollPercent
        $path = $current.Current.Name
        if ($position -ne $before -and $path -cne $beforePath) { @{ percent = $position; path = $path } }
    }
    return @{ before = $before; after = $after.percent; beforePath = $beforePath; afterPath = $after.path }
}

function Measure-Anchor([double]$Percent) {
    $row = Wait-Observed 'realized request row before anchor check' { Get-MeasuredRows | Select-Object -First 1 }
    $previous = $row.Current.Name
    $pattern = Get-TrafficScroll $row
    $pattern.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, $Percent)
    $row = Wait-Observed 'scrollbar seek changed position and first row' {
        if ([Math]::Abs($pattern.Current.VerticalScrollPercent - $Percent) -gt 2) { return }
        $row = Get-MeasuredRows | Select-Object -First 1
        if ($row -and $row.Current.Name -ne $previous) { $row }
    }
    $path = $row.Current.Name
    $top = $row.Current.BoundingRectangle.Top
    $evicted = (Get-WorkspaceCounts).evicted
    $after = Wait-Observed '50 new evictions with the same first visible row and position' {
        $counts = Get-WorkspaceCounts
        if (!$counts -or $counts.evicted -lt ($evicted + 50)) { return }
        $first = Get-MeasuredRows | Select-Object -First 1
        if ($first -and $first.Current.Name -ceq $path -and [Math]::Abs($first.Current.BoundingRectangle.Top - $top) -le 3) {
            return $counts
        }
    }
    return @{ retained = $after.retained; path = $path; top = $top; evictionsDuringHold = $after.evicted - $evicted }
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

function Get-OwnedWindows {
    $windows = $a::RootElement.FindAll($scope::Children, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($candidate in $windows) {
        $handle = [IntPtr]$candidate.Current.NativeWindowHandle
        if ($handle -eq [IntPtr]::Zero) { continue }
        $owned = $candidate.Current.ProcessId -eq $process.Id
        while (!$owned -and ($handle = [ProxyGuyMeasureWindows]::GetWindow($handle, 4)) -ne [IntPtr]::Zero) {
            $owned = $handle -eq $script:workspaceHandle
        }
        if ($owned) { $candidate }
    }
}

function Find-OwnedSaveDialog {
    foreach ($candidate in Get-OwnedWindows) {
        if ((Get-SaveFileName $candidate) -and (Find-DialogButton $candidate $true)) { return $candidate }
    }
}

function Get-SaveFileName($Dialog) {
    $field = $null
    foreach ($id in 'FileNameControlHost', '1148', '1001') {
        $field = Find-By $Dialog ($a::AutomationIdProperty) $id
        if ($field) { break }
    }
    if (!$field) {
        foreach ($label in 'File name:', 'File name', 'Nombre de archivo:', 'Nombre de archivo') {
            $field = Find-By $Dialog ($a::NameProperty) $label
            if ($field) { break }
        }
    }
    if (!$field) { return }
    $pattern = $null
    if ($field.TryGetCurrentPattern($value, [ref]$pattern)) { return $field }
    $edit = [System.Windows.Automation.PropertyCondition]::new($a::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
    return $field.FindFirst($scope::Descendants, $edit)
}

function Measure-Export([string]$FileName = 'during-capture.har') {
    $path = Join-Path $out $FileName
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
    } catch {
        $failure = $_.Exception.Message
        $pickerReady = [bool](Find-Name 'Choose where to save the HAR file.')
        $owned = @(Get-OwnedWindows | ForEach-Object {
            "$($_.Current.Name) [$($_.Current.ClassName)]; fileName=$([bool](Get-SaveFileName $_)); save=$([bool](Find-DialogButton $_ $true))"
        })
        throw "$failure; prepared=$pickerReady; owned windows: $($owned -join ' | ')"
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
    $evicted = if ($caption -match '([0-9][0-9., ]*) evicted') { [int]($Matches[1] -replace '[^0-9]') } else { 0 }
    if ($caption -match '^(.+?) visible / (.+?) retained .*? ([0-9][0-9., ]*) active') {
        return @{
            visible = [int]($Matches[1] -replace '[^0-9]')
            retained = [int]($Matches[2] -replace '[^0-9]')
            active = [int]($Matches[3] -replace '[^0-9]')
            evicted = $evicted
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

function Save-ResourceSummary([string]$Folder, $Window, [bool]$RequireComplete) {
    $csv = Join-Path $Folder 'processes.csv'
    if (!(Test-Path -LiteralPath $csv)) {
        if ($RequireComplete) { throw "Missing process samples for $($Window.scenario)." }
        return
    }
    $inWindow = Import-Csv -LiteralPath $csv | Where-Object { [long]$_.ticks -ge $Window.startTicks -and [long]$_.ticks -lt $Window.endTicks }
    $roles = [ordered]@{}
    foreach ($role in ($inWindow | Group-Object role)) {
        $cpu = foreach ($row in $role.Group) {
            if ($row.cpuIntervalStartTicks -and [long]$row.cpuIntervalStartTicks -ge $Window.startTicks) {
                [double]::Parse($row.cpuPercentOfOneCore, [Globalization.CultureInfo]::InvariantCulture)
            }
        }
        $roles[$role.Name] = @{
            pid = [int]$role.Group[0].pid; processStartUtc = $role.Group[0].processStartUtc
            firstTicks = [long]$role.Group[0].ticks; lastTicks = [long]$role.Group[-1].ticks
            cpuPercentOfOneCore = Get-Percentiles $cpu
            workingSetBytes = Get-Percentiles @($role.Group | ForEach-Object { [double]$_.workingSetBytes })
            privateBytes = Get-Percentiles @($role.Group | ForEach-Object { [double]$_.privateBytes })
        }
    }
    [IO.File]::WriteAllText((Join-Path $Folder 'resources.json'), ($roles | ConvertTo-Json -Depth 6), $utf8)
    if ($RequireComplete) {
        foreach ($role in 'app', 'origin', 'generator', 'uia', 'watchdog', 'sampler') {
            if (!$roles.Contains($role)) { throw "Missing in-window process samples for $role in $($Window.scenario)." }
        }
    }
}

function Invoke-Scenario([string]$Name, [int]$Rate, [int]$Seconds, [scriptblock]$Interactions) {
    Assert-RunActive
    $folder = [IO.Directory]::CreateDirectory((Join-Path $out $Name)).FullName
    $generatorRole = "$Name-generator"
    $samplerRole = "$Name-sampler"
    $sampleStop = Join-Path $folder 'sample-stop'
    $resultFile = Join-Path $folder 'summary.json'
    $generator = $null; $sampler = $null; $scenarioWindow = $null; $result = $null
    try {
        $generator = Start-Logged $dotnet @($harness, 'load', $folder, $originPath, "$ProxyPort", $Name, "$Rate", "$Seconds", `
            $runId, $abortName, (Format-Identity $identities.app), (Format-Identity $identities.runner)) $generatorRole
        $windowFile = Join-Path $folder 'window.json'
        $script:measurement = Wait-Observed 'generator clock window' {
            if ($generator.HasExited) { throw "Generator exited with $($generator.ExitCode); see $generatorRole.stderr.log." }
            if (Test-Path -LiteralPath $windowFile) { Get-Content -LiteralPath $windowFile -Raw | ConvertFrom-Json }
        }
        $scenarioWindow = $script:measurement
        if ($scenarioWindow.frequency -ne $clockFrequency -or $scenarioWindow.runId -cne $runId -or
            $scenarioWindow.pid -ne $generator.Id -or $scenarioWindow.appPid -ne $process.Id -or
            (Convert-UtcTicks $scenarioWindow.processStartUtc) -ne $identities[$generatorRole].startUtcTicks -or
            (Convert-UtcTicks $scenarioWindow.appProcessStartUtc) -ne $identities.app.startUtcTicks -or
            $scenarioWindow.originPid -ne $originProcess.Id) {
            throw "Generator window clock or identity mismatch in $Name."
        }
        $rolePids = @("app:$(Format-Identity $identities.app)", "origin:$(Format-Identity $identities.origin)",
            "generator:$(Format-Identity $identities[$generatorRole])", "uia:$(Format-Identity $identities.runner)",
            "watchdog:$(Format-Identity $identities.watchdog)", 'sampler:self')
        if ($counters -and !$counters.HasExited) { $rolePids += "external-counters:$(Format-Identity $identities['external-counters'])" }
        $sampler = Start-Logged $dotnet (@($harness, 'sample', (Join-Path $folder 'processes.csv'), $sampleStop) + $rolePids) $samplerRole
        Write-Harness 'ScenarioStarted' @{ scenario = $Name; rate = $Rate; seconds = $Seconds; window = $scenarioWindow }
        Write-Host "$Name`: $Rate req/s for ${Seconds}s, generator PID $($generator.Id)"
        Wait-Tick ($scenarioWindow.startTicks + [long]($clockFrequency * 0.5))
        & $Interactions
        $drainDeadline = $scenarioWindow.endTicks + $clockFrequency * 24
        while (!$generator.WaitForExit(100)) {
            Assert-RunActive
            if ($clock::GetTimestamp() -gt $drainDeadline) { throw "Generator did not finish $Name." }
        }
        Assert-RunActive
        if ($generator.ExitCode -ne 0) { throw "Generator failed in $Name; see $generatorRole.stderr.log." }
    } catch {
        Signal-RunAbort $_.Exception.Message
        throw
    } finally {
        $script:measurement = $null
        if ($generator) {
            Watch-Cleanup { Stop-Owned ($children | Where-Object role -eq $generatorRole) 15000 'give generator time to preserve partial raw data' }
        }
        [IO.File]::WriteAllText($sampleStop, '')
        if ($sampler) {
            Watch-Cleanup {
                Stop-Owned ($children | Where-Object role -eq $samplerRole) 4000 'process sampler stop timeout'
                if ($sampler.ExitCode -ne 0) { throw "Sampler failed in $Name; see $samplerRole.stderr.log." }
            }
        }
        if (Test-Path -LiteralPath $resultFile) {
            Watch-Cleanup {
                $partial = Get-Content -LiteralPath $resultFile -Raw | ConvertFrom-Json
                $workloads.Add($partial)
            }
            if ($workloads.Count -gt 0 -and $workloads[$workloads.Count - 1].scenario -eq $Name) {
                $result = $workloads[$workloads.Count - 1]
            }
        }
        if ($scenarioWindow) { Watch-Cleanup { Save-ResourceSummary $folder $scenarioWindow ([bool]($result -and $result.validWindow)) } }
    }
    if (!$result -or !$result.validWindow -or $result.runId -cne $runId -or $result.planned -ne ($Rate * $Seconds)) {
        throw "Missing or invalid generator summary for $Name."
    }
    Write-Host "  $($result.started)/$($result.planned) started; $($result.validated) validated; $($result.clientErrors) client errors; $($result.originArrivals) origin arrivals."
    $exactRetention = if ($Name -in @('A-100', 'B-500', 'lab-proof', 'lab-har', 'sustained')) { [Math]::Min([int]$result.started, $retentionLimit) }
    try {
        $drained = Wait-Observed 'idle capture and expected retained request count after load' {
            $counts = Get-WorkspaceCounts
            if ($counts -and $counts.active -eq 0 -and ($null -eq $exactRetention -or $counts.retained -eq $exactRetention)) { $counts }
        }
        $result | Add-Member -NotePropertyName 'uiAfterDrain' -NotePropertyValue $drained
    } catch {
        $result | Add-Member -NotePropertyName 'uiAfterDrainIssue' -NotePropertyValue $_.Exception.Message
        throw
    }
    Write-Harness 'ScenarioDrained' @{ scenario = $Name; started = $result.started; validated = $result.validated }
}

function Convert-UtcTicks([string]$Utc) {
    [DateTimeOffset]::Parse($Utc, [Globalization.CultureInfo]::InvariantCulture).UtcDateTime.Ticks
}

function Enter-PortMutex([Threading.Mutex]$Mutex, [string]$BusyMessage) {
    try { if (!$Mutex.WaitOne(0)) { throw $BusyMessage } }
    catch [Threading.AbandonedMutexException] { } # The previous owner died; this thread acquired the mutex.
}

function Assert-LabEvidence($Evidence) {
    if ($Evidence.runId -cne $runId -or $Evidence.appPid -ne $process.Id -or
        (Convert-UtcTicks $Evidence.appProcessStartUtc) -ne $identities.app.startUtcTicks -or
        $Evidence.port -ne $ProxyPort -or !$Evidence.listenerId) {
        throw 'Lab watchdog evidence does not identify this run, original app and listener.'
    }
}

function Invoke-LabWorkload {
    [IO.File]::WriteAllText((Join-Path $out 'watch-lab-arm'), '')
    $readyPath = Join-Path $out 'lab-watch-ready.json'
    $ready = Wait-Observed 'matching lab heartbeat and OS listener owner' {
        if (Test-Path -LiteralPath $readyPath) { Get-Content -LiteralPath $readyPath -Raw | ConvertFrom-Json }
    } 22000
    Assert-LabEvidence $ready
    $summary.labWatchReady = $ready
    $name = if ($ProveLab) { 'lab-proof' } else { 'sustained' }
    $seconds = if ($ProveLab) { 25 } else { $SustainedMinutes * 60 }
    $rounds = if ($ProveLab) { 1 } else { $SustainedMinutes }
    Invoke-Scenario $name 100 $seconds {
        for ($minute = 0; $minute -lt $rounds; $minute++) {
            Wait-Tick ($script:measurement.startTicks + $clockFrequency * (5 + 60 * $minute))
            Invoke-Measured 'sustained-domain' {
                try { Measure-Domain ($authorities[$minute % $authorities.Count]) }
                finally {
                    Invoke-Name 'All'
                    Wait-Observed 'All authorities selected' { Find-Name 'All authorities' } | Out-Null
                }
            }
            Invoke-Measured 'sustained-filter' { Measure-Filters }
            Invoke-Measured 'sustained-scroll' { Measure-Scroll }
            Invoke-Measured 'sustained-selection' { Measure-Selection }
            if (!$ProveLab -and !$Smoke -and !$SkipExport -and $retentionLimit -eq 100000 -and ($minute + 1) % 15 -eq 0) {
                Invoke-Measured 'sustained-session-har' { Measure-Export ("sustained-{0:0000}.har" -f ($minute + 1)) }
            }
        }
    }
    [IO.File]::WriteAllText((Join-Path $out 'watch-lab-complete'), '')
    $evidence = Wait-Observed 'complete lab watchdog evidence' {
        $file = Join-Path $out 'lab-watch.json'
        if (Test-Path -LiteralPath $file) { Get-Content -LiteralPath $file -Raw | ConvertFrom-Json }
    }
    Assert-LabEvidence $evidence
    $window = Get-Content -LiteralPath (Join-Path (Join-Path $out $name) 'window.json') -Raw | ConvertFrom-Json
    if ($evidence.listenerId -cne $ready.listenerId -or $evidence.firstCheckTicks -gt $window.startTicks -or
        $evidence.lastCheckTicks -lt $window.endTicks -or $evidence.heartbeatObservations -lt 2) {
        throw 'Lab heartbeat/listener evidence did not cover the complete original workload window.'
    }
    $summary.labVerification = $evidence
}

function Close-OwnedApp {
    $entry = $children | Where-Object role -eq 'app'
    $posted = $false; $requestedUtc = $null
    if (!$process.HasExited) {
        Write-Harness 'RunnerCloseRequested' @{ role = 'app'; identity = $entry.identity; reason = 'measurement cleanup' }
        $process.Refresh()
        $requestedUtc = [DateTime]::UtcNow
        if (!$process.HasExited) { $posted = $process.CloseMainWindow() }
        Write-Harness 'RunnerCloseResult' @{ role = 'app'; identity = $entry.identity; closePosted = $posted }
    }
    $grace = if ($posted) { 15000 } else { 0 }
    Stop-Owned $entry $grace 'app did not exit after the runner window close'
    $exitUtc = $process.ExitTime.ToUniversalTime()
    $summary.appExitCode = $process.ExitCode
    $summary.appExitUtc = $exitUtc.ToString('o')
    $summary.appExit = if ($entry.forceKilled) { 'forced' } else { $process.ExitCode }
    $summary.appExitKind = if ($entry.forceKilled) { 'runner-kill' } elseif ($posted -and $exitUtc -ge $requestedUtc) { 'runner-close' } else { 'unexpected' }
    if ($workloadsVerified -and ($summary.appExitKind -ne 'runner-close' -or $summary.appExitCode -ne 0)) {
        throw "Original app exit was $($summary.appExitKind) (code $($summary.appExitCode)); see $harnessJournal."
    }
}

function Finish-OwnedProcesses {
    # Drain traffic before allowing app/listener teardown. Watchdog remains active during drain.
    foreach ($entry in $children) {
        if ($entry.role -notin @('watchdog', 'app', 'origin', 'external-counters')) {
            Watch-Cleanup { Stop-Owned $entry 15000 'run stopped before child finished' }
        }
    }
    if ($watchdog) {
        Watch-Cleanup {
            if (!$process.HasExited -and !$originProcess.HasExited) {
                [IO.File]::WriteAllText((Join-Path $out 'watch-stop'), '')
            }
            Stop-Owned ($children | Where-Object role -eq 'watchdog') 4000 'watchdog did not exit'
            if ($workloadsVerified -and ($watchdog.ExitCode -ne 0 -or $abort.WaitOne(0))) {
                throw 'Watchdog failed before clean app shutdown; see watchdog.jsonl.'
            }
        }
    }
    if ($process) { Watch-Cleanup { Close-OwnedApp } }
    if ($counters) {
        Watch-Cleanup {
            $entry = $children | Where-Object role -eq 'external-counters'
            Stop-Owned $entry 10000 'counter collector did not stop after app exit'
            if ($entry.forceKilled) { $summary.externalCounters = 'forced stop; collector may not have flushed' }
            elseif ($counters.ExitCode -eq 0 -and (Test-Path -LiteralPath (Join-Path $out 'runtime-counters.csv'))) {
                $summary.externalCounters = 'runtime-counters.csv; verify sample timestamps and counter names'
            } else { $summary.externalCounters = "collector exited $($counters.ExitCode); see external-counters logs" }
        }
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
    Assert-RunActive
    $path = "/measure/$Scenario/$Sequence"
    $expected = '{"path":"' + $path + '","kind":"proxyguy-local-benchmark"}'
    $received = & curl.exe --fail --silent --show-error --max-time 8 --noproxy sentinel.invalid --proxy "http://127.0.0.1:$ProxyPort" "$($originInfo.Urls[0])$path"
    $curlExit = $LASTEXITCODE
    Assert-RunActive
    if ($curlExit -ne 0 -or ($received -join "`n") -cne $expected) { throw "Lifecycle transport/body failed for $path." }
    return $path
}

try {
    $identities.runner = Get-ProcessIdentity ([Diagnostics.Process]::GetCurrentProcess())
    Write-Harness 'RunStarted' @{ runner = $identities.runner; port = $ProxyPort; retention = $retentionLimit }
    $lease = [Threading.Mutex]::new($false, "Global\ProxyGuy.WindowsMeasure.Port.$ProxyPort")
    Enter-PortMutex $lease "Another measurement run still owns port $ProxyPort (even if its app has exited)."
    $leaseHeld = $true
    $loadFence = [Threading.Mutex]::new($false, "Global\ProxyGuy.WindowsMeasure.Load.$ProxyPort")
    try {
        Enter-PortMutex $loadFence "A prior load generator is still draining port $ProxyPort."
        $loadFence.ReleaseMutex()
    } finally { $loadFence.Dispose() }
    Write-Harness 'PortGuardAcquired' @{ port = $ProxyPort }
    if (Get-Process ProxyGuy -ErrorAction SilentlyContinue) { throw 'Close existing ProxyGuy instances before measuring.' }
    $systemLease = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ProxyGuy\system-proxy-lease.json'
    if (Test-Path -LiteralPath $systemLease) { throw 'An existing Windows proxy lease was found. The benchmark will not touch it.' }
    $bindProbe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $ProxyPort)
    try { $bindProbe.ExclusiveAddressUse = $true; $bindProbe.Start() }
    catch { throw "Proxy port $ProxyPort is unavailable before launch: $($_.Exception.Message)" }
    finally { $bindProbe.Stop() }
    $abort = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, $abortName)
    & $dotnet build (Join-Path $PSScriptRoot 'WindowsLoad\WindowsLoad.csproj') -c Release -o $harnessOutput *> (Join-Path $out 'harness-build.log')
    if ($LASTEXITCODE -ne 0) { throw "Benchmark harness build failed; see $out\harness-build.log." }
    $originPath = Join-Path $out 'origin.json'
    $originProcess = Start-Logged $dotnet @($harness, 'origin', $out) 'origin'
    $originInfo = Wait-Observed 'controlled loopback origin' {
        if ($originProcess.HasExited) { throw 'Origin exited early; see origin.stderr.log.' }
        if (Test-Path -LiteralPath $originPath) { Get-Content -LiteralPath $originPath -Raw | ConvertFrom-Json }
    }
    if ($originInfo.pid -ne $originProcess.Id -or (Convert-UtcTicks $originInfo.processStartUtc) -ne $identities.origin.startUtcTicks) {
        throw 'Origin identity did not match the process the runner launched.'
    }
    $summary.origin = $originInfo
    $launch = New-Object System.Diagnostics.ProcessStartInfo($App)
    $launch.WorkingDirectory = Split-Path -Parent $App
    $launch.UseShellExecute = $false
    $launch.EnvironmentVariables['PROXYGUY_VALIDATION_DIR'] = $profileDirectory
    $launch.EnvironmentVariables['PROXYGUY_METRICS_PATH'] = $metrics
    $launch.EnvironmentVariables['PROXYGUY_RUN_ID'] = $runId
    $launch.EnvironmentVariables['PROXYGUY_LIFECYCLE_PATH'] = $lifecycleLog
    $process = [System.Diagnostics.Process]::Start($launch)
    Add-OwnedProcess 'app' $process
    $summary.appPid = $process.Id
    $summary.appProcessStartUtc = $identities.app.processStartUtc
    $watchdog = Start-Logged $dotnet @($harness, 'watch', $out, $runId, $abortName, "$ProxyPort",
        (Format-Identity $identities.app), (Format-Identity $identities.runner), (Format-Identity $identities.origin)) 'watchdog'
    $watchReady = Wait-Observed 'watchdog attached to original processes' {
        $file = Join-Path $out 'watch-ready.json'
        if (Test-Path -LiteralPath $file) { Get-Content -LiteralPath $file -Raw | ConvertFrom-Json }
    }
    if ($watchReady.runId -cne $runId -or $watchReady.port -ne $ProxyPort) { throw 'Watchdog run/port mismatch.' }
    foreach ($role in 'app', 'runner', 'origin', 'watchdog') {
        if ($watchReady.$role.pid -ne $identities[$role].pid -or
            (Convert-UtcTicks $watchReady.$role.processStartUtc) -ne $identities[$role].startUtcTicks) {
            throw "Watchdog did not attach to the original $role process."
        }
    }
    $summary.watchdog = $watchReady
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
        if ($VerifyScrollAnchor) {
            Invoke-Scenario 'anchor-50k' 100 20 {
                Wait-Tick ($script:measurement.startTicks + 2 * $clockFrequency)
                Invoke-Measured '50k-anchor-35pct' { Measure-Anchor 35 }
                Wait-Tick ($script:measurement.startTicks + 11 * $clockFrequency)
                Invoke-Measured '50k-anchor-65pct' { Measure-Anchor 65 }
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

    if ($ProveHar) {
        Invoke-Scenario 'lab-har' 100 25 {
            Wait-Tick ($script:measurement.startTicks + 6 * $clockFrequency)
            Invoke-Measured 'session-har-export' { Measure-Export }
        }
    }

    if ($labRequested) {
        if ($workloads.Count -gt 0) { Clear-Traffic }
        Invoke-LabWorkload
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
            $row = @{ runId = $runId; cycle = $cycle; startTicks = $cycleStart; endTicks = $clock::GetTimestamp(); frequency = $clockFrequency; beforeClear = $rows }
            [IO.File]::AppendAllText((Join-Path $out 'cycles.jsonl'), (($row | ConvertTo-Json -Compress) + "`r`n"), $utf8)
        }
    }

    if (Test-Path -LiteralPath (Join-Path $out 'during-capture.har')) {
        $har = Get-Content -Raw -LiteralPath (Join-Path $out 'during-capture.har') | ConvertFrom-Json
        if ($har.log.version -ne '1.2' -or !$har.log.entries) { throw 'The native picker did not save a populated HAR 1.2 document.' }
        $entries = @($har.log.entries)
        if (@($entries | Where-Object { $_.request.method -ne 'GET' -or $_.request.url -notmatch '^http://127\.0\.0\.1:\d+/measure/' }).Count) {
            throw 'Unexpected request metadata in the native HAR document.'
        }
        $summary.exportEntries = $entries.Count
    }
    if (($ProveHar -or ($Scenario -in @('All','A') -and !$Smoke -and !$SkipExport)) -and !$summary.exportEntries) {
        throw 'No HAR entries were verified from the capture-under-load export.'
    }
    $failures = @($workloads | Where-Object {
        !$_.validWindow -or $_.unsent -ne 0 -or $_.clientErrors -ne 0 -or $_.validated -ne $_.started -or
        $_.originArrivals -ne $_.started -or (-not $_.uiAfterDrain -or $_.uiAfterDrain.active -ne 0)
    })
    if ($failures.Count) { throw "Load was incomplete or inconsistent in: $($failures.scenario -join ', '). See exact summaries at $out." }
    $unverifiedActions = @($actionStates.Keys | Where-Object { $_ -ne 'observed' })
    if ($unverifiedActions.Count) { throw "UI interactions unverified ($($unverifiedActions -join ', ')); see $uiLog." }
    Assert-RunActive
    $workloadsVerified = $true
} catch {
    $summary.error = $_.Exception.Message
    Signal-RunAbort $summary.error
    throw
} finally {
    try {
        if (!$workloadsVerified) {
            if (!$summary.error) { $summary.error = 'Run interrupted before workload verification.' }
            Watch-Cleanup { Signal-RunAbort $summary.error }
        }
        Finish-OwnedProcesses
        foreach ($entry in $children) {
            Watch-Cleanup { Stop-Owned $entry 0 'run cleanup' }
            if (!$entry.process.HasExited) {
                # Do not relinquish the port while an owned process might still be using it.
                Write-Warning "Waiting for owned $($entry.role) PID $($entry.process.Id) before releasing the port."
                $entry.process.WaitForExit()
                Watch-Cleanup { Record-OwnedExit $entry }
            }
        }
        $cache = Join-Path $profileDirectory 'cache\proxyguy-body-sessions'
        if (Test-Path -LiteralPath $cache) {
            Watch-Cleanup { $summary.bodyCacheFilesAfterExit = @(Get-ChildItem -LiteralPath $cache -File -Force -Recurse).Count }
        }
        if (Test-Path -LiteralPath $metrics) { $summary.inAppMetrics = 'app-metrics.jsonl' }
        if (Test-Path -LiteralPath $lifecycleLog) { $summary.appLifecycle = 'app-lifecycle.jsonl' }
        if ($workloadsVerified -and $cleanupErrors.Count -eq 0) { $summary.status = 'completed' }
        elseif (!$summary.error) { $summary.error = $cleanupErrors -join '; ' }
        $summary.utcFinished = [DateTime]::UtcNow.ToString('o')
        try { Write-Harness 'RunFinished' @{ status = $summary.status; error = $summary.error } }
        catch { $summary.status = 'invalid'; $summary.error = $_.Exception.Message }
        $summary | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $out 'run.json') -Encoding UTF8
        Write-Host "Measurement $($summary.status): $out"
        if ($workloadsVerified -and $summary.status -ne 'completed') { throw $summary.error }
    } finally {
        foreach ($entry in $children) {
            # Keep the original handles available through every termination and exit observation.
            if (!$entry.process.HasExited) { $entry.process.WaitForExit() }
            $entry.process.Dispose()
        }
        if ($abort) { $abort.Dispose() }
        if ($leaseHeld) { $lease.ReleaseMutex() }
        if ($lease) { $lease.Dispose() }
    }
}

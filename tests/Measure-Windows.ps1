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
    [switch]$InteractionSweep,
    [ValidateSet('1000','10000','50000','100000')][int]$SweepSize,
    [switch]$SelectionBurst,
    [switch]$PerformanceOnly,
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
if ($PerformanceOnly -and ($ProveLab -or $ProveHar -or $InteractionSweep -or $SelectionBurst -or $ScrollAtCapacity -or $Cycles -gt 0)) {
    throw '-PerformanceOnly runs passive load only; use a separate run for UI interactions.'
}
if ($SweepSize -and !$InteractionSweep) { throw '-SweepSize requires -InteractionSweep.' }
if (($InteractionSweep -or $SelectionBurst) -and ($ProveLab -or $ProveHar -or $ScrollAtCapacity -or $FilterAt100k -or $SustainedMinutes -or $Cycles -or
        ($PSBoundParameters.ContainsKey('Scenario') -and $Scenario -ne 'None') -or ($InteractionSweep -and $SelectionBurst))) {
    throw '-InteractionSweep and -SelectionBurst are separate standalone checks.'
}
if (($ProveLab -or $ProveHar) -and ($SustainedMinutes -gt 0 -or $ScrollAtCapacity -or $FilterAt100k -or $Cycles -gt 0 -or
        ($PSBoundParameters.ContainsKey('Scenario') -and $Scenario -ne 'None') -or ($ProveLab -and $ProveHar))) {
    throw '-ProveLab and -ProveHar are separate standalone checks.'
}
if ($ProveHar -and $SkipExport) { throw '-ProveHar requires the native picker.' }
if ($ProveLab -or $ProveHar -or $InteractionSweep -or $SelectionBurst -or ($SustainedMinutes -gt 0 -and !$PSBoundParameters.ContainsKey('Scenario'))) { $Scenario = 'None' }
if (!$Smoke -and $SustainedMinutes -gt 0 -and $SustainedMinutes -lt 30) {
    throw 'Use at least 30 sustained minutes outside smoke mode.'
}
if ($ScrollAtCapacity -and $FilterAt100k) {
    throw 'Run the 50,000-row scroll and 100,000-row filter in separate runs so each has its own retention policy.'
}
if ($VerifyScrollAnchor -and !$ScrollAtCapacity) { throw '-VerifyScrollAnchor requires -ScrollAtCapacity.' }
$capacityModeLimit = if ($ScrollAtCapacity) { 50000 } elseif ($FilterAt100k -or $InteractionSweep) { 100000 }
if ($RetentionLimit -and $capacityModeLimit -and $RetentionLimit -ne $capacityModeLimit) {
    throw 'RetentionLimit must match the selected scroll or filter capacity.'
}
$retentionLimit = if ($RetentionLimit) { $RetentionLimit } elseif ($capacityModeLimit) { $capacityModeLimit } else { 50000 }
if ($Scenario -eq 'None' -and !$ProveLab -and !$ProveHar -and !$SelectionBurst -and !$SustainedMinutes -and !$Cycles -and !$capacityModeLimit) {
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
$memoryBudget = if ($InteractionSweep) { 192 } else { 128 }
$settingsJson = @{ Version = 1; Workspace = @{ Port = $ProxyPort; RetentionLimit = $retentionLimit; MemoryBudgetMb = $memoryBudget; TakeOverSystemProxy = $false; Theme = 'Light' } } |
    ConvertTo-Json -Depth 5
[IO.File]::WriteAllText((Join-Path $profileDirectory 'settings.json'), $settingsJson, $utf8)
$metrics = Join-Path $out 'app-metrics.jsonl'
$uiLog = Join-Path $out 'ui-actions.jsonl'
$viewportLog = Join-Path $out 'viewport.jsonl'
$lifecycleLog = Join-Path $out 'app-lifecycle.jsonl'
$harnessJournal = Join-Path $out 'harness-journal.jsonl'
$runId = [Guid]::NewGuid().ToString('D')
$abortName = "Local\ProxyGuy.WindowsMeasure.Abort.$runId"
$labRequested = [bool]$ProveLab -or $SustainedMinutes -gt 0
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
if (!$PerformanceOnly -and !('ProxyGuyHarDialogNative' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'WindowsHarDialogNative.cs')
}
Add-Type @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
public static class ProxyGuyMeasureWindows {
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] input, int size);

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Keyboard { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Mouse { public int X, Y, Data; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)] private struct Payload {
        [FieldOffset(0)] public Keyboard Key;
        [FieldOffset(0)] public Mouse Mouse;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Kind; public Payload Value; }

    private static Input MouseAction(uint flags) { return new Input { Value = new Payload { Mouse = new Mouse { Flags = flags } } }; }

    public static bool Drag(IntPtr workspace, int x, int y, int endY) {
        var dpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try {
            if (!IsTarget(workspace, x, y) || !IsTarget(workspace, x, endY) || !SetCursorPos(x, y) ||
                GetForegroundWindow() != workspace) return false;
            Send(MouseAction(2));
            try {
                for (int step = 1; step <= 8; step++) {
                    int next = y + (endY - y) * step / 8;
                    if (!IsTarget(workspace, x, next) || !SetCursorPos(x, next))
                        throw new InvalidOperationException("Scrollbar drag lost ownership before release.");
                    System.Threading.Thread.Sleep(20);
                }
            } finally { Send(MouseAction(4)); }
            return true;
        } finally { if (dpi != IntPtr.Zero) SetThreadDpiAwarenessContext(dpi); }
    }

    private static bool IsTarget(IntPtr workspace, int x, int y) {
        return GetForegroundWindow() == workspace && GetAncestor(WindowFromPoint(new Point { X = x, Y = y }), 2) == workspace;
    }

    public static bool Key(IntPtr workspace, ushort key) {
        if (GetForegroundWindow() != workspace) return false;
        Send(new Input { Kind = 1, Value = new Payload { Key = new Keyboard { Key = key, Flags = 1 } } },
             new Input { Kind = 1, Value = new Payload { Key = new Keyboard { Key = key, Flags = 3 } } });
        return true;
    }

    public static bool Wheel(IntPtr workspace, int x, int y, int delta) {
        var dpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try {
            if (!IsTarget(workspace, x, y) || !SetCursorPos(x, y))
                return false;
            if (GetForegroundWindow() != workspace) return false;
            Send(new Input { Value = new Payload { Mouse = new Mouse { Data = delta, Flags = 0x800 } } });
            return true;
        } finally { if (dpi != IntPtr.Zero) SetThreadDpiAwarenessContext(dpi); }
    }

    private static void Send(params Input[] input) {
        if (SendInput((uint)input.Length, input, Marshal.SizeOf(typeof(Input))) != input.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows did not accept the complete input sequence.");
    }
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
$toggle = [System.Windows.Automation.TogglePattern]::Pattern
$raw = [System.Windows.Automation.TreeWalker]::RawViewWalker
$clock = [System.Diagnostics.Stopwatch]
$clockFrequency = $clock::Frequency
$children = New-Object 'System.Collections.Generic.List[object]'
$identities = [ordered]@{}
$cleanupErrors = New-Object 'System.Collections.Generic.List[string]'
$workloads = New-Object 'System.Collections.Generic.List[object]'
$actionStates = @{}
$actionEvents = @{}
$uiProblems = New-Object 'System.Collections.Generic.List[string]'
$exports = New-Object 'System.Collections.Generic.List[object]'
$script:nextAction = 0
$script:activeAction = $null
$script:workspaceHandle = [IntPtr]::Zero
$script:workspaceThread = 0
$script:workspaceRuntime = $null
$script:viewportReader = $null
$script:viewportPending = ''
$script:viewportState = $null
$script:lastViewportInput = $null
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
    scrollAtCapacity = [bool]$ScrollAtCapacity; filterAt100k = [bool]$FilterAt100k -and !$PerformanceOnly; retainedLimit = $retentionLimit
    verifyScrollAnchor = [bool]$VerifyScrollAnchor
    interactionSweep = [bool]$InteractionSweep; mode = if ($PerformanceOnly) { 'performance-only' } else { 'interaction-observed' }
    selectionBurst = [bool]$SelectionBurst
    sustainedMinutes = $SustainedMinutes; labVerificationRequested = $labRequested
    exportRequested = !$PerformanceOnly -and ($ProveHar -or (!$Smoke -and !$SkipExport -and ($Scenario -in @('All','A') -or ($SustainedMinutes -gt 0 -and $retentionLimit -eq 100000))))
    cyclesRequested = $Cycles; cyclesVerified = 0; externalCounters = 'not installed'; inAppMetrics = 'not observed'
    frameTimes = 'not measured by this harness'; workloads = $workloads; actionStates = $actionStates
    actionEvents = $actionEvents; uiIssues = $uiProblems; transportStatus = 'not-verified'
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
    } elseif ($script:workspaceHandle -ne [IntPtr]::Zero) {
        $ownerPid = [uint32]0
        $ownerThread = [ProxyGuyMeasureWindows]::GetWindowThreadProcessId($script:workspaceHandle, [ref]$ownerPid)
        if ($ownerThread -eq $script:workspaceThread -and $ownerPid -eq $identities.app.pid) { return }
        $reason = "Original workspace HWND $($script:workspaceHandle) no longer has the original PID/thread."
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

function New-ObservationError([string]$State, [string]$Category, [string]$Description) {
    $exception = [InvalidOperationException]::new($Description)
    $exception.Data['actionState'] = $State
    $exception.Data['actionCategory'] = $Category
    return $exception
}

function Wait-Observed([string]$Description, [scriptblock]$Probe, [int]$Milliseconds = 4000, [string]$Category = 'state-not-observed') {
    $deadline = $clock::GetTimestamp() + [long]($clockFrequency * $Milliseconds / 1000)
    $limit = 'probe deadline'
    if ($script:measurement -and $script:measurement.endTicks -lt $deadline) {
        $deadline = [long]$script:measurement.endTicks
        $limit = 'workload window'
    }
    $stale = 0
    while ($clock::GetTimestamp() -lt $deadline) {
        Assert-RunActive
        try {
            $observed = & $Probe
            if ($observed -and $clock::GetTimestamp() -lt $deadline) { return $observed }
        } catch [System.Windows.Automation.ElementNotAvailableException] { $stale++ }
        Start-Sleep -Milliseconds 30
    }
    throw (New-ObservationError 'ActionTimedOut' $Category "$Description not observed before $limit ($Milliseconds ms probe; $stale stale UIA reads).")
}

function Wait-Control([string]$Description, [scriptblock]$Probe, [int]$Milliseconds = 4000) {
    $control = Wait-Observed $Description $Probe $Milliseconds 'control-not-found'
    Write-ActionEvent 'ControlFound' @{ control = $Description }
    return $control
}

function Wait-State([string]$Description, [scriptblock]$Probe, [int]$Milliseconds = 4000, [string]$Source = 'UIA') {
    $observed = Wait-Observed $Description $Probe $Milliseconds
    $detail = @{ state = $Description; source = $Source }
    if ($Source -like 'lab*' -and $observed.PSObject.Properties['monotonicTicks']) { $detail.sample = $observed }
    Write-ActionEvent 'StateObserved' $detail
    return $observed
}

function Get-Pattern($Element, $Pattern, [string]$Description) {
    $provider = $null
    if (!$Element.TryGetCurrentPattern($Pattern, [ref]$provider)) {
        throw (New-ObservationError 'ActionNotSupported' 'pattern-unavailable' "$Description does not expose the required UIA pattern.")
    }
    return $provider
}

function Send-Invoke($Element, [string]$Description) {
    (Get-Pattern $Element $invoke $Description).Invoke()
    Write-ActionEvent 'InputSent' @{ control = $Description; method = 'UIA Invoke' }
}

function Find-By($Root, $Property, [string]$Text) {
    $condition = [System.Windows.Automation.PropertyCondition]::new($Property, $Text)
    return $Root.FindFirst($scope::Descendants, $condition)
}
function Assert-WorkspaceRoot($Root) {
    if (!$Root -or $Root.Current.ProcessId -ne $identities.app.pid -or
        [IntPtr]$Root.Current.NativeWindowHandle -ne $script:workspaceHandle -or
        ($Root.GetRuntimeId() -join ':') -cne $script:workspaceRuntime) {
        $reason = 'UI Automation resolved a different workspace root; refusing to send input.'
        Signal-RunAbort $reason
        throw (New-ObservationError 'ActionFailed' 'root-continuity' $reason)
    }
}

function Find-InWorkspace($Property, [string]$Text) {
    Assert-RunActive
    try {
        Assert-WorkspaceRoot $script:window
        return (Find-By $script:window $Property $Text)
    } catch [System.Windows.Automation.ElementNotAvailableException] {
        # Allow a new UIA object, not a new HWND, owner, thread, or runtime ID.
        $root = $a::FromHandle($script:workspaceHandle)
        Assert-WorkspaceRoot $root
        $script:window = $root
        return (Find-By $root $Property $Text)
    }
}
function Find-Name([string]$Text) { Find-InWorkspace ($a::NameProperty) $Text }
function Find-Id([string]$Id) { Find-InWorkspace ($a::AutomationIdProperty) $Id }
function Find-Control([string]$Id, [string]$Name) {
    if ($Id -and ($element = Find-Id $Id)) { return $element }
    if ($Name) { Find-Name $Name }
}
function Invoke-Control([string]$Id, [string]$Name) {
    $label = if ($Id) { $Id } else { $Name }
    Send-Invoke (Wait-Control $label { Find-Control $Id $Name }) $label
}
function Invoke-Name([string]$Name) { Invoke-Control '' $Name }

function Clear-Traffic {
    $null = [ProxyGuyHarDialogNative]::LeaveHover($script:workspaceHandle)
    Invoke-Control 'WorkspaceClearButton'
    Invoke-Control 'WorkspaceConfirmClear'
    Wait-State 'Clear confirmation closed' { Find-Id 'WorkspaceClearButton' } | Out-Null
}

function Get-MeasuredRows {
    $root = Find-Id 'TrafficRequests'
    if (!$root) { return }
    $bounds = $root.Current.BoundingRectangle
    $texts = [System.Windows.Automation.PropertyCondition]::new($a::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    $visible = foreach ($item in $root.FindAll($scope::Descendants, $texts)) {
        try {
            $current = $item.Current
            if ($current.IsOffscreen -or $current.Name -cnotmatch '^/measure/[a-zA-Z0-9-]+/\d+$') { continue }
            $rect = $current.BoundingRectangle
            if ($rect.Bottom -le $bounds.Top -or $rect.Top -ge $bounds.Bottom) { continue }
            $peer = Find-SelectionPeer $item
            if (!$peer) { continue }
            $id = $null
            if ($peer.Current.AutomationId -cmatch '^TrafficRow-(\d+)$') { $id = [long]$Matches[1] }
            [pscustomobject]@{ path = $current.Name; id = $id; label = $item; peer = $peer; top = $rect.Top }
        } catch [System.Windows.Automation.ElementNotAvailableException] { }
    }
    $visible | Sort-Object top
}

function Find-SelectionPeer($Element) {
    for ($depth = 0; $Element -and $depth -lt 10; $depth++) {
        $provider = $null
        if ($Element.TryGetCurrentPattern($selection, [ref]$provider)) { return $Element }
        $Element = $raw.GetParent($Element)
    }
}

function Select-Row($Element, [string]$Description, [switch]$Add) {
    $peer = Find-SelectionPeer $Element
    if (!$peer) { throw (New-ObservationError 'ActionNotSupported' 'selection-pattern-unavailable' "$Description has no SelectionItemPattern.") }
    $pattern = Get-Pattern $peer $selection $Description
    if ($Add) { $pattern.AddToSelection() } else { $pattern.Select() }
    Write-ActionEvent 'InputSent' @{ control = $Description; method = if ($Add) { 'UIA AddToSelection' } else { 'UIA Select' } }
}

function Select-TrafficRow($Row, [switch]$Add) {
    # Verify both stable ID and path immediately before using the peer. Never trust its old runtime ID after a move.
    $expectedId = if ($null -ne $Row.id) { "TrafficRow-$($Row.id)" }
    $live = Wait-Control "request $($Row.path) ($expectedId)" {
        try {
            if (!$Row.label.Current.IsOffscreen -and $Row.label.Current.Name -ceq $Row.path -and
                (!$expectedId -or $Row.peer.Current.AutomationId -ceq $expectedId)) { return $Row }
        } catch [System.Windows.Automation.ElementNotAvailableException] { }
        Get-MeasuredRows | Where-Object { $_.path -ceq $Row.path -and $_.id -eq $Row.id } | Select-Object -First 1
    }
    Select-Row $live.peer "$($live.path) ($expectedId)" -Add:$Add
}

function Read-Viewport {
    if (!$script:viewportReader) {
        if (![IO.File]::Exists($viewportLog)) { return }
        $stream = [IO.File]::Open($viewportLog, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
        $script:viewportReader = [IO.StreamReader]::new($stream, $utf8)
    }
    $chunk = $script:viewportReader.ReadToEnd()
    if (!$chunk) { return }
    $lines = ($script:viewportPending + $chunk).Split("`n")
    $script:viewportPending = $lines[-1]
    for ($i = 0; $i -lt ($lines.Length - 1); $i++) {
        if (![string]::IsNullOrWhiteSpace($lines[$i])) {
            $state = $lines[$i] | ConvertFrom-Json
            if (!$state.monotonicTicks) { throw 'Viewport telemetry record does not provide monotonicTicks.' }
            $script:viewportState = $state
            if ($state.reason -ceq 'input') { $script:lastViewportInput = $state }
            if ($null -ne $state.firstId -and $state.viewportHeight -gt 0) {
                $script:nativeViewport = $state
            } elseif ($script:nativeViewport -and $state.generation -ne $script:nativeViewport.generation) {
                $script:nativeViewport = $null
            }
            if ($null -ne $script:selectionWitnesses -and $state.monotonicTicks -ge $script:selectionWitnessStart -and $null -ne $state.currentRequestId) {
                $null = $script:selectionWitnesses.Add([long]$state.currentRequestId)
            }
        }
    }
}

function Get-NativeViewport {
    Read-Viewport
    if ($script:nativeViewport -and $clock::GetTimestamp() - $script:nativeViewport.monotonicTicks -le (2 * $clockFrequency)) {
        return $script:nativeViewport
    }
}

function Wait-Tick([long]$Tick) {
    while (($remaining = $Tick - $clock::GetTimestamp()) -gt 0) {
        Assert-RunActive
        Start-Sleep -Milliseconds ([Math]::Max(1, [int][Math]::Min(70, ($remaining * 1000d / $clockFrequency))))
    }
    Assert-RunActive
}

function Write-ActionEvent([string]$Event, $Detail) {
    $active = $script:activeAction
    if (!$active) { return }
    $ticks = $clock::GetTimestamp()
    $record = [ordered]@{
        runId = $runId; scenario = $script:measurement.scenario; action = $active.name; actionId = $active.id
        event = $Event; utc = [DateTime]::UtcNow.ToString('o'); ticks = $ticks; frequency = $clockFrequency
        scheduledTicks = $active.scheduledTicks; startTicks = $active.startTicks; detail = $Detail
    }
    $actionEvents[$Event] = 1 + $actionEvents[$Event]
    if ($Event -eq 'InputSent') { $active.inputs++ }
    if ($Event -eq 'ControlFound') { $active.controls++ }
    if ($Event -eq 'StateObserved') { $active.observations++ }
    if ($Event -in @('ActionCompleted', 'ActionTimedOut', 'ActionFailed', 'ActionNotSupported')) {
        $record.state = $Event
        $record.durationMs = if ($active.startTicks) { ($ticks - $active.startTicks) * 1000d / $clockFrequency }
        $record.controlsFound = $active.controls
        $record.inputsSent = $active.inputs
        $record.statesObserved = $active.observations
        $actionStates[$Event] = 1 + $actionStates[$Event]
        $active.terminal = $true
    }
    [IO.File]::AppendAllText($uiLog, (($record | ConvertTo-Json -Compress -Depth 8) + "`r`n"), $utf8)
}

function New-MeasuredAction([string]$Name, [double]$Second, [scriptblock]$Body, $Argument) {
    $script:nextAction++
    [pscustomobject]@{
        id = "$runId/$script:nextAction"; name = $Name; body = $Body; argument = $Argument
        scheduledTicks = $script:measurement.startTicks + [long]($clockFrequency * $Second)
        startTicks = $null; terminal = $false; controls = 0; inputs = 0; observations = 0
    }
}

function Invoke-Measured($Action) {
    $script:activeAction = $Action
    try {
        Wait-Tick $Action.scheduledTicks
        if ($clock::GetTimestamp() -ge $script:measurement.endTicks) {
            Write-ActionEvent 'ActionTimedOut' @{ category = 'not-started-window-ended'; reason = 'Earlier work exhausted the workload window.' }
            return
        }
        $Action.startTicks = $clock::GetTimestamp()
        Write-ActionEvent 'ActionStarted' $null
        $detail = & $Action.body $Action.argument
        if ($clock::GetTimestamp() -ge $script:measurement.endTicks) {
            Write-ActionEvent 'ActionTimedOut' @{ category = 'completed-outside-window'; observation = $detail }
        } else {
            Write-ActionEvent 'ActionCompleted' $detail
        }
    } catch {
        $state = 'ActionFailed'; $category = 'observer-error'; $exception = $_.Exception
        for ($cause = $exception; $cause; $cause = $cause.InnerException) {
            if ($cause.Data.Contains('actionState')) {
                $state = $cause.Data['actionState']; $category = $cause.Data['actionCategory']
                break
            }
            if ($cause -is [System.Runtime.InteropServices.COMException] -or $cause -is [System.Windows.Automation.ElementNotAvailableException]) {
                $category = 'uia-provider-error'
            }
        }
        $last = $script:viewportState
        Write-ActionEvent $state @{ category = $category; reason = $exception.Message; exception = $exception.GetType().FullName
            hresult = $exception.HResult; latestViewport = if ($last -and $last.monotonicTicks -ge $Action.startTicks) { $last } }
    } finally { $script:activeAction = $null }
    Assert-RunActive
}

function Set-BenchTheme([string]$Theme) {
    $settings = Wait-Control 'WorkspaceSettingsButton' { Find-Id 'WorkspaceSettingsButton' }
    if (!(Find-Id 'WorkspaceThemeDark')) { Send-Invoke $settings 'WorkspaceSettingsButton' }
    Invoke-Control "WorkspaceTheme$Theme"
    Wait-State "$Theme theme selected" { Find-Name "($Theme)" } | Out-Null
    Send-Invoke $settings 'WorkspaceSettingsButton'
    Wait-State 'Settings closed' { !(Find-Id 'WorkspaceThemeDark') } | Out-Null
    return $Theme
}

function Measure-Filters {
    $box = Get-Pattern (Wait-Control 'TrafficSearch' { Find-Id 'TrafficSearch' }) $value 'TrafficSearch'
    try {
        $sent = 0; $lastPrefix = $null
        try {
            foreach ($text in 'm','me','meth','method:','method:P','method:PO','method:POST') {
                $box.SetValue($text)
                $sent++; $lastPrefix = $text
            }
        } finally {
            if ($sent) { Write-ActionEvent 'InputSent' @{ control = 'TrafficSearch'; method = 'UIA SetValue prefix burst'; count = $sent; final = $lastPrefix } }
        }
        Wait-State 'POST filter hides the GET-only workload' {
            $counts = Get-WorkspaceCounts
            if ($box.Current.Value -ceq 'method:POST' -and $counts -and $counts.visible -eq 0 -and $counts.retained -gt 0) { $counts }
        } | Out-Null
    } finally {
        $box.SetValue('')
        Write-ActionEvent 'InputSent' @{ control = 'TrafficSearch'; method = 'UIA SetValue'; final = '' }
    }
    Wait-State 'empty filter restored the GET projection' {
        $counts = Get-WorkspaceCounts
        if ($box.Current.Value -ceq '' -and $counts -and $counts.visible -gt 0) { $counts }
    } | Out-Null
    'rapid prefixes, empty POST projection, then restored GET rows'
}

function Measure-Domain([string]$Authority) {
    $row = Wait-Control "sidebar row $Authority" {
        $domains = Find-Id 'TrafficDomains'
        if ($domains -and ($element = Find-By $domains ($a::NameProperty) $Authority)) { return $element }
        Find-Name $Authority
    }
    Select-Row $row "sidebar row $Authority"
    Wait-State "Active authority: $Authority" {
        $label = Find-Id 'TrafficActiveDomain'
        if ($label) { $label.Current.Name -ceq "Active: $Authority" } else { Find-Name "Active: $Authority" }
    } | Out-Null
    return $Authority
}
function Reset-Domain {
    Invoke-Control 'TrafficAllDomains' 'All'
    Wait-State 'All authorities selected' { Find-Name 'All authorities' } | Out-Null
}

function Wait-Inspector($Row, [bool]$WithBody = $true, [int]$BodyTimeout = 4000) {
    $sequence = [int]($Row.path.Substring($Row.path.LastIndexOf('/') + 1))
    $expected = $originInfo.Urls[$sequence % $originInfo.Urls.Count] + $Row.path
    if ($null -ne $Row.id -and [IO.File]::Exists($viewportLog)) {
        Wait-State "model selection ID $($Row.id)" {
            Read-Viewport
            $script:viewportState.currentRequestId -eq $Row.id
        } 4000 'lab selection' | Out-Null
    }
    Wait-State "inspector URL $expected" {
        $node = Find-Id 'InspectorRequestUrl'
        if ($node) { $node.Current.Name -ceq $expected } else { Find-Name $expected }
    } | Out-Null
    if (!$WithBody) { return $expected }
    $wantedBodyPath = '"path"\s*:\s*"' + [Regex]::Escape($Row.path) + '"'
    Wait-State "inspector response body for $($Row.path)" {
        $editor = Find-Id 'InspectorCode'
        if (!$editor) { return }
        $pattern = $null
        $bodyText = if ($editor.TryGetCurrentPattern($value, [ref]$pattern) -and $pattern.Current.Value) {
            $pattern.Current.Value
        } elseif ($editor.TryGetCurrentPattern($textPattern, [ref]$pattern)) {
            $pattern.DocumentRange.GetText(4096)
        }
        $bodyText -and $bodyText -cmatch $wantedBodyPath -and $bodyText.Contains('proxyguy-local-benchmark')
    } $BodyTimeout | Out-Null
    return $expected
}

function Measure-Selection([int]$Count = 2, [switch]$MixedOnly) {
    $null = Wait-Control 'TrafficRequests' { Find-Id 'TrafficRequests' }
    $layout = Wait-Control 'two realized request rows' {
        $rows = @(Get-MeasuredRows | Where-Object { !$MixedOnly -or $_.path -like '/measure/mix-*' })
        if ($rows.Count -ge 2) { @{ rows = $rows } }
    }
    $start = $clock::GetTimestamp()
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $selectedIds = [Collections.Generic.List[long]]::new()
    $variants = [Collections.Generic.HashSet[int]]::new()
    $last = $null
    Read-Viewport
    $script:selectionWitnessStart = $clock::GetTimestamp()
    $script:selectionWitnesses = [Collections.Generic.HashSet[long]]::new()
    try {
        while ($seen.Count -lt $Count) {
            foreach ($row in $layout.rows) {
                if ($seen.Contains($row.path)) { continue }
                Select-TrafficRow $row
                $null = $seen.Add($row.path)
                if ($null -ne $row.id) { $selectedIds.Add($row.id) }
                if ($row.path -like '/measure/mix-*') {
                    $null = $variants.Add([int]($row.path.Substring($row.path.LastIndexOf('/') + 1)) % 16)
                }
                $last = $row
                if ($seen.Count -eq $Count) { break }
            }
            if ($seen.Count -lt $Count) {
                $null = Measure-Scroll 'pattern-down'
                $layout = Wait-Control 'next page of realized request rows' {
                    $rows = @(Get-MeasuredRows | Where-Object { !$MixedOnly -or $_.path -like '/measure/mix-*' })
                    if ($rows | Where-Object { !$seen.Contains($_.path) } | Select-Object -First 1) { @{ rows = $rows } }
                }
            }
        }
        # The separately parsed body proves the current inspector is not showing the previous request's document.
        Invoke-Control 'InspectorResponseTab' 'Response'
        Invoke-Control 'InspectorBodyTab' 'Body'
        $sequence = [int]($last.path.Substring($last.path.LastIndexOf('/') + 1))
        $withBody = $last.path -notlike '/measure/mix-*' -or $sequence % 16 -ne 1
        $expected = Wait-Inspector $last $withBody
        if ($Count -eq 100) {
            if ($selectedIds.Count -ne 100) {
                throw (New-ObservationError 'ActionNotSupported' 'stable-row-ids-missing' '100 distinct stable row IDs are required for the burst.')
            }
            Wait-State 'all 100 sent selection IDs appeared in model telemetry' {
                Read-Viewport
                $missing = @($selectedIds | Where-Object { !$script:selectionWitnesses.Contains($_) })
                $missing.Count -eq 0
            } 4000 'lab selection' | Out-Null
            if (@(0..5 | Where-Object { !$variants.Contains($_) }).Count) {
                throw (New-ObservationError 'ActionFailed' 'mixed-fixtures-not-covered' "100 inputs did not cover all mixed fixture kinds; observed variants: $($variants -join ', ').")
            }
        }
        Read-Viewport
        $witnessed = @($selectedIds | Where-Object { $script:selectionWitnesses.Contains($_) }).Count
        return @{ requestsSelected = $seen.Count; distinctStableIds = $selectedIds.Count; distinctModelIdsObserved = $witnessed
            finalStableId = $last.id; inspectorUrl = $expected; bodyVerified = $withBody; selectionStartedTicks = $start
            fixtureVariants = @($variants | Sort-Object) }
    } finally { $script:selectionWitnesses = $null }
}

function Get-TrafficScroll($Element) {
    $pattern = $null
    for ($depth = 0; $Element -and $depth -lt 12; $depth++) {
        if ($Element.TryGetCurrentPattern($scroll, [ref]$pattern) -and $pattern.Current.VerticallyScrollable) { return $pattern }
        $Element = $raw.GetParent($Element)
    }
    throw (New-ObservationError 'ActionNotSupported' 'scroll-pattern-unavailable' 'The request table has no vertically scrollable UIA ScrollPattern.')
}

function Send-PhysicalScroll($Surface, [string]$Method, [bool]$Up, $FocusTarget) {
    if ([ProxyGuyMeasureWindows]::GetForegroundWindow() -ne $script:workspaceHandle) {
        throw (New-ObservationError 'ActionFailed' 'focus-lost' 'Original app is not foreground; physical input was not sent.')
    }
    if ($Method -eq 'drag') {
        $thumbType = [System.Windows.Automation.PropertyCondition]::new($a::ControlTypeProperty, [System.Windows.Automation.ControlType]::Thumb)
        $barType = [System.Windows.Automation.PropertyCondition]::new($a::ControlTypeProperty, [System.Windows.Automation.ControlType]::ScrollBar)
        $target = $null
        foreach ($bar in $Surface.FindAll($scope::Descendants, $barType)) {
            $barRect = $bar.Current.BoundingRectangle
            if ($bar.Current.IsOffscreen -or $barRect.Height -le $barRect.Width) { continue }
            $thumb = $bar.FindFirst($scope::Descendants, $thumbType)
            if ($thumb -and !$thumb.Current.IsOffscreen) {
                $rect = $thumb.Current.BoundingRectangle
                $target = @{ x = [int]($rect.Left + $rect.Width / 2); y = [int]($rect.Top + $rect.Height / 2)
                    end = [int]($barRect.Top + $barRect.Height * $(if ($Up) { .4 } else { .7 })) }
                break
            }
        }
        if (!$target) { throw (New-ObservationError 'ActionNotSupported' 'scrollbar-thumb-inaccessible' 'The native vertical scrollbar exposes no realized, visible thumb to drag.') }
        Write-ActionEvent 'ControlFound' @{ control = 'native vertical scrollbar thumb' }
        $sent = [ProxyGuyMeasureWindows]::Drag($script:workspaceHandle, $target.x, $target.y, $target.end)
    } elseif ($Method -eq 'wheel') {
        $point = $Surface.Current.BoundingRectangle
        $sent = [ProxyGuyMeasureWindows]::Wheel($script:workspaceHandle, [int]($point.Left + $point.Width / 2),
            [int]($point.Top + $point.Height / 2), $(if ($Up) { 360 } else { -360 }))
    } else {
        $focus = $FocusTarget
        if (!$focus) {
            $row = Wait-Control 'keyboard-focusable visible traffic row' {
                $rows = @(Get-MeasuredRows | Where-Object { $_.peer.Current.IsKeyboardFocusable })
                if ($rows.Count) { $rows[[int][Math]::Floor($rows.Count / 2)] }
            }
            $focus = $row.peer
        }
        $focus.SetFocus()
        $focused = $a::FocusedElement
        $found = $false
        $rootKey = $Surface.GetRuntimeId() -join ':'
        for ($depth = 0; $focused -and $depth -lt 12; $depth++) {
            if (($focused.GetRuntimeId() -join ':') -ceq $rootKey) { $found = $true; break }
            $focused = $raw.GetParent($focused)
        }
        if (!$found) { throw (New-ObservationError 'ActionFailed' 'focus-lost' 'Keyboard focus did not enter TrafficRequests; no key was sent.') }
        $key = switch ($Method) { 'page-up' { 0x21 }; 'page-down' { 0x22 }; 'home' { 0x24 }; 'end' { 0x23 }; 'arrow-up' { 0x26 }; 'arrow-down' { 0x28 } }
        $sent = [ProxyGuyMeasureWindows]::Key($script:workspaceHandle, [uint16]$key)
    }
    if (!$sent) { throw (New-ObservationError 'ActionFailed' 'focus-lost' 'The original window no longer owned the input target; no input was sent.') }
    Write-ActionEvent 'InputSent' @{ control = 'TrafficRequests'; method = "native $Method"; up = $Up }
}

function Measure-ArrowNavigation {
    $surface = Wait-Control 'TrafficRequests' { Find-Id 'TrafficRequests' }
    $row = Wait-Control 'keyboard-focusable stable request row' {
        Get-MeasuredRows | Where-Object { $null -ne $_.id -and $_.peer.Current.IsKeyboardFocusable } | Select-Object -First 1
    }
    Send-PhysicalScroll $surface 'arrow-down' $false $row.peer
    return Wait-State 'native Down key moved focus to another realized request' {
        $peer = Find-SelectionPeer $a::FocusedElement
        if ($peer -and $peer.Current.AutomationId -cmatch '^TrafficRow-(\d+)$' -and [long]$Matches[1] -ne $row.id) {
            @{ beforeId = $row.id; afterId = [long]$Matches[1] }
        }
    }
}

function Measure-Scroll([string]$Method = 'page') {
    $surface = Wait-Control 'TrafficRequests' { Find-Id 'TrafficRequests' }
    $native = if ([IO.File]::Exists($viewportLog)) {
        Wait-State 'realized native viewport before scroll' { Get-NativeViewport } 4000 'lab native viewport'
    }
    $row = if (!$native -or $Method -like 'pattern*') { Wait-Control 'realized request row' { Get-MeasuredRows | Select-Object -First 1 } }
    $pattern = if (!$native -or $Method -like 'pattern*') { Get-TrafficScroll $row.label }
    $before = if ($native) { $native.verticalOffset } else { $pattern.Current.VerticalScrollPercent }
    $extent = if ($native) { $native.scrollableHeight } else { 100 }
    $up = $before -gt ($extent * .90)
    if ($Method -eq 'page') { $Method = if ($up) { 'page-up' } else { 'page-down' } }
    if ($Method -eq 'pattern-down') { $up = $false }
    if ($Method -eq 'seek') {
        $targetPercent = if ($before -lt ($extent * .45)) { 55 } else { 30 }
        if (!$pattern) {
            try { $pattern = Get-TrafficScroll $surface }
            catch {
                $row = Wait-Control 'realized request row' { Get-MeasuredRows | Select-Object -First 1 }
                $pattern = Get-TrafficScroll $row.label
            }
        }
        $inputTicks = $clock::GetTimestamp()
        $pattern.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, $targetPercent)
        Write-ActionEvent 'InputSent' @{ control = 'TrafficRequests'; method = 'UIA SetScrollPercent'; percent = $targetPercent }
    } elseif ($Method -in @('pattern', 'pattern-down')) {
        $amount = if ($up) { [System.Windows.Automation.ScrollAmount]::LargeDecrement } else { [System.Windows.Automation.ScrollAmount]::LargeIncrement }
        $inputTicks = $clock::GetTimestamp()
        $pattern.Scroll([System.Windows.Automation.ScrollAmount]::NoAmount, $amount)
        Write-ActionEvent 'InputSent' @{ control = 'TrafficRequests'; method = 'UIA ScrollPattern'; amount = "$amount" }
    } else {
        $inputTicks = $clock::GetTimestamp()
        Send-PhysicalScroll $surface $Method $up
    }
    if ($native) {
        try {
            $after = Wait-State 'new native viewport position after input' {
                $state = Get-NativeViewport
                $reference = $native
                if ($Method -in @('page-up','page-down','home','end')) {
                    $reference = $script:lastViewportInput
                    if (!$reference -or $reference.monotonicTicks -lt $inputTicks) { return }
                }
                $delta = $state.verticalOffset - $reference.verticalOffset
                $moved = switch ($Method) {
                    { $_ -in @('page-up','home') } { $delta -lt -2 }
                    { $_ -in @('page-down','end') } { $delta -gt 2 }
                    default { [Math]::Abs($delta) -gt 2 }
                }
                if ($state.monotonicTicks -ge $inputTicks -and $state.generation -eq $native.generation -and
                    ($Method -in @('pattern', 'pattern-down', 'seek') -or $state.inputId -gt $native.inputId) -and
                    $moved -and $state.firstId -ne $reference.firstId) { $state }
            } 4000 'lab native viewport'
            return @{ before = $native; after = $after }
        } finally {
            if ($Method -in @('wheel','drag')) { $null = [ProxyGuyHarDialogNative]::LeaveHover($script:workspaceHandle) }
        }
    }
    $after = Wait-State 'UIA scroll position and top visible request changed (historical fallback)' {
        $current = Get-MeasuredRows | Select-Object -First 1
        if ($current) {
            $position = (Get-TrafficScroll $current.label).Current.VerticalScrollPercent
            if ($position -ne $before -and $current.path -cne $row.path) { @{ percent = $position; path = $current.path } }
        }
    }
    return @{ before = $before; after = $after; beforePath = $row.path }
}

function Measure-Anchor([double]$Percent) {
    $row = Wait-Control 'realized request row before anchor check' { Get-MeasuredRows | Select-Object -First 1 }
    $pattern = Get-TrafficScroll $row.label
    $native = Get-NativeViewport
    $inputTicks = $clock::GetTimestamp()
    $pattern.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, $Percent)
    Write-ActionEvent 'InputSent' @{ control = 'TrafficRequests'; method = 'UIA SetScrollPercent'; percent = $Percent }
    if ($native) {
        $before = Wait-State "native seek to $Percent%" {
            $state = Get-NativeViewport
            if ($state.monotonicTicks -ge $inputTicks -and $state.firstId -ne $native.firstId -and
                !$state.followLive -and $state.scrollableHeight -gt 0 -and
                [Math]::Abs(100 * $state.verticalOffset / $state.scrollableHeight - $Percent) -le 2) { $state }
        } 4000 'lab native viewport'
        $after = Wait-State '50 new evictions with stable native first visible ID and relative offset' {
            $state = Get-NativeViewport
            if ($state.evictions -ge ($before.evictions + 50) -and $state.generation -eq $before.generation -and
                $state.firstId -eq $before.firstId -and [Math]::Abs($state.firstOffset - $before.firstOffset) -le 2) { $state }
        } 4000 'lab native viewport'
        return @{ before = $before; after = $after; evictionsDuringHold = $after.evictions - $before.evictions }
    }
    $previous = $row.path
    $row = Wait-State 'UIA scrollbar seek changed position and top request (historical fallback)' {
        $current = Get-MeasuredRows | Select-Object -First 1
        if ($current -and $current.path -ne $previous -and
            [Math]::Abs((Get-TrafficScroll $current.label).Current.VerticalScrollPercent - $Percent) -le 2) { $current }
    }
    $evicted = (Get-WorkspaceCounts).evicted
    $after = Wait-State '50 new evictions with same UIA top request and screen position' {
        $counts = Get-WorkspaceCounts
        if (!$counts -or $counts.evicted -lt ($evicted + 50)) { return }
        $first = Get-MeasuredRows | Select-Object -First 1
        if ($first -and $first.path -ceq $row.path -and [Math]::Abs($first.top - $row.top) -le 3) { $counts }
    }
    return @{ retained = $after.retained; path = $row.path; top = $row.top; evictionsDuringHold = $after.evicted - $evicted }
}

function Set-ObservedFollowLive([bool]$Enabled) {
    $null = [ProxyGuyHarDialogNative]::LeaveHover($script:workspaceHandle)
    $check = Wait-Control 'TrafficFollowLive' { Find-Control 'TrafficFollowLive' 'Keep the newest matching request in view' }
    $pattern = Get-Pattern $check $toggle 'TrafficFollowLive'
    if (($pattern.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On) -ne $Enabled) {
        $pattern.Toggle()
        Write-ActionEvent 'InputSent' @{ control = 'TrafficFollowLive'; method = 'UIA Toggle'; enabled = $Enabled }
    }
    Wait-State "native viewport Follow Live = $Enabled" {
        $state = Get-NativeViewport
        if ($state -and $state.followLive -eq $Enabled) { $state }
    } 4000 'lab native viewport'
}

function Measure-FollowLive {
    $before = Set-ObservedFollowLive $true
    $after = Wait-State 'newest ID advances without changing selection while following' {
        $state = Get-NativeViewport
        if ($state.followLive -and ($state.firstIndex -eq 0 -and $state.firstId -gt $before.firstId -or
            $state.lastId -gt $before.lastId -and ($state.scrollableHeight - $state.verticalOffset) -lt $state.viewportHeight) -and
            $state.currentRequestId -eq $before.currentRequestId -and $state.selectedCount -eq $before.selectedCount) { $state }
    } 4000 'lab native viewport'
    $manual = Measure-Scroll 'wheel'
    Wait-State 'manual wheel suspends Follow Live' {
        $state = Get-NativeViewport
        if ($state.inputId -ge $manual.after.inputId -and !$state.followLive) { $state }
    } 4000 'lab native viewport' | Out-Null
    return @{ before = $before; following = $after; manual = $manual.after }
}

function Show-FirstTraffic {
    Invoke-Name 'First'
    Wait-State 'first retained rows reached' {
        $state = Get-NativeViewport
        if ($state -and $state.firstIndex -eq 0) { $state }
    } 4000 'lab native viewport'
}

function Measure-MultiSelection {
    $layout = Wait-Control 'two stable realized requests' {
        $rows = @(Get-MeasuredRows | Where-Object { $null -ne $_.id } | Select-Object -First 2)
        if ($rows.Count -eq 2) { @{ rows = $rows } }
    }
    $first, $second = $layout.rows
    $before = Get-NativeViewport
    Select-TrafficRow $first
    Select-TrafficRow $second -Add
    $after = Wait-State 'both native IDs remain selected after new captures' {
        $state = Get-NativeViewport
        if ($state.projectionVersion -ne $before.projectionVersion -and $state.selectedCount -eq 2 -and
            $state.currentRequestId -eq $second.id -and (Get-Pattern $first.peer $selection $first.path).Current.IsSelected -and
            (Get-Pattern $second.peer $selection $second.path).Current.IsSelected) { $state }
    } 4000 'lab selection and native SelectionItemPattern'
    return @{ selectedIds = @($first.id, $second.id); viewport = $after }
}

function Measure-PendingSelection {
    $path = '/measure/mix-selection-pending/0'
    $box = Get-Pattern (Wait-Control 'TrafficSearch' { Find-Id 'TrafficSearch' }) $value 'TrafficSearch'
    $box.SetValue("path:$path")
    Write-ActionEvent 'InputSent' @{ control = 'TrafficSearch'; method = 'UIA SetValue'; final = "path:$path" }
    $client = Start-Logged (Get-Command curl.exe).Source @('--fail','--silent','--show-error','--max-time','10',
        '--noproxy','sentinel.invalid','--proxy',"http://127.0.0.1:$ProxyPort", "$($originInfo.Urls[0])$path") 'pending-probe'
    try {
        $row = Wait-Control 'independent delayed fixture' {
            Get-MeasuredRows | Where-Object { $_.path -ceq $path -and $null -ne $_.id } | Select-Object -First 1
        }
        Select-TrafficRow $row
        $null = Wait-Inspector $row $false
        Wait-State 'inspector shows Pending on the selected request' { Find-Name 'Pending' } | Out-Null
        Invoke-Control 'InspectorResponseTab' 'Response'
        Invoke-Control 'InspectorBodyTab' 'Body'
        $url = Wait-Inspector $row $true 6500
        if (!$client.WaitForExit(1000) -or $client.ExitCode -ne 0) { throw 'Independent pending client did not receive a successful response.' }
        return @{ selectedId = $row.id; completedInspectorUrl = $url }
    } finally {
        $box.SetValue('')
        Write-ActionEvent 'InputSent' @{ control = 'TrafficSearch'; method = 'UIA SetValue'; final = '' }
    }
}

function Measure-RowOrder {
    $before = Wait-State 'native row order before ID sort' { Get-NativeViewport } 4000 'lab native viewport'
    Invoke-Control 'TrafficColumnIdHeader' 'ID'
    try {
        $after = Wait-State 'visible native IDs reverse after ID-header sort' {
            $state = Get-NativeViewport
            if ($state.monotonicTicks -gt $before.monotonicTicks -and $state.projectionVersion -ne $before.projectionVersion -and
                $null -ne $state.lastId -and $null -ne $before.lastId -and
                ($before.firstId -gt $before.lastId) -ne ($state.firstId -gt $state.lastId)) { $state }
        } 4000 'lab native viewport'
        return @{ before = $before; after = $after }
    } finally { Invoke-Control 'TrafficColumnIdHeader' 'ID' }
}

function Measure-Horizontal {
    Invoke-Control 'ConfigureTrafficColumns'
    try {
        $width = Get-Pattern (Wait-Control 'TrafficColumnWidth' { Find-Id 'TrafficColumnWidth' }) $value 'TrafficColumnWidth'
        $width.SetValue('800')
        Write-ActionEvent 'InputSent' @{ control = 'TrafficColumnWidth'; method = 'UIA SetValue'; width = 800 }
        Invoke-Name 'Set width'
        $surface = Wait-Control 'TrafficColumnScroll' { Find-Id 'TrafficColumnScroll' }
        $pattern = Get-Pattern $surface $scroll 'TrafficColumnScroll'
        if (!$pattern.Current.HorizontallyScrollable) {
            throw (New-ObservationError 'ActionNotSupported' 'horizontal-pattern-unavailable' 'No horizontal extent was exposed by the header ScrollPattern at 800 DIP.')
        }
        $before = $pattern.Current.HorizontalScrollPercent
        $pattern.SetScrollPercent(40, [System.Windows.Automation.ScrollPattern]::NoScroll)
        Write-ActionEvent 'InputSent' @{ control = 'TrafficColumnScroll'; method = 'UIA SetScrollPercent'; percent = 40 }
        return Wait-State 'native header horizontal percent changed' {
            $position = $pattern.Current.HorizontalScrollPercent
            if ([Math]::Abs($position - $before) -gt 2) { @{ before = $before; after = $position } }
        }
    } finally {
        Invoke-Name 'Defaults'
        Invoke-Control 'ConfigureTrafficColumns'
    }
}

function Invoke-InteractionSweep {
    $summary.sweepCheckpoints = [ordered]@{}
    $sizes = if ($SweepSize) { $SweepSize } else { 1000, 10000, 50000, 100000 }
    foreach ($size in $sizes) {
        if ($workloads.Count) { Clear-Traffic }
        $prefill = if ($size -eq 100000) { 105000 } else { $size }
        $prefillRate = if ($size -eq 100000) { 350 } else { 500 }
        Invoke-Scenario "sweep-fill-$size" $prefillRate ([int]($prefill / $prefillRate)) { }
        $summary.sweepCheckpoints["$size"] = Wait-Observed "actual $size retained rows before interaction load" { Get-RetentionLabel $size } 15000
        Invoke-Scenario "mix-sweep-$size" 100 40 {
            New-MeasuredAction 'follow-live-then-manual-wheel' 3 { Measure-FollowLive }
            New-MeasuredAction 'page-down' 5 { Measure-Scroll 'page-down' }
            New-MeasuredAction 'page-up' 7 { Measure-Scroll 'page-up' }
            New-MeasuredAction 'vertical-scrollbar-seek' 9 {
                if ($size -eq 100000) { Measure-Anchor 40 } else { Measure-Scroll 'seek' }
            }
            New-MeasuredAction 'vertical-scrollbar-drag' 11 { Measure-Scroll 'drag' }
            New-MeasuredAction 'native-end' 13 { Measure-Scroll 'end' }
            New-MeasuredAction 'native-home' 15 { Measure-Scroll 'home' }
            New-MeasuredAction 'sort-by-id' 17 { Measure-RowOrder }
            New-MeasuredAction 'domain-change' 19 { Measure-Domain $authorities[0] }
            New-MeasuredAction 'domain-reset' 21 { Reset-Domain }
            New-MeasuredAction 'filter-projection' 23 { Measure-Filters }
            New-MeasuredAction 'multiple-request-selection' 25 { Measure-MultiSelection }
            New-MeasuredAction 'native-arrow-navigation' 27 { Measure-ArrowNavigation }
            if ($size -eq 100000) { New-MeasuredAction 'horizontal-header-pan' 29 { Measure-Horizontal } }
        }
    }
}

function Invoke-SelectionBurst {
    Invoke-Scenario 'mix-selection' 100 45 {
        New-MeasuredAction 'pending-selection-through-completion' 2 { Measure-PendingSelection }
        New-MeasuredAction 'selection-100-distinct-stable-ids' 8 {
            $null = Set-ObservedFollowLive $false
            $null = Show-FirstTraffic
            Measure-Selection 100 -MixedOnly
        }
    }
}

function Find-DialogButton($Dialog, [bool]$Confirm) {
    $id = if ($Confirm) { '1' } else { '2' }
    $condition = [System.Windows.Automation.AndCondition]::new([System.Windows.Automation.Condition[]]@(
        [System.Windows.Automation.PropertyCondition]::new($a::AutomationIdProperty, $id),
        [System.Windows.Automation.PropertyCondition]::new($a::ClassNameProperty, 'Button')))
    return $Dialog.FindFirst($scope::Descendants, $condition)
}

function Find-OwnedSaveDialog {
    Assert-RunActive
    foreach ($handle in [ProxyGuyHarDialogNative]::OwnedWindows($script:workspaceHandle)) {
        try {
            $root = $a::FromHandle($handle)
            if ($root.Current.ClassName -cne '#32770') { continue }
            $field = Get-SaveFileName $root
            $button = Find-DialogButton $root $true
            if ($field -and $button) { return @{ handle = $handle; root = $root; field = $field; save = $button } }
        } catch [System.Windows.Automation.ElementNotAvailableException] { }
    }
}

function Get-SaveFileName($Dialog) {
    $field = $null
    foreach ($id in 'FileNameControlHost', '1148') {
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
    $edit = Find-By $field ($a::ClassNameProperty) 'Edit'
    if ($edit) { return $edit }
    $condition = [System.Windows.Automation.PropertyCondition]::new($a::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
    return $field.FindFirst($scope::Descendants, $condition)
}

function Measure-Export([string]$FileName = 'during-capture.har') {
    $path = Join-Path $out $FileName
    $dialog = $null
    if (!(Find-Control 'WorkspaceSessionHar' 'Session HAR')) { Invoke-Control 'WorkspaceToolsButton' 'Tools' }
    try {
        Invoke-Control 'WorkspaceSessionHar' 'Session HAR'
        # A capacity snapshot stages orders of magnitude more data than the 2,500-request picker proof.
        $pickerBudget = if ($script:measurement.scenario -eq 'sustained' -and $retentionLimit -eq 100000) { 25000 } else { 8000 }
        $dialog = Wait-Control 'ProxyGuy-owned native Save As dialog and file-name control' { Find-OwnedSaveDialog } $pickerBudget
        $pattern = $null
        if ($dialog.field.TryGetCurrentPattern($value, [ref]$pattern)) {
            $pattern.SetValue($path)
            $readback = $pattern.Current.Value
            $method = 'UIA ValuePattern'
        } else {
            if ([ProxyGuyMeasureWindows]::GetForegroundWindow() -ne $dialog.handle) {
                throw (New-ObservationError 'ActionFailed' 'focus-lost' 'Owned Save As dialog is not foreground; native input was not sent.')
            }
            $edit = [IntPtr]$dialog.field.Current.NativeWindowHandle
            [ProxyGuyHarDialogNative]::SetFileName($script:workspaceHandle, $dialog.handle, $edit, $path)
            $readback = [ProxyGuyHarDialogNative]::ReadFileName($script:workspaceHandle, $dialog.handle, $edit, $path.Length + 2)
            $method = 'Win32 owned picker WM_SETTEXT'
        }
        Write-ActionEvent 'InputSent' @{ control = 'native Save As file name'; method = $method }
        if ($readback -cne $path) { throw (New-ObservationError 'ActionFailed' 'picker-value-not-confirmed' 'Native picker file-name readback did not match the isolated path.') }
        Write-ActionEvent 'StateObserved' @{ source = $method; state = 'native Save As destination read back' }
        $pattern = $null
        if ($dialog.save.TryGetCurrentPattern($invoke, [ref]$pattern)) {
            Send-Invoke $dialog.save 'native Save button'
        } else {
            [ProxyGuyHarDialogNative]::Click($script:workspaceHandle, $dialog.handle, [IntPtr]$dialog.save.Current.NativeWindowHandle)
            Write-ActionEvent 'InputSent' @{ control = 'native Save button'; method = 'Win32 owned picker BM_CLICK' }
        }
        Wait-State 'picker closed and completed HAR file can be opened exclusively' {
            if ([ProxyGuyHarDialogNative]::OwnedWindows($script:workspaceHandle) -contains $dialog.handle) { return }
            if (![IO.File]::Exists($path)) { return }
            try { $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None) }
            catch [IO.IOException] { return }
            try { $stream.Length -gt 0 } finally { $stream.Dispose() }
        } 8000 'Win32 window and filesystem' | Out-Null
        $artifact = @{ artifact = $path; bytes = (Get-Item -LiteralPath $path).Length; scenario = $script:measurement.scenario }
        $exports.Add($artifact)
        return $artifact
    } catch {
        $failure = $_
        Watch-Cleanup {
            $prepared = [bool](Find-Name 'Choose where to save the HAR file.')
            $owned = @([ProxyGuyHarDialogNative]::OwnedWindows($script:workspaceHandle) | ForEach-Object { $_.ToInt64() })
            Write-Harness 'PickerDiagnostic' @{ prepared = $prepared; visibleOwnedHwnds = $owned; foregroundHwnd = [ProxyGuyMeasureWindows]::GetForegroundWindow().ToInt64() }
        }
        throw $failure
    } finally {
        Watch-Cleanup {
            if ($dialog -and [ProxyGuyHarDialogNative]::OwnedWindows($script:workspaceHandle) -contains $dialog.handle) {
                [ProxyGuyHarDialogNative]::Dismiss($script:workspaceHandle, $dialog.handle)
            }
            $tools = Find-Control 'WorkspaceToolsButton' 'Tools'
            if ($tools -and (Find-Control 'WorkspaceSessionHar' 'Session HAR')) { (Get-Pattern $tools $invoke 'Tools').Invoke() }
        }
    }
}

function Measure-Clear {
    $before = (Wait-Control 'request before Clear' { Get-MeasuredRows | Select-Object -First 1 }).path
    Clear-Traffic
    Wait-State 'old request evicted while new requests arrive' {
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
        $runnerRole = if ($PerformanceOnly) { 'runner' } else { 'uia' }
        foreach ($role in 'app', 'origin', 'generator', $runnerRole, 'watchdog', 'sampler') {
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
    $scheduled = @()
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
        $runnerRole = if ($PerformanceOnly) { 'runner' } else { 'uia' }
        $rolePids = @("app:$(Format-Identity $identities.app)", "origin:$(Format-Identity $identities.origin)",
            "generator:$(Format-Identity $identities[$generatorRole])", "$($runnerRole):$(Format-Identity $identities.runner)",
            "watchdog:$(Format-Identity $identities.watchdog)", 'sampler:self')
        if ($counters -and !$counters.HasExited) { $rolePids += "external-counters:$(Format-Identity $identities['external-counters'])" }
        $sampler = Start-Logged $dotnet (@($harness, 'sample', (Join-Path $folder 'processes.csv'), $sampleStop) + $rolePids) $samplerRole
        Write-Harness 'ScenarioStarted' @{ scenario = $Name; rate = $Rate; seconds = $Seconds; window = $scenarioWindow }
        Write-Host "$Name`: $Rate req/s for ${Seconds}s, generator PID $($generator.Id)"
        if (!$PerformanceOnly -and $Interactions) {
            $scheduled = @(& $Interactions)
            foreach ($item in $scheduled) {
                $script:activeAction = $item
                Write-ActionEvent 'ActionScheduled' $null
            }
            $script:activeAction = $null
            foreach ($item in $scheduled) { Invoke-Measured $item }
        }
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
        foreach ($item in $scheduled) {
            if (!$item.terminal) {
                $script:activeAction = $item
                Write-ActionEvent 'ActionFailed' @{ category = 'not-started-run-aborted'; reason = 'Run ended before this scheduled action.' }
            }
        }
        $script:activeAction = $null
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
    if (!$PerformanceOnly) {
        $exactRetention = if ($Name -in @('A-100', 'B-500', 'lab-proof', 'lab-har', 'sustained')) { [Math]::Min([int]$result.started, $retentionLimit) }
        try {
            $drained = Wait-Observed 'idle capture and expected retained request count after load' {
                $counts = Get-WorkspaceCounts
                if ($counts -and $counts.active -eq 0 -and ($null -eq $exactRetention -or $counts.retained -eq $exactRetention)) { $counts }
            }
            $result | Add-Member -NotePropertyName 'uiAfterDrain' -NotePropertyValue $drained
        } catch {
            $result | Add-Member -NotePropertyName 'uiAfterDrainIssue' -NotePropertyValue $_.Exception.Message
            $uiProblems.Add("$Name drain: $($_.Exception.Message)")
        }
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
            $at = 5 + 60 * $minute
            New-MeasuredAction 'sustained-domain' $at { param($authority) Measure-Domain $authority } ($authorities[$minute % $authorities.Count])
            New-MeasuredAction 'sustained-domain-reset' $at { Reset-Domain }
            New-MeasuredAction 'sustained-filter' $at { Measure-Filters }
            New-MeasuredAction 'sustained-scroll' $at { Measure-Scroll 'seek' }
            New-MeasuredAction 'sustained-selection' $at { Measure-Selection }
            if (!$ProveLab -and !$Smoke -and !$SkipExport -and $retentionLimit -eq 100000 -and ($minute + 1) % 15 -eq 0) {
                New-MeasuredAction 'sustained-session-har' $at { param($file) Measure-Export $file } ("sustained-{0:0000}.har" -f ($minute + 1))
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
    Invoke-Control 'WorkspaceListenerButton' 'Start proxy'
    Wait-Observed 'listener running' { (Find-Control 'WorkspaceListenerButton' 'Stop proxy').Current.Name -ceq 'Stop proxy' } | Out-Null
    Wait-Observed "manual loopback listener on $ProxyPort" {
        $status = Find-Id 'WorkspaceStatus'
        $status -and $status.Current.Name -like "*127.0.0.1:$ProxyPort*Manual proxy*"
    } | Out-Null
}

function Stop-Listener {
    Invoke-Control 'WorkspaceListenerButton' 'Stop proxy'
    Wait-Observed 'listener stopped' { (Find-Control 'WorkspaceListenerButton' 'Start proxy').Current.Name -ceq 'Start proxy' } | Out-Null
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
    if ($PerformanceOnly -or ($FilterAt100k -and $Scenario -eq 'None' -and !$labRequested)) {
        $launch.EnvironmentVariables.Remove('PROXYGUY_VIEWPORT_PATH')
    } else {
        $launch.EnvironmentVariables['PROXYGUY_VIEWPORT_PATH'] = $viewportLog
    }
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
    $ownerPid = [uint32]0
    $script:workspaceThread = [ProxyGuyMeasureWindows]::GetWindowThreadProcessId($handle, [ref]$ownerPid)
    if (!$script:workspaceThread -or $ownerPid -ne $process.Id) { throw 'The original WinUI HWND did not belong to the launched process.' }
    $script:window = $a::FromHandle($handle)
    $script:workspaceHandle = $handle
    $script:workspaceRuntime = $script:window.GetRuntimeId() -join ':'
    Assert-WorkspaceRoot $script:window
    $bounds = $script:window.Current.BoundingRectangle
    $summary.window = @{ x = $bounds.X; y = $bounds.Y; width = $bounds.Width; height = $bounds.Height
        hwnd = $handle.ToInt64(); threadId = $script:workspaceThread; runtimeId = $script:workspaceRuntime }
    if ($DotnetCountersPath) {
        $counters = Start-Logged $DotnetCountersPath @('collect', '--process-id', "$($process.Id)", '--refresh-interval', '1', '--format', 'csv', `
            '--counters', 'System.Runtime[gc-heap-size,alloc-rate,gen-0-gc-count,gen-1-gc-count,gen-2-gc-count]', '--output', (Join-Path $out 'runtime-counters.csv')) 'external-counters'
        $summary.externalCounters = 'launched; no samples confirmed yet'
    }
    Wait-Observed 'Start proxy button enabled' { (Find-Control 'WorkspaceListenerButton' 'Start proxy').Current.IsEnabled } 15000 | Out-Null
    Prove-ManualListener
    if (!$PerformanceOnly -and $Scenario -in @('All','A')) {
        $preflightPath = Invoke-CycleProbe 'preflight' 0
        Wait-Observed 'preflight request rendered in WinUI' { Find-Name $preflightPath } | Out-Null
        Clear-Traffic
    }
    $authorities = @($originInfo.Urls | ForEach-Object { ([Uri]$_).Authority })

    if ($Scenario -in @('All','A')) {
        Invoke-Scenario 'A-100' 100 $(if ($Smoke) { 8 } else { 60 }) {
            New-MeasuredAction 'rapid-filter' 0.5 { Measure-Filters }
            New-MeasuredAction 'domain-first' 0.5 { Measure-Domain $authorities[0] }
            New-MeasuredAction 'domain-second' 0.5 { Measure-Domain $authorities[1] }
            New-MeasuredAction 'domain-all' 0.5 { Reset-Domain }
            New-MeasuredAction 'json-request-selection-burst' 0.5 { Measure-Selection }
            New-MeasuredAction 'scroll-large-increment' 0.5 { Measure-Scroll 'pattern' }
            New-MeasuredAction 'theme-dark' 0.5 { Set-BenchTheme 'Dark' }
            if (!$Smoke -and !$SkipExport) {
                New-MeasuredAction 'session-har-export' 30 { Measure-Export }
            }
            New-MeasuredAction 'theme-light' 0.5 { Set-BenchTheme 'Light' }
        }
    }
    if ($Scenario -in @('All','B')) {
        if (!$PerformanceOnly -and $Scenario -eq 'All') { Clear-Traffic }
        Invoke-Scenario 'B-500' 500 $(if ($Smoke) { 8 } else { 30 }) {
            foreach ($fraction in 0.1, 0.3, 0.5, 0.7) {
                $at = $fraction * $Seconds
                New-MeasuredAction 'rapid-filter' $at { Measure-Filters }
                New-MeasuredAction 'json-request-selection-burst' $at { Measure-Selection }
                New-MeasuredAction 'scroll-large-increment' $at { Measure-Scroll 'pattern' }
            }
        }
    }
    if ($Scenario -in @('All','C')) {
        if (!$PerformanceOnly -and $Scenario -eq 'All') { Clear-Traffic }
        Invoke-Scenario 'C-1000' 1000 $(if ($Smoke) { 4 } else { 10 }) {
            New-MeasuredAction 'clear-and-repopulate' (0.7 * $Seconds) { Measure-Clear }
        }
    }

    if ($ScrollAtCapacity) {
        if ($workloads.Count -gt 0) { Clear-Traffic }
        Invoke-Scenario 'prefill-50k' 500 110 { }
        $retention = Wait-Observed 'actual 50,000 retained rows' { Get-RetentionLabel 50000 } 15000
        $summary.retentionBeforeScroll = $retention
        Invoke-Scenario 'scroll-50k' 100 $(if ($Smoke) { 8 } else { 20 }) {
            foreach ($fraction in 0.15, 0.4, 0.65, 0.8) {
                New-MeasuredAction '50k-scroll' ($fraction * $Seconds) {
                    $count = Get-RetentionLabel 50000
                    if (!$count) { throw 'The UI did not report 50,000 retained requests.' }
                    @{ retained = $count; scroll = (Measure-Scroll 'seek') }
                }
            }
        }
        if ($VerifyScrollAnchor) {
            Invoke-Scenario 'anchor-50k' 100 20 {
                New-MeasuredAction '50k-anchor-35pct' 2 { Measure-Anchor 35 }
                New-MeasuredAction '50k-anchor-65pct' 11 { Measure-Anchor 65 }
            }
        }
    }

    if ($FilterAt100k) {
        if (!$PerformanceOnly -and $workloads.Count -gt 0) { Clear-Traffic }
        Invoke-Scenario 'prefill-100k' 500 210 { }
        if (!$PerformanceOnly) {
            $summary.retentionBeforeFilter = Wait-Observed 'actual 100,000 retained rows' { Get-RetentionLabel 100000 } 15000
        }
        $name = if ($PerformanceOnly) { 'capture-100k' } else { 'filter-100k' }
        Invoke-Scenario $name 100 $(if ($Smoke) { 8 } else { 30 }) {
            foreach ($fraction in 0.05, 0.25, 0.45, 0.65, 0.8) {
                New-MeasuredAction '100k-filter' ($fraction * $Seconds) {
                    $count = Get-RetentionLabel 100000
                    if (!$count) { throw 'The UI did not report 100,000 retained requests.' }
                    @{ retained = $count; filter = (Measure-Filters) }
                }
            }
        }
    }

    if ($InteractionSweep) { Invoke-InteractionSweep }
    if ($SelectionBurst) { Invoke-SelectionBurst }

    if ($ProveHar) {
        Invoke-Scenario 'lab-har' 100 25 {
            New-MeasuredAction 'session-har-export' 6 { Measure-Export }
        }
    }

    if ($labRequested) {
        if (!$PerformanceOnly -and $workloads.Count -gt 0) { Clear-Traffic }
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
            Invoke-Control 'WorkspaceRecordingButton' 'Pause recording'
            Wait-Observed 'recording paused' { Find-Name 'Resume recording' } | Out-Null
            $during = Invoke-CycleProbe $tag 1
            Invoke-Control 'WorkspaceRecordingButton' 'Resume recording'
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

    $failures = @($workloads | Where-Object {
        !$_.validWindow -or $_.unsent -ne 0 -or $_.clientErrors -ne 0 -or $_.validated -ne $_.started -or $_.originArrivals -ne $_.started
    })
    if ($failures.Count) {
        $summary.transportStatus = 'failed'
        throw "Load was incomplete or inconsistent in: $($failures.scenario -join ', '). See exact summaries at $out."
    }
    if ($workloads.Count -or $summary.cyclesVerified) { $summary.transportStatus = 'verified' }
    $summary.exports = @(
        foreach ($artifact in $exports) {
            $file = [IO.Path]::GetFileName($artifact.artifact)
            $verifyRole = "verify-$file"
            $verifier = Start-Logged $dotnet @($harness, 'verify-har', $artifact.artifact, $originPath) $verifyRole
            if (!$verifier.WaitForExit(30000) -or $verifier.ExitCode -ne 0) {
                $uiProblems.Add("Independent HAR parser failed for $file; see $verifyRole.stderr.log.")
                continue
            }
            $entryCount = [int](Get-Content -LiteralPath (Join-Path $out "$verifyRole.stdout.log") -Raw)
            $artifact.entries = $entryCount
            if ($file -eq 'during-capture.har') { $summary.exportEntries = $entryCount }
            $artifact
        }
    )
    if ($summary.exportRequested -and !$summary.exports.Count) { $uiProblems.Add('No capture-under-load HAR was verified.') }
    $unverifiedActions = @($actionStates.Keys | Where-Object { $_ -ne 'ActionCompleted' })
    $summary.interactionStatus = if ($PerformanceOnly) { 'not-requested' }
        elseif ($uiProblems.Count -or $unverifiedActions.Count) { 'unverified' } else { 'verified' }
    if ($summary.interactionStatus -eq 'unverified') {
        throw "UI/export evidence incomplete (terminal states: $($unverifiedActions -join ', '); additional issues: $($uiProblems.Count)). See run.json and $uiLog."
    }
    Assert-RunActive
    $workloadsVerified = $true
} catch {
    $summary.error = $_.Exception.Message
    if ($summary.transportStatus -ne 'verified') { Signal-RunAbort $summary.error }
    throw
} finally {
    try {
        if (!$workloadsVerified) {
            if (!$summary.error) { $summary.error = 'Run interrupted before workload verification.' }
            if ($summary.transportStatus -ne 'verified') { Watch-Cleanup { Signal-RunAbort $summary.error } }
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
        if (Test-Path -LiteralPath $viewportLog) { $summary.viewportTelemetry = 'viewport.jsonl' }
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
        if ($script:viewportReader) { $script:viewportReader.Dispose() }
        if ($abort) { $abort.Dispose() }
        if ($leaseHeld) { $lease.ReleaseMutex() }
        if ($lease) { $lease.Dispose() }
    }
}

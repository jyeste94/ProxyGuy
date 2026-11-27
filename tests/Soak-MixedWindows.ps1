# Run in Windows PowerShell on an unlocked test desktop. Prompts occur between timed phases.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$App,
    [Parameter(Mandatory)][string]$Fixture,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(1024,65535)][int]$ProxyPort = 19324,
    [ValidateRange(15,3600)][int]$TrafficSeconds = 1200,
    [ValidateRange(5,3600)][int]$IdleSeconds = 600
)
$ErrorActionPreference = 'Stop'
$App = (Resolve-Path -LiteralPath $App).Path
$Fixture = (Resolve-Path -LiteralPath $Fixture).Path
$marker = Join-Path (Split-Path $App) 'ProxyGuy.Validation'
if ((Get-Content -Raw -LiteralPath $marker).Trim() -ne 'local-only-v1' -or (Get-Process ProxyGuy -ErrorAction SilentlyContinue)) {
    throw 'Use a dedicated validation build and desktop without another ProxyGuy.'
}
if (Test-Path -LiteralPath $OutputDirectory) { throw 'OutputDirectory must not exist.' }
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$profile = (New-Item -ItemType Directory -Path (Join-Path $out profile)).FullName
$settings = @{ Version = 1; Workspace = @{ Port = $ProxyPort; TakeOverSystemProxy = $false; RetentionLimit = 100000 } }
$settings | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $profile 'settings.json') -Encoding ASCII
$manifest = Join-Path $out 'origin.json'
$pem = Join-Path $out 'proxy-public.pem'
$launch = [Diagnostics.ProcessStartInfo]::new($App)
$launch.UseShellExecute = $false
$launch.EnvironmentVariables['PROXYGUY_VALIDATION_DIR'] = $profile
$launch.EnvironmentVariables['PROXYGUY_RUN_ID'] = [guid]::NewGuid().ToString()
$launch.EnvironmentVariables['PROXYGUY_LIFECYCLE_PATH'] = (Join-Path $out 'lifecycle.jsonl')
$launch.EnvironmentVariables['PROXYGUY_METRICS_PATH'] = (Join-Path $out 'app-metrics.jsonl')
$launch.EnvironmentVariables.Remove('PROXYGUY_VIEWPORT_PATH')
$process = $null
$origin = $null
$batch = 0
$opts = @('--silent','--show-error','--max-time','10','--noproxy','proxyguy-invalid.test','--proxy',"http://127.0.0.1:$ProxyPort")

function Write-Phase([string]$Name, [bool]$Listening) {
    $process.Refresh()
    if ($process.HasExited) { throw "Original process $($process.Id) exited ($($process.ExitCode))." }
    $sockets = @(Get-NetTCPConnection -State Listen -LocalPort $ProxyPort -ErrorAction SilentlyContinue)
    if ($Listening) {
        if ($sockets.Count -ne 1 -or $sockets[0].OwningProcess -ne $process.Id -or $sockets[0].LocalAddress -ne '127.0.0.1') {
            throw "Expected exactly one loopback listener owned by PID $($process.Id) in $Name."
        }
    } elseif ($sockets.Count) { throw "Expected the port released in $Name." }
    @{ time = [DateTime]::UtcNow.ToString('o'); phase = $Name; processId = $process.Id;
       processStart = $process.StartTime.ToUniversalTime().ToString('o'); listening = $Listening; completedBatches = $script:batch } |
        ConvertTo-Json -Compress | Add-Content -LiteralPath (Join-Path $out 'phases.jsonl') -Encoding ASCII
}

try {
    $probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $ProxyPort)
    try { $probe.Start() } finally { $probe.Stop() }
    $origin = Start-Process dotnet -ArgumentList "`"$Fixture`" manual-origin `"$manifest`"" -PassThru -WindowStyle Hidden
    for ($i = 0; $i -lt 100 -and !(Test-Path -LiteralPath $manifest); ++$i) { Start-Sleep -Milliseconds 100 }
    $http = (Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json).Http
    $ip = "http://127.0.0.1:$http/acceptance"
    $local = "http://localhost:$http/acceptance"
    $process = [Diagnostics.Process]::Start($launch)
    $null = $process.Handle
    $null = Read-Host "Start the manual proxy. Add only an exact localhost rule with origin CA '$manifest.origin.cer'. Export the public ProxyGuy CA to '$pem'. Do not install trust. Press Enter when done"
    $actions = @('review inspector bodies and select domains', 'Pause then Resume; compare forwarding and capture',
                 'Clear with confirmation; verify counters and selection', 'open and send loopback Composer, then export and inspect a redacted HAR')
    for ($block = 0; $block -lt 4; ++$block) {
        $phase = "block-$($block+1)"
        Write-Phase "$phase-traffic-start" $true
        Write-Host "$phase active: $($actions[$block]); keep the listener running. Observe and record the outcome separately."
        & dotnet $Fixture captured $manifest $pem $ProxyPort | Tee-Object -FilePath (Join-Path $out 'tls.log') -Append
        if ($LASTEXITCODE -ne 0) { throw "TLS client failed in $phase." }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while ($timer.Elapsed.TotalSeconds -lt $TrafficSeconds) {
            $round = [Diagnostics.Stopwatch]::StartNew()
            ++$script:batch
            # Distribute output without downloading app data to disk. curl expands the local numeric URL range.
            $codes = @(& curl.exe @opts --parallel --parallel-max 16 -w '%{http_code}\n' --output NUL "$ip/items?batch=$batch&i=[1-100]" `
                --output NUL "$local/gzip" --output NUL "$local/error" --output NUL "$ip/empty" --output NUL "$ip/large")
            if ($LASTEXITCODE -ne 0 -or $codes.Count -ne 104 -or @($codes | Where-Object { $_ -eq '200' }).Count -ne 102 -or
                @($codes | Where-Object { $_ -eq '503' }).Count -ne 1 -or @($codes | Where-Object { $_ -eq '204' }).Count -ne 1) {
                throw "Unexpected loopback transport in $phase batch $batch (curl=$LASTEXITCODE; responses=$($codes.Count))."
            }
            Write-Phase "$phase-batch-completed" $true
            $remaining = [Math]::Min(10 - $round.Elapsed.TotalSeconds, $TrafficSeconds - $timer.Elapsed.TotalSeconds)
            if ($remaining -gt 0) { Start-Sleep -Milliseconds ([int]($remaining * 1000)) }
        }
        Write-Phase "$phase-idle-start" $true
        $idle = [Diagnostics.Stopwatch]::StartNew()
        while ($idle.Elapsed.TotalSeconds -lt $IdleSeconds) {
            Start-Sleep -Milliseconds ([int](1000 * [Math]::Min(15, $IdleSeconds - $idle.Elapsed.TotalSeconds)))
            Write-Phase "$phase-idle" $true
        }
        $null = Read-Host "Stop proxy in the same window, leaving the application open. Press Enter to verify port release"
        Write-Phase "$phase-stop" $false
        if ($block -lt 3) { $null = Read-Host 'Start proxy again in that window and press Enter' }
    }
    if (!$process.CloseMainWindow() -or !$process.WaitForExit(12000) -or $process.ExitCode -ne 0) {
        throw 'The original workspace did not close normally.'
    }
    Write-Output "Transport and identity phases completed. Review captures, listener IDs in lifecycle.jsonl and manual UI outcomes: $out"
} finally {
    if ($process -and !$process.HasExited) {
        $null = $process.CloseMainWindow()
        if (!$process.WaitForExit(5000)) { $process.Kill(); $process.WaitForExit() }
    }
    if ($origin -and !$origin.HasExited) { $origin.Kill(); $origin.WaitForExit() }
}

# Prepare an unpackaged candidate: framework-dependent .NET, app-local Windows App SDK.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [string]$ExpectedVersion = '2.3.0',
    [string]$PriTools
)
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'Build the Windows candidate on Windows.' }
if (!$PriTools) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (!(Test-Path -LiteralPath $vswhere)) { throw 'Install Visual Studio with the MAUI workload or pass -PriTools.' }
    $visualStudio = & $vswhere -latest -products '*' -property installationPath
    if (!$visualStudio) { throw 'Could not discover a Visual Studio installation. Pass -PriTools.' }
    $PriTools = Get-ChildItem "$visualStudio\MSBuild\Microsoft\VisualStudio" -Filter Microsoft.Build.Packaging.Pri.Tasks.dll -Recurse |
        Select-Object -First 1 -ExpandProperty DirectoryName
}
if (!$PriTools -or !(Test-Path -LiteralPath (Join-Path $PriTools 'Microsoft.Build.Packaging.Pri.Tasks.dll'))) {
    throw 'PRI packaging tools not found. Supply the Visual Studio AppxPackage directory.'
}
$root = Split-Path $PSScriptRoot
$out = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $out) { throw 'Choose a new output directory (never mix files from an earlier build).' }
$app = Join-Path $out 'portable'
$null = New-Item -ItemType Directory $out
& dotnet restore (Join-Path $root 'ProxyGuy.csproj') --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'Locked Windows restore failed.' }
& dotnet publish (Join-Path $root 'ProxyGuy.csproj') -c Release -f net11.0-windows10.0.19041.0 -r win-x64 --no-restore `
    --self-contained false '-p:ProxyGuyValidation=false' "-p:AppxMSBuildToolsPath=$PriTools/" -o $app
if ($LASTEXITCODE -ne 0) { throw 'Windows x64 publish failed.' }
$executable = Join-Path $app 'ProxyGuy.exe'
if (!(Test-Path -LiteralPath $executable) -or (Test-Path -LiteralPath (Join-Path $app 'ProxyGuy.Validation'))) {
    throw 'Candidate is missing ProxyGuy.exe or contains a validation marker.'
}
foreach ($resource in 'ProxyGuy.pri','Microsoft.UI.Xaml.Controls.pri','appicon.ico','Microsoft.WindowsAppRuntime.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $app $resource) -PathType Leaf)) {
        throw "Candidate is missing Windows resource: $resource."
    }
}
$files = Get-ChildItem -LiteralPath $app -Recurse -Force -File | Sort-Object FullName
foreach ($file in $files) {
    if ($file.Name -in 'ProxyGuy.Validation','settings.json','rootCert.protected','.rootCert.lock','system-proxy-lease.json','crash_log.txt' -or
        $file.DirectoryName.Substring($app.Length) -match '[\\/](profile|profiles|sessions|captures|dumps|logs)([\\/]|$)' -or
        $file.Extension -in '.har','.pgsession','.dmp','.etl','.nettrace','.pfx','.p12','.key','.pem','.log','.jsonl') {
        throw "Unexpected private or lab artifact in portable: $($file.Name)"
    }
}
$info = (Get-Item -LiteralPath $executable).VersionInfo
$version = $info.ProductVersion.Split('+')[0]
if ($version -ne $ExpectedVersion -or $info.FileVersion -ne "$ExpectedVersion.0" -or $info.ProductVersion -notmatch '\+[a-f0-9]{40}$') {
    throw "Executable file version is inconsistent with product version: $($info.FileVersion) / $($info.ProductVersion)"
}
$name = "ProxyGuy-$version-win-x64"
$inventory = foreach ($file in $files) {
    [pscustomobject]@{
        Path = $file.FullName.Substring($app.Length + 1).Replace('\','/')
        Bytes = $file.Length
        SHA256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}
$inventory | Export-Csv -LiteralPath (Join-Path $out "$name.inventory.csv") -NoTypeInformation -Encoding UTF8
$zip = Join-Path $out "$name.zip"
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($app, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
$sha = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$zip.sha256" -Encoding ASCII -Value "$sha  $([IO.Path]::GetFileName($zip))"
Set-Content -LiteralPath (Join-Path $out 'README.txt') -Encoding UTF8 -Value @"
ProxyGuy $($info.ProductVersion) - internal Windows x64 candidate, not a public release.
Requires a supported Windows release and .NET 11 Runtime x64. Windows App SDK 2.7 ships app-local.
Clean-machine startup and any additional Windows prerequisites still require validation.
Verify the ZIP SHA-256; extract all files into an empty directory, then compare with the inventory.
Run ProxyGuy.exe from the extracted folder. Use Tools > Test local proxy for authorized loopback traffic.
Do not enable system proxy takeover or install trust for the initial smoke test.
"@
Write-Output "$zip`nSHA-256 $sha"

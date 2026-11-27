# Windows .NET 11 SDK only; no WinUI, certificate trust, Internet Settings writes or WinINet broadcast.
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'This validation requires Windows.' }

$project = Join-Path $PSScriptRoot 'WindowsProxyValidation/WindowsProxyValidation.csproj'
$sandbox = Join-Path ([IO.Path]::GetTempPath()) ('ProxyGuy-LeaseValidation-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($sandbox)
try {
    $bin = Join-Path $sandbox 'bin'
    $obj = Join-Path $sandbox 'obj'
    & dotnet build $project --configuration Release --output $bin "-p:BaseIntermediateOutputPath=$obj/"
    if ($LASTEXITCODE -ne 0) { throw "Validation build failed ($LASTEXITCODE)." }
    & (Join-Path $bin 'WindowsProxyValidation.exe') $sandbox
    if ($LASTEXITCODE -ne 0) { throw "Windows proxy lease validation failed ($LASTEXITCODE)." }
}
finally {
    Remove-Item -LiteralPath $sandbox -Recurse -Force
}

# ProxyGuy

Local desktop HTTP(S) debugging proxy built with .NET 8 MAUI, CommunityToolkit MVVM and Titanium.Web.Proxy. The core workspace runs without a browser or external capture service.

## Requirements and build

- Windows 10/11 x64, .NET 8 SDK, MAUI Windows workload, Visual Studio with **.NET Multi-platform App UI development** and Windows SDK tooling. Unpackaged execution needs **Windows App Runtime 1.5 x64**.
- Mac Catalyst is the default on macOS: .NET 8 SDK, MAUI Mac Catalyst workload and a compatible Xcode. The overhaul was built and exercised on Windows; verify Mac Catalyst separately.

From a Visual Studio Developer PowerShell on Windows:

```powershell
msbuild ProxyGuy.csproj -restore -p:Configuration=Release
.\bin\Release\net8.0-windows10.0.19041.0\win10-x64\ProxyGuy.exe
```

For `dotnet build`, point WindowsAppSDK at Visual Studio’s PRI tooling:

```powershell
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products '*' -property installationPath
$pri = Get-ChildItem "$vs\MSBuild\Microsoft\VisualStudio" -Filter Microsoft.Build.Packaging.Pri.Tasks.dll -Recurse |
    Select-Object -First 1 -ExpandProperty DirectoryName
dotnet build ProxyGuy.csproj -c Release "-p:AppxMSBuildToolsPath=$pri/"
```

On macOS: `dotnet build ProxyGuy.csproj -c Release -f net8.0-maccatalyst` (add `-t:Run` to launch).

### Install a Windows release

Extract `ProxyGuy-win10-x64.zip` into a local directory. Install the .NET 8 Desktop Runtime and Windows App Runtime 1.5 x64 if missing, then run `ProxyGuy.exe` from the extracted directory. Keep the companion files with it. No proxy settings or certificate trust change merely by opening the app.

## Use

1. Click **Start proxy**. The default endpoint is `127.0.0.1:9090`; change the port in **Settings** while stopped. Traffic is only routed to ProxyGuy when a client is configured for it. Windows system-wide proxy takeover is optional and off by default.
2. Point an authorized development client at the loopback endpoint. For a local origin on port 5000: `curl --noproxy sentinel.invalid --proxy http://127.0.0.1:9090 http://127.0.0.1:5000/health`.
3. Select a source or authority and combine filters such as `method:POST status:5xx` or `duration:>500ms size:>100kb`. The sidebar’s search only filters sources. Use **Pause recording** to stop adding rows without interrupting forwarding.
4. Select an exchange for headers, query, cookies, body, raw text and timing. Use the row context menu for Composer, cURL, pins and exports. In **Tools**, select export scope or comparison and manage explicit session files.
5. Select **Stop proxy** when done. If Windows takeover was enabled, ProxyGuy restores the settings it owned. After an unexpected exit, reopen ProxyGuy to recover its orphaned lease. It does not overwrite detected external changes.

![ProxyGuy capturing six synthetic HTTP exchanges on Windows](docs/screenshots/proxyguy-capture.png)

[Empty workspace](docs/screenshots/proxyguy-empty.png) · [Dark theme and JSON inspector](docs/screenshots/proxyguy-dark-inspector.png)

### Authorized HTTPS

Start ProxyGuy to generate its protected local CA. Open **Tools → Root certificate**, review the fingerprint, then export or install the **public certificate** explicitly. Add the exact authorized host under **SSL proxying**. Without an enabled matching rule, HTTPS remains an encrypted CONNECT tunnel. Do not disable certificate validation or bypass certificate pinning. See [security and recovery](docs/SECURITY.md).

## Design and limits

Snapshots flow from the Titanium adapter to an indexed, bounded, in-memory session. The UI receives coalesced revisions; bodies that can safely be buffered are loaded on demand and larger captured bodies are cached locally. Preferences and bodies use separate storage. Tool errors surface in the status bar or tool screen; diagnostics include the last UI apply duration, body disk use and coalesced revisions.

This engine version does not provide full protocol/wire fidelity. Chunked, compressed, unknown-length and oversized bodies are forwarded without capture. No HTTP/2 inspection, WebSocket frame viewer, active HTML preview or LAN exposure is advertised. HAR redaction still keeps URL paths; review files for secrets before sharing.

- [Audit and implementation map](docs/PROXYGUY-2-AUDIT.md)
- [Architecture](docs/ARCHITECTURE.md) · [Capture](docs/CAPTURE-PIPELINE.md) · [Desktop UX](docs/UI-DESIGN-SYSTEM.md)
- [Tests and smoke test](docs/TESTING.md) · [Measured results](docs/PERFORMANCE.md) · [Changelog](docs/PROXYGUY-2-CHANGELOG.md)

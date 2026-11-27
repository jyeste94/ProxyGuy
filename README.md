# ProxyGuy

Local desktop HTTP(S) debugging proxy built with .NET 11, MAUI 11, CommunityToolkit MVVM and Titanium.Web.Proxy. The core workspace runs without a browser or external capture service. **2.3.0 is an internal Windows x64 candidate, not a public release.**

## Requirements and build

- Supported Windows x64, .NET SDK **11.0.100** and workload set **11.0.100.1**, Visual Studio with **.NET Multi-platform App UI development** and Windows/PRI tooling. The portable needs **.NET 11 Runtime x64** and carries **Windows App SDK 2.7** app-local; guest startup has not been verified.
- Mac Catalyst remains the default on macOS: install the matching workload and Xcode. Mac Catalyst and mobile targets were not validated on this Windows host.

From the repo root on Windows:

```powershell
dotnet workload install maui-windows --configfile NuGet.Config
dotnet restore ProxyGuy.sln --locked-mode
.\scripts\Build-WindowsCandidate.ps1 -OutputDirectory artifacts/ProxyGuy-2.3.0-win-x64
```

For `dotnet build`, point WindowsAppSDK at Visual Studio’s PRI tooling:

```powershell
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products '*' -property installationPath
$pri = Get-ChildItem "$vs\MSBuild\Microsoft\VisualStudio" -Filter Microsoft.Build.Packaging.Pri.Tasks.dll -Recurse |
    Select-Object -First 1 -ExpandProperty DirectoryName
dotnet build ProxyGuy.csproj -c Release "-p:AppxMSBuildToolsPath=$pri/"
```

On macOS: `dotnet build ProxyGuy.csproj -c Release -f net11.0-maccatalyst`. See [platform and tooling details](docs/DOTNET-MIGRATION.md).

### Evaluate the Windows portable

The local Windows x64 2.3.0 candidate is **framework-dependent**: use `artifacts/ProxyGuy-2.3.0-win-x64/portable/ProxyGuy.exe` or verify and extract the complete ZIP. Opening the app does not acquire the system proxy or install certificate trust; an orphaned lease is recovered. **Tools → About** shows build, commit, framework, runtime, architecture and engine. See [validation limits](docs/PROXYGUY-2.3-QUALITY-REPORT.md), [rollback](docs/CONFIGURATION-MIGRATION.md), and the [release checklist](docs/RELEASE-CHECKLIST.md).

## Use

1. Click **Start proxy**. The default endpoint is `127.0.0.1:9090`; change the port in **Settings** while stopped. Traffic is only routed to ProxyGuy when a client is configured for it. Windows system-wide proxy takeover is optional and off by default.
2. Point an authorized development client at the loopback endpoint. For a local origin on port 5000: `curl --noproxy sentinel.invalid --proxy http://127.0.0.1:9090 http://127.0.0.1:5000/health`.
3. Select a source or authority and combine filters such as `method:POST status:5xx` or `duration:>500ms size:>100kb`. The sidebar’s search only filters sources. Use **Pause recording** to stop adding rows without interrupting forwarding.
4. Select an exchange for headers, query, cookies, body, raw text and timing. Use the row context menu for Composer, cURL, pins and exports. In **Tools**, select export scope or comparison and manage explicit session files.
5. Select **Stop proxy** when done. If Windows takeover was enabled, ProxyGuy restores the settings it owned. After an unexpected exit, reopen ProxyGuy to recover its orphaned lease. It does not overwrite detected external changes.
6. Use **Help** for setup guidance or **Tools → Test local proxy** to generate one request against an ephemeral loopback origin. **Structure** browses exact host and encoded path segments without merging exchanges.

![ProxyGuy 2.3 inspecting a loopback JSON response in WinUI](docs/screenshots/v2.3/json-code.png)

[Dark workspace](docs/screenshots/v2.2.1/proxyguy-dark-inspector.png) · [Structure view](docs/screenshots/v2.2.1/url-structure.png) · Historical screenshots: [2.2](docs/screenshots/v2.2/) and [2.1](docs/screenshots/v2.1/)

[2.3 dark workspace](docs/screenshots/v2.3/proxyguy-dark-inspector.png) · [2.3 Structure](docs/screenshots/v2.3/url-structure.png) · [2.3 HTTPS](docs/screenshots/v2.3/https-upgrade.png)

### Authorized HTTPS

Start ProxyGuy to generate its protected local CA. In **Tools → Root certificate**, review the fingerprint and export or install only the **public certificate**. Add the exact authorized host under **SSL proxying**. A development origin that uses a private CA can use **Trust origin CA…** on one exact rule, without adding any Windows root trust. With no enabled match, HTTPS remains an encrypted CONNECT tunnel. Do not disable validation or bypass pinning. See [HTTPS validation](docs/HTTPS-VALIDATION.md) and [security and recovery](docs/SECURITY.md).

## Design and limits

Snapshots flow from the Titanium adapter into an indexed, bounded session. HTTP/1 payloads are observed as forwarded, with separate encoded and decoded limits for bodies, local storage quotas and lazy inspection. The WinUI CodeViewer displays literal text with syntax colors, line numbers, folding, and paged previews. macOS uses a basic read-only editor.

On Windows, the request viewport binds IDs and constructs row models only for realized rows or explicit inspection. The retained history is independent of the row cache; URL Structure updates incrementally. See [data virtualization](docs/DATA-VIRTUALIZATION.md).

No HTTP/2 inspection, WebSocket frames, exact HTTP wire/framing, active HTML preview, or LAN exposure is advertised. For encodings and lifecycle limits see [body capture](docs/BODY-CAPTURE.md). HAR redaction keeps URL paths; review files for secrets before sharing.

- [Audit and implementation map](docs/PROXYGUY-2-AUDIT.md)
- [Architecture](docs/ARCHITECTURE.md) · [Capture](docs/CAPTURE-PIPELINE.md) · [Desktop UX](docs/UI-DESIGN-SYSTEM.md)
- [Tests and smoke test](docs/TESTING.md) · [Measured results](docs/PERFORMANCE.md) · [Changelog](docs/PROXYGUY-2-CHANGELOG.md)
- [2.1 quality report](docs/PROXYGUY-2.1-QUALITY-REPORT.md) · [Real WinUI load measurements](docs/UI-PERFORMANCE.md)
- [2.2 quality and release gates](docs/PROXYGUY-2.2-QUALITY-REPORT.md) · [2.1 vs. 2.2 measurements](docs/PROXYGUY-2.2-PERFORMANCE.md) · [Soak protocol](docs/SOAK-TESTING.md)
- [2.2.1 quality and gates](docs/PROXYGUY-2.2.1-QUALITY-REPORT.md) · [Scroll and selection](docs/SCROLL-AND-SELECTION-VALIDATION.md) · [Representative filters](docs/FILTER-VALIDATION.md) · [15–20 minute local walkthrough](docs/MANUAL-ACCEPTANCE-TEST.md)

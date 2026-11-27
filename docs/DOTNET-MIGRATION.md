# Compilar ProxyGuy 2.3

Instalar SDK estable **11.0.100 x64** y workload fijado **11.0.100.1**. `global.json` no permite sustitución silenciosa; actualizar ambos pines al revisar servicing. No se necesita quitar .NET 8 o 10. En Windows se utilizó Visual Studio 2026 con herramientas MAUI/PRI (`Microsoft.Build.Packaging.Pri.Tasks.dll`) y Windows SDK 10.0.22621.0 instalado; el NuGet de BuildTools está resuelto en el lock. Desde la raíz:

```powershell
dotnet workload install maui-windows --configfile NuGet.Config
dotnet restore ProxyGuy.sln --locked-mode
dotnet test tests/ProxyGuy.Tests/ProxyGuy.Tests.csproj -c Release --no-restore
.\scripts\Build-WindowsCandidate.ps1 -OutputDirectory artifacts/ProxyGuy-2.3.0-win-x64
```

Para reconstruir 2.2.1 usa su `global.json`, proyecto y scripts en un worktree de `8b4a58990105fa7ae4daf3377d3e215b2d9afae3`; no reutilices el `obj` ni el portable de 2.3. El SDK 8.0.428 y MAUI Windows 8.0.100 siguen siendo solo de referencia. [.NET 8 terminó soporte en 2026-11-10](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) y [MAUI 8 en 2025-05-14](https://dotnet.microsoft.com/en-us/platform/support/policy/maui).

TFM `net11.0-windows10.0.19041.0`, RID portátil `win-x64`, empaquetado `None`, mínimo técnico del manifiesto 17763 (no equivale a sistema soportado), sin MSIX, single-file, trimming ni Native AOT. `SelfContained=false` y `WindowsAppSDKSelfContained=true` (propiedad efectiva de MAUI en Windows): el portable necesita .NET Runtime x64 11 y lleva Windows App SDK 2.7 app-local. El inicio en un guest sin Windows App Runtime instalado sigue pendiente. Si se usa SDK extraído localmente, anteponerlo a `PATH` y apuntar `DOTNET_ROOT_X64` a ese directorio para el apphost. La carpeta completa importa: PRI de app y WinUI e icono son obligatorios. `Build-WindowsCandidate.ps1` puede recibir `-PriTools` si la autodetección no encuentra las herramientas.

Mac Catalyst sigue como desktop no-Windows. Instalar `maui-maccatalyst` con el set fijado y **Xcode 27.2** para [macios 27.2.11039](https://github.com/dotnet/macios/releases/tag/dotnet-11.0.1xx-xcode27.2.11039). `-p:BuildMobileTargets=true` conserva Android y iOS con mínimos de plataforma 24 y 18.2; Mac Catalyst mínimo 18.2. El lock de la app solo corresponde a Windows desktop; no usar ese lock para Apple/Android. No se validaron esos targets en esta máquina.

Revisión de UI: `TrafficViewportHandler` registra/elimina eventos de selección, scroll y reciclaje del `ListView` nativo; `CodeSurface` conserva `RichEditBox`; `App` crea la ventana directamente con el Shell y el picker obtiene el HWND de esa ventana. No se cambia LRU, ID, ancla, revisión ni virtualización. `x:DataType` puede introducirse por contexto comprobado en Sidebar, RequestTable e Inspector; no habilitar compilación masiva de Source ni reemplazar las plantillas dinámicas sin un A/B. No se aplican cambios de JIT, GC ni optimizaciones de red sin perfil.

# Dependencias y cadena de suministro — 2.3

Corte: 2026-11-27. Inventario final resuelto, dependencias por paquete y hashes: [`packages.windows.lock.json`](../packages.windows.lock.json) y [`tests/ProxyGuy.Tests/packages.lock.json`](../tests/ProxyGuy.Tests/packages.lock.json).

| Componente | 2.2.1 → 2.3 | Licencia / decisión |
|---|---|---|
| Microsoft.Maui.Controls | 8.0.100 → 11.0.10; Compatibility eliminado | MIT; fechas y cambios en [ADR](ADR-001-MODERN-DOTNET-PLATFORM.md). Incluye Core, Essentials, Graphics, Xaml y Resizetizer. |
| Microsoft.WindowsAppSDK | 1.5.240802000 (2024-08-13) → 2.7.0 (2026-11-17) | [MIT y avisos de redistribución](https://github.com/microsoft/WindowsAppSDK/blob/main/LICENSE); 1.5 sin servicio desde 2025-02-28. Incluye WinUI, componentes MRT, Bootstrap, WebView2 y BuildTools. Compatibilidad efectiva en Windows x64; no confundir TFM 19041 con soporte de cada edición del SO. |
| CommunityToolkit.Maui | 8.0.1 (2024-04-04) → 17.0.0 (2026-11-10) | MIT; requiere MAUI Controls ≥11, incluye Maui.Core. Se usa FileSaver; no fecha EOL contractual identificada. |
| CommunityToolkit.Mvvm | 8.2.2 (2023-10-25) → 8.4.2 (2026-03-25) | MIT; generadores actualizados, diagnósticos WinRT/AOT sobre campos observables; AOT no habilitado. No se identificó EOL contractual. |
| Microsoft.Extensions.Logging.Debug | 8.0.1 (2024-10-08) → 11.0.0 (2026-11-10) | MIT; familia Logging, DI, Options y Abstractions alineada a la plataforma .NET 11. |
| Titanium.Web.Proxy | 3.1.1397 (2021-08-18), sin cambio | MIT; mantiene BrotliSharpLib 0.3.3, Portable.BouncyCastle 1.8.8 y RecyclableMemoryStream 3.0.1. Auditoría pública no equivale a mantenimiento activo de la línea 3.x; no forzar dependencias con API distinta. 8.0.8 (2026-11-24) solo en el experimento. |
| Herramientas de prueba | Test SDK 17.11.1 (2024-09-05) → 18.12.0 (2026-11-11); xUnit 2.9.2 (2024-09-27) → 2.9.3 (2025-01-08); adapter 2.8.2 (2024-07-08) → 3.1.5 (2025-09-27) | MIT para Test Platform; Apache-2.0 para xUnit. NuGet marca xUnit v2 y derivados como Legacy. Migrar a v3 y evaluar adapter 4.0.1 por separado; no se incluyen en portable. |

Fechas: `published` en el [registro v3 de NuGet.org](https://api.nuget.org/v3/index.json), salvo fechas de soporte oficiales.

NuGet.org no listó vulnerabilidades conocidas para los grafos de aplicación y tests, directos o transitivos, en 2.2.1 ni en 2.3 en esta fecha. **No se afirma haber corregido un CVE de NuGet**. Retirar runtimes fuera de servicio del candidato, sin desinstalar los SDK de referencia. Riesgo residual: versiones antiguas en el parser/TLS de Titanium, cobertura incompleta de advisories, componentes del runtime y nativos fuera del alcance completo de NuGet Audit. Auditar advisories de Microsoft y las releases del motor antes de publicación.

`NuGet.Config` borra orígenes heredados del equipo (incluían feeds privados y locales ajenos al proyecto), fija una fuente de paquetes y auditoría públicas. No se necesita mapping por ID con un único feed. Repetir:

```powershell
dotnet nuget list source
dotnet restore ProxyGuy.sln --locked-mode
dotnet package list --project ProxyGuy.sln --no-restore --include-transitive
dotnet package list --project ProxyGuy.sln --no-restore --outdated --include-transitive
dotnet package list --project ProxyGuy.sln --no-restore --deprecated --include-transitive
dotnet package list --project ProxyGuy.sln --no-restore --vulnerable --include-transitive
```

CI bloquea auditoría no disponible y hallazgos de severidad alta/crítica durante restore. No se suprimen avisos bajos/moderados. Acciones fijadas a SHA; configuración mensual de Dependabot para NuGet y Actions, sin auto-merge. Dependency Graph/Review y la ejecución de Dependabot requieren verificación remota. Revisar PRs y lock antes de aceptar cambios; no saltar automáticamente de major de motor. El inventario SHA-256 **no** es SBOM: para publicación, generar SPDX/CycloneDX incluyendo runtime nativo, licencias y atribuciones; pendiente.

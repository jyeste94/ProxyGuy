# ProxyGuy 2.3: línea base

2026-11-27. HEAD inicial `8b4a58990105fa7ae4daf3377d3e215b2d9afae3`. Rama inicial `feature/proxyguy-2.2.1-final-stabilization`; único cambio local: marcador no rastreado `ProxyGuy.Validation`, preservado. Rama de trabajo `feature/proxyguy-2.3-modernization`.

- Windows 11 Pro x64, `10.0.26300`; Core i5-1135G7 (4 núcleos/8 hilos), 16.95 GB de RAM física; Visual Studio Enterprise 2026 18.11.1, MSBuild de .NET 8 `17.11.71`, Windows SDK local 10.0.22621.0.
- SDK seleccionados/instalados inicialmente: 8.0.428 (efectivo), 10.0.115 y 10.0.402. .NET, ASP.NET Core y Desktop Runtime: 8.0.32/34, 9.0.21, 10.0.13/15. Workloads efectivos: MAUI y sus variantes Windows, Android, iOS, Mac Catalyst y Tizen 8.0.100; Android 34.0.154, iOS/Mac Catalyst 18.0.8319.
- MAUI efectivo 8.0.100; Windows App SDK `1.5.240802000`; NuGet de Windows SDK BuildTools `10.0.22621.756`, Win2D `1.2.0`. Nativos seleccionados en assets x64: bootstrap Windows App Runtime y `Microsoft.Graphics.Canvas.dll`. Windows App Runtime 1.5 x64 `5001.373.1736.0` instalado.
- Suite portable Release **250/250**, 0 omitidas. Recompilación y empaquetado Release sin advertencias ni errores en la salida. ZIP reconstruido desde HEAD bajo `%LOCALAPPDATA%\Temp\opencode\ProxyGuy-baseline-2.2.1-20261127-150656`, SHA-256 `bcfadf013525440d90e74397843a85ec2b86e41ebbb15f8bdd285130158a7233`. Portable histórico intacto en `artifacts/ProxyGuy-2.2.1-win-x64`, SHA-256 comprobado `1aefea8493a1920a6bb7b46a841a0fd610fa93353a19088f7daaec27ae31e840`. No desinstalar SDK anteriores para esta comparación.

```powershell
dotnet --info
dotnet --list-sdks
dotnet --list-runtimes
dotnet workload list
dotnet nuget list source
dotnet list package --include-transitive
dotnet list package --outdated
dotnet list package --deprecated
dotnet list package --vulnerable --include-transitive
dotnet test tests/ProxyGuy.Tests/ProxyGuy.Tests.csproj -c Release
.\scripts\Build-WindowsCandidate.ps1 -OutputDirectory <directorio-nuevo>
```

El inventario inicial se registró localmente en `%LOCALAPPDATA%\Temp\opencode\ProxyGuy-2.2.1-dependencies.txt`; incluye un error de feed heredado. Los tres comandos de actualización/deprecación/vulnerabilidades se repitieron en el worktree 2.2.1 con solo NuGet.org. `obj/project.assets.json` identifica assets por RID. [Auditoría de dependencias](DEPENDENCY-AUDIT.md).

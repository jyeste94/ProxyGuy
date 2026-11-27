# ADR 001: .NET 11 y MAUI 11

**Aceptada para candidato interno, 2026-11-27.** Mantener Titanium 3.1.1397 y los handlers propios durante el cambio.

| Alternativa | Plataforma estable | Compatibilidad y coste |
|---|---|---|
| A | .NET 10.0.15 LTS (GA 2025-11-11, fin 2028-11-14), MAUI 10.0.130 (fin 2027-05-11) | Build Release en árbol descartable, SDK 10.0.402 y Toolkit 16.0.0: 0 errores. MAUI pide Windows App SDK 1.8, ya fuera de servicio; necesitaría validar un salto adicional a 2.x. Runtime más maduro; ventana de MAUI más corta. |
| B | .NET 11.0.0 STS (GA 2026-11-10, fin 2028-11-14), MAUI 11.0.10 (fin 2028-05-09) | Build Release y suite en Windows con SDK 11.0.100 y Toolkit 17.0.0. MAUI pide Windows App SDK ≥2.5.1; se fija 2.7.0 estable (GA 2026-11-17). SDK reciente: exigir reconstrucción CI y pruebas de Windows/Apple antes de ampliar distribución. |

Soporte efectivo de **Windows App SDK 2.x hasta 2027-04-29** según Microsoft: hoy es el límite más próximo de B, no 2028. Revisar próximo canal estable antes de esa fecha, y cada Patch Tuesday. .NET 11 no prolonga el runtime frente a 10, pero evita una migración inmediata de MAUI y alinea el motor de UI con Windows App SDK 2.x. Ninguna ganancia de rendimiento se presupone. No se eligió un paquete preview, nuevo motor ni Native AOT.

Las primeras restauraciones aisladas quedaron bloqueadas por feeds heredados del equipo. Reintento .NET 10 con NuGet.org compiló; .NET 11 se verificó en la rama con `NuGet.Config` y un SDK local comprobado por SHA-512. `Microsoft.Maui.Controls.Compatibility` se deja fuera: MAUI 11 ya no lo publica, no hay references a renderers de compatibilidad en la app y el build Windows funciona sin él. CollectionView2 solo afecta CollectionViews de MAUI; `TrafficViewport` usa `ListView` nativo, no cambia de implementación.

Fuentes: [política .NET](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core), [MAUI](https://dotnet.microsoft.com/en-us/platform/support/policy/maui), [Windows App SDK](https://learn.microsoft.com/windows/apps/windows-app-sdk/release-channels), [compatibilidad .NET 10](https://learn.microsoft.com/dotnet/core/compatibility/10), [MAUI 9](https://learn.microsoft.com/dotnet/maui/whats-new/dotnet-9), [MAUI 10](https://learn.microsoft.com/dotnet/maui/whats-new/dotnet-10) y [MAUI 11](https://learn.microsoft.com/dotnet/maui/whats-new/dotnet-11).

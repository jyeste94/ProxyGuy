# ProxyGuy 2.3.0 — calidad del candidato interno

Rama `feature/proxyguy-2.3-modernization`. Base funcional 2.2.1 `8b4a58990105fa7ae4daf3377d3e215b2d9afae3`, preservada. Artefacto generado desde `c81b57df9309efa7495d5da75cafd44c6b75dec3`; commits de evidencia posteriores no se presentan como el commit del binario.

| Requisito | Estado | Evidencia o límite |
|---|---|---|
| Framework soportado y estable | Verified | .NET 11.0.0/SDK 11.0.100, MAUI 11.0.10, Windows App SDK 2.7.0, sin previews. [Decisión y vencimientos](ADR-001-MODERN-DOTNET-PLATFORM.md). |
| Paquetes, restore y Release | Verified para build; Partially verified para cadena de suministro | Lock Windows/tests, NuGet.org, 0 errores. La publicación local emitió 128 avisos: 20 `CS0618` (diálogos antiguos), 102 `MVVMTK0045` y 6 `CsWinRT1032` (AOT/WinRT). No cumple el baseline sin advertencias. No se suprimieron; faltan SBOM y verificación remota. [Auditoría](DEPENDENCY-AUDIT.md). |
| Suite | Verified | **250/250** Release como 2.2.1, 0 omitidas; también compilados WindowsLoad, LoopbackTls y WindowsProxyValidation. Pruebas de integración separadas. |
| HTTP/1, captura, reglas, inspector | Verified para smoke | GET/POST, gzip, chunked, longitud desconocida, 2 MiB, JSON/árbol/Hex, navegación Structure, columnas, pausa, reinicio, salida, Map Local, Breakpoint y Composer con consentimiento. Deflate, Brotli y Throttling sin repetición end-to-end específica en esta ronda. |
| HTTPS, confianza y CA previa | Verified para fixture | Per-client trust, upstream expirado y nombre incorrecto rechazados, POST/PUT, reuso, 8 concurrentes, túnel opaco y CA entre 2.2.1 → 2.3 → 2.2.1 sin cambios. No instala confianza global. |
| Configuración/sesiones | Partially verified | Perfil v1 sintético con regla y puerto sobrevivió ida y vuelta; no cambia esquema. Persistencia de sesión e importación/exportación cubiertas por suite, no matriz de perfiles reales. |
| HAR nativo | Verified | Fila, autoridad, multiselección, filtro y sesión durante captura. Cancelación del picker, consentimiento de reemplazo, permiso denegado y verificación de entradas parseadas. No prueba todas las exportaciones de otros formatos en UI. |
| Lease de Windows | Partially verified | Validación en clave HKCU descartable: valores/tipos exactos, PAC/autodetect **simulados**, escritor externo, exclusión, puerto ocupado y terminaciones forzadas. No es WinINet ni store real. |
| WinUI y virtualización | Partially verified | Vista nativa, claro/oscuro, Structure, inspector y anclas durante expulsiones a 50.000 (2/2). [Capturas reales](screenshots/v2.3/) y [matriz de escala y rendimiento](PROXYGUY-2.3-PERFORMANCE.md). Sin matriz DPI completa ni accesibilidad certificada. |
| Retención, selección y rendimiento | Partially verified | 100.000 retenidas, 108.000 intercambios sin errores, 5/5 ciclos de filtro, 100/100 IDs de selección en corrida separada. El control 2.2.1 no abrió la ventana UI de filtro, así que no hay delta nativo controlado. A 1.000/s: 10.000/10.000, pero falta explicar la cola RTT p99. |
| Portable | Verified para integridad; Not verified para instalación limpia | ZIP, inventario, SKU x64, versión, commit y recursos. No se lanzó un binario de producción con perfil personal; smokes sobre build marcado. |
| GitHub Actions | Partially verified | Workflow y comandos validados localmente en lo aplicable; no se ejecutó runner hospedado. Sin publicación de release. |
| Motor moderno | Partially verified | [PoC](MODERN-PROTOCOLS-POC.md) H2/WS/SSE y [roadmap 2.4](PROXY-ENGINE-EVALUATION.md). No integración de motor nuevo en el producto. |
| Mac Catalyst / Android / iOS | Not verified | Targets conservados y actualizados, sin build ni ejecución en dispositivos. |
| H2/WS/SSE como inspectores específicos en 2.3 | Unsupported | PoC separado no cambia las capacidades de producto. |
| Instalación limpia, WinINet/PAC, confianza personal, largo plazo | Not verified | No se usó VM ni usuario descartable de Windows para cambiar Windows real. Pendiente soak de 30/60 min del runtime nuevo. |

## Artefacto

`artifacts/ProxyGuy-2.3.0-win-x64/`: `portable/`, ZIP **78.560.832 bytes**, README, `.sha256`, e inventario. Extracción en carpeta nueva: **446 archivos / 214.243.234 bytes**, tamaño y SHA-256 verificados por archivo. Producto `2.3.0+c81b57df9309efa7495d5da75cafd44c6b75dec3`, versión de archivo `2.3.0.0`. .NET Runtime 11 x64 externo; Windows App SDK 2.7 x64 app-local (`WindowsAppSDKSelfContained=true`). Referencia histórica 2.2.1: 371 archivos, ZIP 48.137.469 bytes. El ZIP creció 63%; ahora lleva componentes de Windows App SDK (WinUI, MRT, DirectML, ONNX y otras DLL nativas). No se atribuye toda la diferencia a .NET ni se infiere coste de arranque.

SHA-256 ZIP: `b172a4256ffb1c88695a21d3fcfcb726988417f43c1087fe65eb9bfd427c0f56`.

**No autorizar publicación pública** sin validar Windows limpio, WinINet/PAC y confianza con consentimiento en un usuario descartable; completar comparativa, soak, DPI/accesibilidad y CI real; decidir servicing de Windows App SDK y riesgo residual de Titanium 3.x.

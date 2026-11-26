# Rendimiento

## Línea histórica 2.0

Para las pruebas del workspace real en 2.1, ver [Rendimiento WinUI](UI-PERFORMANCE.md).

Equipo de referencia: Windows x64, i5-1135G7 (8 hilos lógicos), 16 GB, .NET SDK 8.0.428, MAUI 8.0.100, Release sin depurador. El build inicial necesitó indicar el directorio AppxPackage de Visual Studio instalado: la ruta fija de VS 2022 Enterprise no existía. No se lanzó la línea base porque se apropiaba del proxy real en el arranque sin opt-in ni restauración exacta. No hay benchmark comparativo válido de arranque, FPS o latencia UI antes/después.

`TrafficSessionTests.Scale_ConcurrentIngressAndBackpressureKeepTerminalRows` envía dos revisiones por petición de forma concurrente a un almacén nuevo, con hasta 1.000 autoridades. Comprueba retención, ausencia de duplicados y que ninguna fila queda pendiente. Cronometra ingestión y un snapshot filtrado. No mide red, disco de cuerpos, renderizado, p95 ni latencia publicación-a-pantalla. Son mediciones de una ejecución, no un SLA.

| Intercambios sintéticos | Ingestión 2.0 | Snapshot y filtro 2.0 | Ingestión 2.1 | Snapshot y filtro 2.1 |
|---:|---:|---:|---:|---:|
| 1.000 | 10,07 ms | 0,28 ms | 8,88 ms | 0,48 ms |
| 10.000 | 69,65 ms | 18,85 ms | 67,72 ms | 19,62 ms |
| 50.000 | 336,30 ms | 31,74 ms | 319,19 ms | 18,14 ms |
| 100.000 | 609,65 ms | 34,58 ms | 666,07 ms | 38,19 ms |

```powershell
dotnet test tests/ProxyGuy.Tests/ProxyGuy.Tests.csproj -c Release --filter 'FullyQualifiedName~Scale_' --logger 'console;verbosity=detailed'
```

La prueba sintética no permite inferir mejoras de WinUI. La prueba real, con perfiles aislados, origen loopback y procesos separados, mide captura, dispatcher, lotes, selecciones, virtualización y recursos. Consulta los límites y metas incumplidas en [UI-PERFORMANCE.md](UI-PERFORMANCE.md). No hay benchmark sostenido de cuerpos de 1/10 MiB.

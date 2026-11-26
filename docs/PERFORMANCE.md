# Rendimiento

Equipo de referencia: Windows x64, i5-1135G7 (8 hilos lógicos), 16 GB, .NET SDK 8.0.428, MAUI 8.0.100, Release sin depurador. El build inicial necesitó indicar el directorio AppxPackage de Visual Studio instalado: la ruta fija de VS 2022 Enterprise no existía. No se lanzó la línea base porque se apropiaba del proxy real en el arranque sin opt-in ni restauración exacta. No hay benchmark comparativo válido de arranque, FPS o latencia UI antes/después.

`TrafficSessionTests.Scale_ConcurrentIngressAndBackpressureKeepTerminalRows` envía dos revisiones por petición de forma concurrente a un almacén nuevo, con hasta 1.000 autoridades. Comprueba retención, ausencia de duplicados y que ninguna fila queda pendiente. Cronometra ingestión y un snapshot filtrado. No mide red, disco de cuerpos, renderizado, p95 ni latencia publicación-a-pantalla. Son mediciones de una ejecución, no un SLA.

| Intercambios sintéticos | Ingestión | Snapshot y filtro |
|---:|---:|---:|
| 1.000 | 10,07 ms | 0,28 ms |
| 10.000 | 69,65 ms | 18,85 ms |
| 50.000 | 336,30 ms | 31,74 ms |
| 100.000 | 609,65 ms | 34,58 ms |

```powershell
dotnet test tests/ProxyGuy.Tests/ProxyGuy.Tests.csproj -c Release --filter 'FullyQualifiedName~Scale_' --logger 'console;verbosity=detailed'
```

La prueba de humo de UI utiliza un origen local, captura respuestas reales y se ejecuta de forma independiente del test sintético. Para medir UI sostenida, ejecuta Release en un perfil de prueba y genera 100 req/s y ráfagas de 500/1.000 req/s contra un origen local. Observa Tools (última aplicación a UI, revisiones coalescidas y cuota de disco) y registra trazas WinUI/de .NET para FPS, p95, memoria, GC y latencia de selección. No se han medido esos percentiles ni los perfiles 1/10 MiB sostenidos.

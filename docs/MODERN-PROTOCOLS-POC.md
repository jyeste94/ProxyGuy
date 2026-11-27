# PoC aislada: Titanium 8.0.8

Desde la raíz, con SDK fijado:

```powershell
dotnet restore experiments/ModernProxyEngine/ModernProxyEngine.csproj --locked-mode
dotnet run --project experiments/ModernProxyEngine/ModernProxyEngine.csproj -c Release --no-restore
```

Kestrel y ambos listeners del proxy usan IPv4 loopback y puertos efímeros; destinos limitados al fixture. Certificado efímero y confianza limitada al cliente o al certificado exacto del fixture sin saltarse el hostname. No se instala ninguna CA ni se usa el proxy del sistema. No agregar destinos externos. No se referencia desde la solución ni se publica con la app. NuGet.org no reportó alertas para el grafo de la PoC en la fecha de la auditoría.

**Reproducido:** GET/POST H1, HTTPS autorizado, CONNECT opaco sin callback de petición HTTP, ALPN H2 en ambos tramos, dos streams simultáneos en una conexión de origen (barrera, versiones exactas y mismo ID), captura de headers incluso H2, primera parte de SSE tanto en cliente como en callback antes de que el origen termine, echo/close WebSocket con frames de texto observados en ambos sentidos y cancelación observable por el cliente después de que la petición llegue al origen. Un cuerpo de 256 KiB reenviado con presupuesto de buffering de 64 KiB verifica que el streaming no trunca, no impone un límite de memoria global.

Corrida local Release: 1.531 peticiones/segundo (100 GET secuenciales), RTT p50/p95/p99 0,55/1,22/2,17 ms. Fixture completo: 1.353 ms de pared, 3.094 ms CPU, working set final 99,0 MiB y 12,4 MiB asignados. Kestrel, proxy y cliente comparten proceso: estas cifras son diagnóstico del PoC, no un A/B con ProxyGuy. No se midieron latencia de publicación por evento, pico sostenido, cancelación propagada al origen ni por stream, HTTP/3, gRPC, WS fragmentado/compresión, WS sobre H2 ni memoria bajo presión.

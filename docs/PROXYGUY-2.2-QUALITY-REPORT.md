# ProxyGuy 2.2 — informe de calidad

**No apto para distribución.** El binario `ProxyGuy.exe` de laboratorio es Release en el sentido de compilación, no un candidato 2.2.0. No hay ZIP, SHA-256 de candidato, etiqueta, publicación ni merge a `main`.

## Resultado por requisito

| Requisito | Estado | Evidencia o límite |
|---|---|---|
| Referencia reproducible | Verified | Reconstrucción Release desde `ffcde5e`, 188/188 y cinco ejecuciones WinUI separadas; estados UIA y red por separado. |
| Causa del cierre a 17:20 de 2.1 | Not verified | Confirmados salida 0, último tramo original de 104.046 respuestas y ausencia de evento Application atribuible. Falta una observación del emisor. [Ciclo de vida](SHUTDOWN-INVESTIGATION.md). |
| Corrección de pruebas de carga y diagnóstico | Verified | Watchdog con handles originales, proceso/creación/Run ID/puerto/listener/heartbeat. Invalidación al perder identidad, sin contar tráfico de reemplazo. |
| Soak 30 min | Partially verified | 180.000/180.000, mismo PID, listener y heartbeat, 0 errores de red y cierre ordenado. Harness **invalid**: 71/120 acciones UIA dentro de la ventana. [Datos y ventanas de memoria](SOAK-TESTING.md). |
| Soak 60 min / 120 min mixtos | Not verified | Comando reproducible para 60 minutos y 100.000 retenidas; no se atribuye estabilidad más allá de la ventana observada. |
| Virtualización de datos, retención y consistencia de proyección | Verified | `ListView` recibe IDs sin `RequestItem` por entrada; pruebas de 100.000 IDs, caché, snapshots, revisiones y orden. La memoria de los metadatos y cuerpos no desaparece por virtualizar filas. |
| Filtro de metadatos a 100.000 | Verified | 142,46 ms p95 con debounce, n=10 y 5/5 ciclos UIA. La muestra es POST ausente + restaurar GET; otros predicados y corrida sin debounce no verificados a ese tamaño. |
| Índice de autoridades y Structure incremental | Verified | Regresiones de concurrencia, poda, Clear, paths codificados, delimitadores y versiones selectivas. Medición de muchas autoridades con UIA no inferida de la suite. |
| Selección y scroll en Windows | Partially verified | Ancla por ID/vecino en el modelo y en una búsqueda nativa a 65% tras 54 expulsiones. Falló la búsqueda a 35% y no hay latencia de scroll estable repetible a capacidad. |
| Presupuestos, FPS y composición | Partially verified | Medidas de memoria y cola por proceso, layout y callback nativo. No son FPS, frames perdidos ni traza WPA del escritorio. |
| Inspector y CodeViewer | Partially verified | Carga cancelable por revisión, páginas de texto y formato nativo por lotes. Benchmark de 1 KiB–10 MiB para el modelo, no de RichEdit extremo a extremo. |
| Motor de exportación HAR | Verified | Escritura y parsing independiente de 1–100.000 entradas, scopes de selección/dominio/filtro/sesión durante ingreso, cuerpos expulsados, duplicados, redacción, cancelación y errores de disco. |
| Picker HAR bajo captura en WinUI | Failed | `-ProveHar` validó 2.500/2.500 y observó «Choose where to save the HAR file.»; UIA no identificó el diálogo con campo de destino. No se obtuvo un HAR nativo y el runner tuvo que forzar el cierre de esta sesión de prueba. No prueba un error de serialización. |
| Suite 2.2 | Verified | 218/218 en Windows Release, conserva las 188 existentes. |
| Flujo HTTP y herramientas WinUI | Verified | Smoke con gzip, chunked, longitud desconocida, cuerpo grande, columnas, filtros, JSON Tree, Structure, temas, Map Local, Breakpoints, Composer, pausa, reinicio y cierre. A/B/C validaron las respuestas; C confirma Clear y repoblación, no lectura del contador final. |
| HTTPS y TLS WinUI | Verified | Smoke loopback: confianza por cliente y rechazo sin ella, POST/PUT, reutilización y ocho peticiones concurrentes, certificado caducado o nombre incorrecto, puerto ocupado, CA persistida y fallback CONNECT. Sin cambios de confianza global. [Captura](screenshots/v2.2/https.png). |
| WinINet/PAC y distribución limpia | Not verified | No hay VM/Sandbox disponible. [Guía de prueba real](WININET-SANDBOX.md), script rechaza este host; regresión real de Windows en clave descartable no prueba Internet Settings o PAC. |
| DPI, accesibilidad y Mac Catalyst | Partially verified | Windows con ventana real a 200%; 100/125/150%, otras resoluciones, narrador y build Mac Catalyst pendientes. |
| Protocolo HTTP/2, WebSocket y LAN | Unsupported | No se amplió el motor y no se infiere soporte de pruebas HTTP/1 loopback. |

## Evidencias y límites

- [Auditoría](PROXYGUY-2.2-AUDIT.md), [virtualización](DATA-VIRTUALIZATION.md), [filtro](FILTER-OPTIMIZATION.md), [memoria](MEMORY-PROFILING.md) y [comparativa](PROXYGUY-2.2-PERFORMANCE.md).
- Mantener separados los resultados de harness, pruebas de regresión, smoke WinUI y soak de identidad continua. Para validar distribución se requiere [checklist](RELEASE-CHECKLIST.md), no solo que el binario compile.
- La referencia pública [Proxyman para Windows](https://proxyman.com/windows) aporta una tabla densa, estado compacto y modos de inspector. Se revisaron las quince capturas históricas y se conservó la división de espacio y el tema de ProxyGuy. No se instaló Proxyman ni se afirma comparación de rendimiento o paridad de controles.
- [Capturas nativas](screenshots/v2.2/) de los datos de laboratorio: [JSON](screenshots/v2.2/json-code.png), [Structure](screenshots/v2.2/url-structure.png), [vista oscura](screenshots/v2.2/proxyguy-dark-inspector.png), [paginación](screenshots/v2.2/large-response.png) y [Composer](screenshots/v2.2/composer-result.png). El directorio de evidencia local es `%TEMP%\ProxyGuy-22-ffcde5e`; no se copiaron perfiles ni claves.
- El ejecutable medido al final es `%TEMP%\ProxyGuy-22-ffcde5e\sort-proof-app\ProxyGuy.exe`, exclusivo de laboratorio. La ruta de un candidato de distribución no existe. Bloqueos: confirmar scroll y selección sostenidos, picker HAR, WinINet/PAC real y arranque limpio; completar pruebas largas y no extrapolar los perfiles parciales.

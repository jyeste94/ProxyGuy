# ProxyGuy 2.1 — informe de calidad

Rama `feature/proxyguy-2-professional-overhaul`. Base 2.0: `77ed3ef9ab`, `c15488be32`, `01fce90827`, `a9a122c7cb`. Se revisaron código, auditoría, arquitectura, seguridad, capturas y mediciones previas. [Proxyman para Windows](https://proxyman.com/windows) sirvió de referencia visual: barra superior corta, lista compacta, navegación por autoridades y editor con gutter. ProxyGuy conserva un workspace WinUI nativo sin WebView ni descarga de recursos en la inspección. No declara paridad con Proxyman.

**Decisión:** candidato local para evaluación. La evidencia no autoriza una release: no se cumplieron el objetivo de filtro a 100.000 ni la sesión continua de 30 minutos, y faltan pruebas de distribución y del proxy global en una VM descartable.

## Defectos detectados y correcciones

- Schannel rechazaba las credenciales de hoja de Titanium antes de capturar HTTPS. La app usa firma .NET y contrata credenciales temporales compatibles con Windows, sin persistir PKCS#12 en disco ni cambiar la confianza del cliente. Se mantuvo la validación de origen.
- El motor anterior omitía cuerpos de tamaño desconocido o comprimidos que exigían un buffer completo. El adaptador recoge payload al reenviar HTTP/1, separa bytes observados/conservados/decodificados y presenta estados explícitos.
- Un arranque forzado entre escritura del diario y adquisición podía confundir una edición externa idéntica con una adquisición propia. Valor de ownership transaccionado junto con el proxy en Windows; recuperación manual y estado visible.
- Abrir el nuevo visor por primera vez reveló que WinUI RichEdit también bloquea `SetText` programático en modo de solo lectura (`0x80070005`). Se cambió el documento literal en una sección sincrónica y se restaura siempre el estado de solo lectura. Se compactó la barra para que se vea el cuerpo en una ventana con escalado alto.
- Las actualizaciones de filas que no cambian de orden ya no calculan la posición con búsqueda binaria. Sequence conserva intercambios; Structure navega por segmentos sin decodificar ni fusionar métodos/queries. El inicio seguro se conserva y **Test local proxy** usa un origen efímero explícito.
- Settings cortaba la etiqueta de redacción y el panel inferior dejaba una sola línea de código a escala alta. Se movió el control HAR a retención y se elevó la proporción inicial del inspector sin cambiar la de perfiles existentes.

## Matriz de evidencias

| Superficie | Estado | Evidencia o límite |
|---|---|---|
| HTTP/1, Pause/Resume, Start/Stop | Verified | Smoke WinUI con origen local, payload POST, 204/503 y listener liberado al cerrar. 100/100 ciclos Start/Capture/Pause/Resume/Clear/Stop. Suite Release: 188/188. |
| HTTPS selectivo, CA protegida, CONNECT y errores | Verified en loopback | Cliente con confianza individual, POST/PUT/reuso/concurrencia, headers/cuerpos en UI, raíz/prueba de identidad tras reiniciar; orígenes caducado/nombre incorrecto rechazados. [Procedimiento](HTTPS-VALIDATION.md). |
| Instalación/retirada en almacén de Windows | Not verified | No se cambió el almacén personal; repetir en una cuenta descartable. |
| Captura y cuotas | Verified / Partially verified | Smoke de gzip, chunked, cierre y prefijo de respuesta grande; regresiones de deflate, Brotli y política. No hay matriz de red completa para multipart, Expect-Continue y todas las codificaciones. [Contrato](BODY-CAPTURE.md). |
| Recuperación real del proxy | Partially verified | Registro real bajo clave descartable, procesos nativos independientes, exclusión, rollback, propietario terminado, PAC/autodetect conservados. Falta ejecutar WinINet/PAC real en una VM; un cierre forzado requiere reabrir la app/Recovery. |
| Navegación y tabla | Partially verified | Structure/exactitud con pruebas y UI; selección de dominios bajo tráfico y resize real 96→176 px. Retención exacta de 50.000 y 100.000; el filtro a 100.000 no alcanza 200 ms y el scroll a capacidad no se certifica. No se agotó la matriz de arrastre horizontal, tooltips ni accesibilidad. |
| CodeViewer e inspector | Partially verified | WinUI real: sintaxis, números de línea, plegar/desplegar JSON, árbol, panel maximizado, Timing y Hex. Regresiones de folding y lenguajes. El lexer es acotado; macOS usa Editor básico y no se probó en ese sistema. |
| Herramientas y formatos | Partially verified | Composer (envío deshabilitado sin consentimiento y HTTP 200 local tras autorizar), Map Local (201 y bytes exactos), Breakpoints (pausa y Resume) y SSL Proxying verificados en WinUI. Regresiones portátiles de reglas, bookmarks, comparación, sesiones, HAR/Postman/cURL. No se certifica la matriz de UI de Repeat/Edit and Repeat, PHP, Throttling, Compare, favoritos, pins, filtros persistentes ni importación/exportación. |
| HTTP/2 frames, WebSocket frames, framing completo | Unsupported | Fuera del contrato de captura HTTP/1; no se vende como wire recorder. |
| Carga, memoria y virtualización | Partially verified / Failed | Cargas cortas sin errores y retención comprobada. El objetivo de filtro a 100.000 y la prueba continua de 30 minutos no se superaron. Véanse resultados, exclusión del tramo contaminado y límites de automatización en [UI-PERFORMANCE.md](UI-PERFORMANCE.md). |
| Portable Windows x64 | Verified / Not verified | Se construyó ZIP 2.1.0, checksum e inventario verificados; no se arrancó el ZIP en una VM limpia, no se verificó desinstalación y no se publicó. [Checklist](RELEASE-CHECKLIST.md). |

## Matriz visual

[Capturas WinUI reales](screenshots/v2.1/): ventana clara y oscura, Sequence y dominios con tráfico, Structure, JSON con gutter/plegado, inspector, cuerpo grande, HTTPS, filtros, Composer, Breakpoints, Map Local, ajustes y diagnóstico. Son capturas del workspace, no recreaciones.

Se comprobó una ventana WinUI de 2160×1241 px a 200% (`GetDpiForWindow` devolvió 192), no la matriz completa. En un escritorio aislado, fija la resolución en Configuración → Sistema → Pantalla y luego escala; cierra y reabre ProxyGuy tras cada cambio. Repite a 1280×720, 1366×768, 1920×1080 y 2560×1440, cada uno a 100, 125, 150 y 200%. En cada combinación recorre Settings, filtros, tabla y scroll, divisores, temas, inspector con JSON y cuerpo grande, Composer y reglas; captura cualquier corte, etiqueta ilegible o pérdida de foco. No uses las capturas de un monitor como evidencia de otros perfiles.

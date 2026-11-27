# ProxyGuy — cambios de la rama

## 2.2.1 — estabilización Windows

- Deltas delegados al ancla de WinUI; una restauración tras reemplazo no puede intervenir sobre una proyección o entrada más reciente. Selección e inspector siguen IDs y mantienen el orden configurado al activar Follow Live.
- Page Up / Page Down desplazan un viewport real sin reasignar la selección; el portable incluye explícitamente el índice de recursos WinUI.
- HAR usa el diálogo nativo asociado a la ventana y publica por renombrado tras completar la escritura. Cancelar no cambia el destino.
- El laboratorio añade geometría e identidad del viewport sin payloads; la documentación distingue el estado de app del resultado del observador. Búsquedas a 100.000 comparadas con oráculos independientes. [Puertas y evidencia](PROXYGUY-2.2.1-QUALITY-REPORT.md).

## 2.2 — desarrollo, sin distribución

- Proyección por ID en WinUI, modelos de fila bajo demanda, caché acotado y ancla por ID. Filtro y sidebar usan versiones independientes; Structure actualiza sus contadores al ingresar o expulsar tráfico.
- RichEdit aplica los formatos en lotes cancelables. HAR conserva el flujo incremental y agrupa escrituras.
- El laboratorio correlaciona salida de aplicación, actividad, heartbeat y propietario del listener; registra acciones UIA por separado. Los perfiles de producción no activan estas métricas. [Estado de validación](PROXYGUY-2.2-QUALITY-REPORT.md).

## 2.1

- HTTPS validado en loopback con CA de confianza por cliente, firma de hojas .NET compatible con Schannel, CA privada opcional por host exacto y diagnóstico CONNECT.
- Captura incremental HTTP/1 con políticas de texto/binario, gzip/deflate/Brotli decodificados bajo demanda, cuotas independientes y estado de prefijos truncados.
- Recuperación de Windows con ownership transaccional y acción explícita de restauración. Clear conserva confirmación pero no bloquea el resto del workspace con un modal.
- Structure por URL, orden de autoridades por última actividad, ayuda y prueba local, CodeViewer nativo, Hex y Timing, maximización temporal de panel.
- Harness WinUI independiente, verificación TLS y del registro aislado, ZIP Windows x64 local sin publicación automática.

## 2.0

- Configuración segura por defecto: startup sin listener ni cambios de proxy global, selección SSL por host, instalación CA explícita, y validación TLS normal del Composer.
- Núcleo: revisiones inmutables, generaciones, índice por autoridad e ID, retención configurable, deltas coalescidos y métricas observadas de presentación.
- Workspace: sidebar virtualizada, tabla con cabezales fijos, multiselección, búsqueda combinable y ordenación numérica; paneles redimensionables, temas y preferencias.
- Inspector: metadatos inmediatos, lecturas cancelables y perezosas, headers repetidos, query, cookies, JSON formateado, raw reconstruido y binario hexadecimal.
- Herramientas: Composer cancelable; breakpoints acotados; reglas Map Local por método/orden; restauración PHP con ownership; throttling etiquetado como latencia artificial.
- Datos: HAR incremental y redactado por defecto; exportación Postman, cURL y cuerpo original; acciones explícitas de sesión e importación; comparación local; favoritos, pins y filtros guardados.

No se declara paridad con Proxyman. Límites de protocolo, validación y mediciones: [captura](CAPTURE-PIPELINE.md), [testing](TESTING.md), [rendimiento](PERFORMANCE.md).

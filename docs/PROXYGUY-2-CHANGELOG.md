# ProxyGuy 2.0 — cambios de la rama

- Configuración segura por defecto: startup sin listener ni cambios de proxy global, selección SSL por host, instalación CA explícita, y validación TLS normal del Composer.
- Núcleo: revisiones inmutables, generaciones, índice por autoridad e ID, retención configurable, deltas coalescidos y métricas observadas de presentación.
- Workspace: sidebar virtualizada, tabla con cabezales fijos, multiselección, búsqueda combinable y ordenación numérica; paneles redimensionables, temas y preferencias.
- Inspector: metadatos inmediatos, lecturas cancelables y perezosas, headers repetidos, query, cookies, JSON formateado, raw reconstruido y binario hexadecimal.
- Herramientas: Composer cancelable; breakpoints acotados; reglas Map Local por método/orden; restauración PHP con ownership; throttling etiquetado como latencia artificial.
- Datos: HAR incremental y redactado por defecto; exportación Postman, cURL y cuerpo original; acciones explícitas de sesión e importación; comparación local; favoritos, pins y filtros guardados.

No se declara paridad con Proxyman. Límites de protocolo, validación y mediciones: [captura](CAPTURE-PIPELINE.md), [testing](TESTING.md), [rendimiento](PERFORMANCE.md).

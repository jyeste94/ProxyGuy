# Captura de cuerpos HTTP en 2.1

ProxyGuy conserva Titanium.Web.Proxy 3.1.1397 (MIT). Se contrastó el [tag del motor](https://github.com/justcoding121/titanium-web-proxy/tree/3.1.1397) con el ensamblado NuGet instalado: no son idénticos en todos los detalles de los eventos. En la DLL de Release, `HttpStream.copyBytesToStream` invoca `SessionEventArgs.OnDataSent/OnDataReceived` después de escribir el payload. `copyBodyChunkedAsync` escribe tamaños y CRLF por separado; no forman parte del payload que recibe el observador. El buffer del evento se reutiliza y solo se lee dentro del callback. CONNECT opaco, upgrades y HTTP/2 no se confunden con un cuerpo HTTP/1.

## Política

En **Settings → Body capture**, elige **Metadata only**, **Text bodies** o **All supported bodies**, fija bytes codificados por cuerpo y bytes decodificados de vista previa, caché inline y exclusiones MIME (`image/*`, `application/json`). Los límites de historial, memoria de metadatos, antigüedad y disco se aplican por separado. Cambiar la política no reescribe capturas anteriores.

Por defecto: texto, 10 MiB codificados/cuerpo, 1 MiB decodificado/vista, 64 MiB totales de caché inline, 256 MiB de disco y 10.000 intercambios retenidos. Hay límite independiente de capturas simultáneas y 64 MiB de staging. El observador copia segmentos acotados; no descomprime, no hace E/S de disco síncrona y no cambia framing ni codificación. Si se supera presupuesto, deja de retener bytes pero sigue reenviando. Las copias del cuerpo terminan en caché local o inline. Clear, desconexión, retención y Stop invalidan capturas obsoletas.

- Longitud fija, chunked y delimitación por cierre cuando el motor expone los bytes al copiar. Se registra longitud observada por separado de `Content-Length` y del prefijo retenido.
- JSON, XML, HTML, CSS, JavaScript, texto y formularios URL-encoded son texto. Binario y multipart requieren **All supported bodies**; multipart se conserva como payload, no como un editor de partes.
- Los bytes conservados de gzip, deflate (zlib o raw) y Brotli siguen codificados. Pretty/búsqueda no sustituyen el original: decodifican con límite y cancelación. Para codificaciones desconocidas o encadenadas, no se inventa texto; los bytes conservados pueden inspeccionarse en hex.
- Estado explícito: vacío, cargando, capturado, truncado, omitido por política/presión/cuota y no disponible. No se ofrece replay de un prefijo truncado. Raw es una reconstrucción, no una grabación de TLS ni trazas de framing.

Una alternativa que requiriera buffering completo antes de reenviar no preservaría el perfil de latencia ni las garantías de memoria. Cambiar a otro motor o mantener un fork no es necesario para los flujos HTTP/1 anteriores. No se declara comprobada la compatibilidad de otro motor. El motor actual tampoco garantiza trailers o extensiones de chunk, HTTP/2, frames WebSocket, o una señal definitiva de framing correcto cuando termina una transferencia chunked por EOF.

# Captura, retención y cuerpos

## Publicación

`BeforeRequest` abre el intercambio, `BeforeResponse` captura las cabeceras de respuesta y `AfterResponse` publica el estado terminal. `AfterResponse` se ejecuta también en el `finally` de HTTP/1.1 en [Titanium 3.1.1397](https://github.com/justcoding121/titanium-web-proxy/blob/3.1.1397/src/Titanium.Web.Proxy/RequestHandler.cs). CONNECT no descifrado se representa como acuse de túnel; no prueba que el TLS remoto haya terminado. El adaptador registra errores por clase y no activa HTTP/2 de Titanium.

- ID monotónico; `Generation` invalida eventos de una sesión vaciada; `Revision` impide que un callback antiguo sobrescriba una respuesta nueva. Un evento terminal no vuelve a pendiente y una actualización tardía no recrea un ID eliminado.
- Pause impide admitir nuevos intercambios. Los ya admitidos pueden terminar y el proxy sigue reenviando tráfico.
- El almacén acepta cambios sin esperar al dispatcher. Un cambio por ID representa la revisión más reciente. Si la lista de deltas supera su capacidad, la proyección vuelve a consultar el estado retenido: se omiten estados intermedios, no peticiones. La UI publica típicamente cada 33 ms; no hay una tarea por evento.
- La retención admite 10.000, 50.000 o 100.000 entradas, edad máxima opcional y presupuesto estimado de memoria. Una expulsión visible no equivale a un evento perdido. Los pins están acotados e igualmente sujetos a límites de seguridad.

## Política HTTP

Titanium materializa y descomprime el cuerpo completo en `GetRequestBody`/`GetResponseBody` ([código exacto](https://github.com/justcoding121/titanium-web-proxy/blob/3.1.1397/src/Titanium.Web.Proxy/EventArguments/SessionEventArgs.cs)). ProxyGuy solo usa estas APIs para cuerpos HTTP/1 con un `Content-Length` inequívoco de hasta 512 KiB, codificación identity y cupo de captura. No los usa con `Expect: 100-continue`. gzip, deflate, Brotli, chunked, SSE y HTTP/1 de longitud desconocida no se materializan para inspección. Esos cuerpos siguen la ruta normal de reenvío del motor. El motor puede normalizar cabeceras de conexión/negociación; ProxyGuy no promete equivalencia byte a byte de toda la sesión.

El modelo diferencia bytes declarados y bytes conservados. Cuerpos de hasta 8 KiB se conservan en memoria; los demás se almacenan por ejecución, generación, ID y dirección en la caché. Cuota de disco configurable, 256 MiB inicial. La retención libera referencias; la limpieza de archivos se encola fuera de la UI. Clear invalida una generación entera. Guardar el cuerpo original requiere que exista completo. Raw es una reconstrucción de mensajes a partir de los campos observados, no una captura PCAP.

Se almacena UTC y se usan marcas monotónicas para las duraciones. Los tiempos medidos van del callback inicial hasta las cabeceras vistas por el proxy y hasta `AfterResponse`. No equivalen a tiempos de aplicación cliente ni a DNS/Connect/TLS desglosados. Los delays de reglas afectan al tiempo observado.

# Captura, retención y cuerpos

## Publicación

`BeforeRequest` abre el intercambio, `BeforeResponse` captura las cabeceras de respuesta y `AfterResponse` publica el estado terminal. `AfterResponse` se ejecuta también en el `finally` de HTTP/1.1 en [Titanium 3.1.1397](https://github.com/justcoding121/titanium-web-proxy/blob/3.1.1397/src/Titanium.Web.Proxy/RequestHandler.cs). CONNECT no descifrado se representa como acuse de túnel; no prueba que el TLS remoto haya terminado. El adaptador registra errores por clase y no activa HTTP/2 de Titanium.

- ID monotónico; `Generation` invalida eventos de una sesión vaciada; `Revision` impide que un callback antiguo sobrescriba una respuesta nueva. Un evento terminal no vuelve a pendiente y una actualización tardía no recrea un ID eliminado.
- Pause impide admitir nuevos intercambios. Los ya admitidos pueden terminar y el proxy sigue reenviando tráfico.
- El almacén acepta cambios sin esperar al dispatcher. Un cambio por ID representa la revisión más reciente. Si la lista de deltas supera su capacidad, la proyección vuelve a consultar el estado retenido: se omiten estados intermedios, no peticiones. La UI publica típicamente cada 33 ms; no hay una tarea por evento.
- La retención admite 10.000, 50.000 o 100.000 entradas, edad máxima opcional y presupuesto estimado de memoria. Una expulsión visible no equivale a un evento perdido. Los pins están acotados e igualmente sujetos a límites de seguridad.

## Política HTTP

Titanium materializa y descomprime el cuerpo entero en `GetRequestBody`/`GetResponseBody`; la captura normal no los llama. El adaptador observa el payload reenviado por HTTP/1, limita el staging y, tras copiar, guarda un cuerpo completo o un prefijo. Solo el editor de breakpoint usa la lectura completa, para texto identity con longitud inequívoca y un límite de 64 KiB. Los bytes codificados y decodificados, el disco y la caché inline se acotan por separado. Ver [BODY-CAPTURE.md](BODY-CAPTURE.md).

El modelo distingue bytes declarados, observados y conservados. La retención libera referencias; la limpieza de archivos se encola fuera de la UI. Clear invalida una generación entera. Guardar/repetir el cuerpo original requiere que exista completo. Raw se reconstruye con los campos observados y no promete exactitud de framing ni PCAP.

Se almacena UTC y se usan marcas monotónicas para las duraciones. Los tiempos medidos van del callback inicial hasta las cabeceras vistas por el proxy y hasta `AfterResponse`. No equivalen a tiempos de aplicación cliente ni a DNS/Connect/TLS desglosados. Los delays de reglas afectan al tiempo observado.

# Verificación

## Suite portátil

```powershell
dotnet test tests/ProxyGuy.Tests/ProxyGuy.Tests.csproj -c Release
```

Ejercita normalización/consultas, orden numérico, generaciones y revisiones, estado terminal y retención, cuerpos en disco y cancelación, reglas SSL, breakpoints, redacción/exportación, lease de Windows simulado y recuperación PHP con archivos temporales. No instala certificados ni modifica el registro real.

Resultado Windows x64, Release: **144/144**. Incluye round-trip de sesión, importación HAR, diff estructural, búsqueda en cuerpos, jerarquía PSL y árbol JSON. xUnit 2.9.2/runner 2.8.2 y Microsoft.NET.Test.Sdk 17.11.1 son dependencias solo de pruebas, compatibles con .NET 8; no se añadió un paquete de runtime.

Tras los cambios finales a la importación cancelable y exclusión por autoridad, la ejecución focal de `SessionArchiveTests` y `TrafficSessionTests` pasó **22/22**.

## Windows: integración real con loopback

Compila con un `ApplicationId` aislado y uno de los directorios `AppxPackage` explicados en el README:

```powershell
$out = Join-Path $env:TEMP 'ProxyGuy-Overhaul-Validation'
dotnet build ProxyGuy.csproj -c Release -o "$out/app" `
  -p:ApplicationId=com.companyname.proxyguy.overhaulvalidation `
  "-p:AppxMSBuildToolsPath=$pri"
powershell -NoProfile -ExecutionPolicy Bypass -File tests/Smoke-Windows.ps1 `
  -App "$out/app/ProxyGuy.exe" -ScreenshotDirectory "$out/screens"
```

Necesita un escritorio interactivo de Windows y Windows App Runtime 1.5. El puerto 9090 debe estar libre, sin otra instancia de ProxyGuy y sin habilitar la toma global en la identidad de validación. La prueba levanta un origen loopback efímero y usa UI Automation y `curl.exe`. No contacta servicios públicos.

El build Release de Windows x64 terminó con **0 advertencias y 0 errores**. El smoke comprobó seis rutas reales: GET, POST con conservación del cuerpo, chunked, gzip, 204 y 503. También verificó filtros de método y cuerpo, ancho de la columna ID (96 → 176 px), dos valores de un header repetido, Pretty y expansión del árbol JSON, cambio de tema, pausa sin interrumpir el tráfico, reinicio y liberación del listener al cerrar.

## Matriz manual restante

1. En un perfil Windows descartable, configura un proxy anterior y un `ProxyOverride`, agrega PAC, habilita temporalmente *System proxy on start* y verifica restauración tras Stop, cierre y reinicio después de terminar el proceso. Cambia el valor desde fuera mientras está activo y verifica que se informa conflicto sin sobrescribirlo. El lease tiene regresiones aisladas; este procedimiento comprueba WinINet real.
2. Con un origen HTTPS local que ya sea de confianza para ese perfil, abre Tools → Root certificate, verifica la huella, instala la CA pública con consentimiento, añade el host exacto en SSL Proxying y repite la petición con un cliente que confíe en la CA. Verifica que quitar la regla deja solo CONNECT, que un certificado de upstream inválido falla y que quitar confianza solo retira la huella actual.
3. Valida Composer, Pause/Continue/Abort/timeout de breakpoint, Map Local (headers repetidos/HEAD/204/archivo eliminado) y exportación/cancelación con archivos locales. Comprueba que ningún envío ocurre hasta una acción explícita del usuario.
4. Revisa modos de inspector y splitters a 1280×720, 1366×768, 1920×1080, 2560×1440 y 3840×2160, al 100/125/150/200 %. Incluye teclado, narrador, estado vacío y errores. Valida macOS por separado con el workload Mac Catalyst; no se verificó en el equipo Windows.

## Alcance por superficie

| Superficie | Evidencia y límites |
|---|---|
| Captura y ciclo de vida | El smoke de loopback verifica HTTP y el listener. La matriz anterior cubre restauración real WinINet y confianza HTTPS, aún no ejecutadas. |
| Sesión y consistencia | Pruebas automatizadas de retención, pins, pausa, generaciones, revisiones terminales, rechazo de eventos tardíos, coalescencia y ausencia de duplicados bajo concurrencia sintética. No prueban todos los fallos del transporte. |
| Navegación y virtualización | Grids de viewport finito con `CollectionView`. Falta medir estabilidad del scroll y selección bajo ráfagas sostenidas, coste del filtro hasta la pantalla y latencia p95 de selección. |
| Herramientas y preferencias | Regresiones portátiles de reglas, redacción y formatos, diff, inspector y leases. Pendiente el recorrido completo de herramientas, paneles y preferencias en Windows y macOS. |

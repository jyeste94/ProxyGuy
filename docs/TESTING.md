# Verificación

## Suite portátil

```powershell
dotnet test tests/ProxyGuy.Tests/ProxyGuy.Tests.csproj -c Release
```

Ejercita normalización/consultas, orden numérico, generaciones y revisiones, estado terminal y retención, cuerpos en disco y cancelación, reglas SSL, breakpoints, redacción/exportación, lease de Windows simulado y recuperación PHP con archivos temporales. No instala certificados ni modifica el registro real.

Resultado de 2.1 en Windows x64, Release: **188/188**. Incluye retención concurrente, import/export, lease, body taps y límites de codificación, CodeViewer y navegación por paths. No instala confianza ni escribe configuraciones personales.

## Windows: integración real con loopback

Compila una identidad de laboratorio en un directorio separado, con un `AppxPackage` indicado en el README. `ProxyGuy.Validation` identifica este build; no lo distribuyas.

```powershell
$out = Join-Path $env:TEMP 'ProxyGuy-Overhaul-Validation'
dotnet build ProxyGuy.csproj -c Release -o "$out/app" `
  -p:ProxyGuyValidation=true -p:ApplicationId=com.companyname.proxyguy.overhaulvalidation `
  "-p:AppxMSBuildToolsPath=$pri"
powershell -NoProfile -ExecutionPolicy Bypass -File tests/Smoke-Windows.ps1 `
  -App "$out/app/ProxyGuy.exe" -ScreenshotDirectory "$out/screens"
```

Necesita un escritorio interactivo de Windows y Windows App Runtime 1.5. El puerto 9090 debe estar libre, sin otra instancia de ProxyGuy y sin habilitar la toma global en la identidad de validación. La prueba levanta un origen loopback efímero y usa UI Automation y `curl.exe`. No contacta servicios públicos.

La prueba captura GET, POST, gzip, chunked, longitud desconocida y una respuesta grande con límite, valida filtros y el inspector nativo, cambia tema y verifica pausa, reinicio y cierre. `-VerifyTools` agrega escenarios de Map Local, Breakpoints y Composer. Véanse los resultados ejecutados en [2.1](PROXYGUY-2.1-QUALITY-REPORT.md).

`tests/Smoke-Https.ps1` valida HTTPS con un trust store por cliente; sigue [HTTPS-VALIDATION.md](HTTPS-VALIDATION.md). `tests/Validate-WindowsProxyLease.ps1` ejecuta transacciones de Windows en una clave HKCU descartable sin tocar Internet Settings. `tests/Measure-Windows.ps1` exige un build de laboratorio; resultados y parámetros en [UI-PERFORMANCE.md](UI-PERFORMANCE.md).

## Matriz manual restante

1. En un perfil Windows descartable, configura un proxy anterior y un `ProxyOverride`, agrega PAC, habilita temporalmente *System proxy on start* y verifica restauración tras Stop, cierre y reinicio después de terminar el proceso. Cambia el valor desde fuera mientras está activo y verifica que se informa conflicto sin sobrescribirlo. El lease tiene regresiones aisladas; este procedimiento comprueba WinINet real.
2. Con un origen HTTPS local que ya sea de confianza para ese perfil, abre Tools → Root certificate, verifica la huella, instala la CA pública con consentimiento, añade el host exacto en SSL Proxying y repite la petición con un cliente que confíe en la CA. Verifica que quitar la regla deja solo CONNECT, que un certificado de upstream inválido falla y que quitar confianza solo retira la huella actual.
3. Valida Composer, Pause/Continue/Abort/timeout de breakpoint, Map Local (headers repetidos/HEAD/204/archivo eliminado) y exportación/cancelación con archivos locales. Comprueba que ningún envío ocurre hasta una acción explícita del usuario.
4. Revisa modos de inspector y splitters a 1280×720, 1366×768, 1920×1080, 2560×1440 y 3840×2160, al 100/125/150/200 %. Incluye teclado, narrador, estado vacío y errores. Valida macOS por separado con el workload Mac Catalyst; no se verificó en el equipo Windows.

## Alcance por superficie

| Superficie | Evidencia y límites |
|---|---|
| Captura y ciclo de vida | HTTP y HTTPS selectivo verificados con WinUI y loopback, incluida confianza por cliente. 100 ciclos de captura/pausa/reinicio. WinINet y confianza instalada en Windows siguen reservados al perfil descartable. |
| Sesión y consistencia | Pruebas automatizadas de retención, pins, pausa, generaciones, revisiones terminales, rechazo de eventos tardíos, coalescencia y ausencia de duplicados bajo concurrencia sintética. No prueban todos los fallos del transporte. |
| Navegación y virtualización | `CollectionView` con viewport finito y hasta 28 filas realizadas en las cargas A/B/C. Latencia de selección y límites de automatización en [UI-PERFORMANCE.md](UI-PERFORMANCE.md). |
| Herramientas y preferencias | Regresiones portátiles de reglas, redacción y formatos, diff, inspector y leases. Pendiente el recorrido completo de herramientas, paneles y preferencias en Windows y macOS. |

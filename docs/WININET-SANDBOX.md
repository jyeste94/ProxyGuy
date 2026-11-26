# WinINet real en un entorno descartable

No ejecutar sobre el perfil personal. En el equipo de 2.2 no se encontró Windows Sandbox utilizable ni una VM descartable autorizada. Las regresiones en la clave temporal HKCU pasaron, pero **no certifican WinINet/PAC**. Se comprobó que el nuevo script rechaza este host antes de lanzar un proceso o acceder a Internet Settings.

1. Prepara carpetas locales nuevas solo con el script, la compilación Windows x64 **sin** `ProxyGuy.Validation` y los instaladores offline de .NET 8 y Windows App Runtime 1.5. No compartas repositorios, perfiles o certificados. Sigue las [opciones de Windows Sandbox](https://learn.microsoft.com/en-us/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-configure-using-wsb-file): usa `<Networking>Disable</Networking>`, mapea la entrada como `ReadOnly` y usa una segunda carpeta de salida descartable para el JSON. Instala las dependencias **dentro** del guest. No distribuyas la compilación de prueba.
2. Abre Internet Options → Connections → LAN settings. Para las corridas correspondientes configura un proxy anterior no productivo, exclusiones, una URL PAC loopback y/o autodetección. El script comprueba las opciones efectivas con `InternetQueryOptionW`, además de tipos, valores y blobs persistidos. No prueba la ejecución de JavaScript de un PAC ni acceso a Internet.
3. Desde PowerShell **dentro del Sandbox**, ejecuta las siguientes pruebas. Usa un guest nuevo para cada configuración si dejó algún arrastre; usa un nombre de informe nuevo para cada caso.

```powershell
.\Validate-WinInet-Sandbox.ps1 -App C:\Test\ProxyGuy.exe -Scenario Stop -Report C:\Evidence\stop.json -ExpectProxy -ExpectBypass
.\Validate-WinInet-Sandbox.ps1 -App C:\Test\ProxyGuy.exe -Scenario Close -Report C:\Evidence\close.json -ExpectPac
.\Validate-WinInet-Sandbox.ps1 -App C:\Test\ProxyGuy.exe -Scenario Terminate -Report C:\Evidence\terminate.json -ExpectAutodetect
.\Validate-WinInet-Sandbox.ps1 -App C:\Test\ProxyGuy.exe -Scenario Conflict -Report C:\Evidence\conflict.json
.\Validate-WinInet-Sandbox.ps1 -App C:\Test\ProxyGuy.exe -Scenario PortOccupied -Report C:\Evidence\occupied.json
.\Validate-WinInet-Sandbox.ps1 -App C:\Test\ProxyGuy.exe -Scenario InitializationFailure -Report C:\Evidence\init-failure.json
```

Las confirmaciones son acciones nativas en ProxyGuy o Windows. El script conserva el handle del proceso original, comprueba el PID propietario del listener y lo termina solo para `Terminate`. `InitializationFailure` bloquea el archivo de staging del diario **en el guest** y verifica que no cambia la configuración ni queda el puerto ocupado. `Conflict` exige una configuración externa distinta y verifica que no la sobrescribe. Conserva el resultado aunque falle; no rebajes las aserciones para convertir un resultado en éxito. La prueba de confianza HTTPS debe usar la [guía separada](HTTPS-VALIDATION.md); el script no toca certificados.

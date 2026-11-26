# Validación de HTTPS en Windows

## Dos relaciones de confianza

1. **Cliente → ProxyGuy:** el cliente confía en la CA pública de ProxyGuy, no en su clave. La prueba aplica `X509ChainPolicy.CustomRootTrust` solo a un `SocketsHttpHandler` descartable. El almacén personal y las CA del sistema no se modifican.
2. **ProxyGuy → origen:** se respeta la validación normal. Para una CA privada de desarrollo se puede aprobar un único certificado público y su huella desde **SSL proxying → Trust origin CA…**, en una regla de host exacto. No afecta túneles opacos, comodines ni otras aplicaciones. Se mantiene la comprobación del nombre, vigencia, EKU y cadena. La CA privada aplica a nuevas conexiones; reinicia cliente/proxy para descartar conexiones persistentes al cambiar reglas.

`CONNECT` muestra si faltó una regla coincidente, no pudo cargarse la CA, IPv6 exige túnel o se habilitó la inspección. El código 200 de CONNECT es un acuse, no una garantía de TLS correcto. Para contenido ausente revisa la regla, confianza del cliente, alertas TLS, persistencia de conexiones y pinning. No elimines la validación ni desactives pinning para sortear un error.

## Prueba reproducible sin cambios personales

```powershell
$out = Join-Path $env:TEMP 'ProxyGuy-21'
dotnet build ProxyGuy.csproj -c Release -p:ProxyGuyValidation=true -o "$out/lab" "-p:AppxMSBuildToolsPath=$pri/"
dotnet build tests/LoopbackTls/LoopbackTls.csproj -c Release -o "$out/tls"
powershell -NoProfile -ExecutionPolicy Bypass -File tests/Smoke-Https.ps1 `
  -App "$out/lab/ProxyGuy.exe" -Fixture "$out/tls/LoopbackTls.dll" -Screenshot "$out/screens/https.png"
```

El ejecutable de laboratorio ignora cambios de proxy, PHP y confianza de Windows; requiere `PROXYGUY_VALIDATION_DIR`. El script crea y elimina ese perfil y arranca tres listeners Kestrel en `127.0.0.1`: certificado válido, caducado y con nombre incorrecto. Nunca instala una CA de pruebas. No reutilices el directorio de laboratorio para distribuir una Release.

## Defecto encontrado

En WinUI real, HTTPS fallaba antes de enviar una respuesta de origen con `AuthenticationException` en `SslStreamPal.AcquireServerCredentials`. Schannel no podía usar la clave de hoja proporcionada antes. Windows ahora abre cada hoja de laboratorio/desarrollo mediante un contenedor temporal de usuario de Schannel (sin `PersistKeySet`), con PKCS#12 cifrado solo en memoria; el root se firma desde una clave protegida por DPAPI y no se exporta al cliente. La ruta del motor para guardar hojas usa un cache que **no escribe archivos**. No se afirma limpieza de contenedores de Schannel tras terminar el proceso a la fuerza.

**Resultado:** el cliente usó la CA únicamente para sus propias conexiones. El smoke WinUI pasó también la selección del POST, headers de ambos lados, Pretty JSON de request/response, manejo de puerto ocupado, persistencia estable de la CA en el segundo arranque y CONNECT opaco al deshabilitar la regla.
La prueba de transporte, ejecutada en WinUI, validó rechazo sin confianza del cliente, POST/PUT con payload y headers, reutilización de conexión del origen, ocho peticiones concurrentes, túnel para IP sin regla y rechazo de certificado caducado/nombre erróneo. La matriz de instalación/retirada **real** en `CurrentUser\Root` sigue reservada a un usuario descartable: compara la huella SHA-256, instala la CA pública con confirmación, verifica con un cliente de ese perfil y retira exactamente esa huella. No cambies el almacén personal.

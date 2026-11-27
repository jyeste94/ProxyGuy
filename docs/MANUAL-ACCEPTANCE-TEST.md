# Aceptación manual de ProxyGuy 2.2.1 — 15–20 min

Usa exclusivamente los endpoints de este documento y datos ficticios. No habilites **System proxy on start**, no instales una CA en el sistema y no abras un HAR con datos de trabajo. Detén otra instancia antes de empezar. Puedes usar un build de laboratorio para repetir las pruebas sin escribir en el perfil habitual; el portable de evaluación usa el perfil normal.

## 1. Arranque y tráfico local — 4 min

Abre `ProxyGuy.exe` desde el directorio extraído, no como administrador. Debe indicar **Stopped** y no tomar el proxy. En **Settings**, comprueba el puerto y pulsa **Start proxy**. El estado debe indicar `127.0.0.1:<puerto> · Manual proxy`.

Desde la raíz del repositorio, lanza el origen en una terminal y déjalo ejecutándose:

```powershell
$dir = Join-Path (Get-Location) 'artifacts/manual'
New-Item -ItemType Directory -Path $dir -Force | Out-Null
$manifest = Join-Path $dir "origin-$([guid]::NewGuid()).json"
dotnet run --project tests/LoopbackTls/LoopbackTls.csproj -c Release -- manual-origin $manifest
```

En otra terminal, usa la ruta del manifiesto que acabas de generar y el puerto de ProxyGuy. `localhost` y `127.0.0.1` prueban dos autoridades diferentes sin DNS externo.

```powershell
$manifest = 'RUTA_DEL_MANIFIESTO_GENERADO'
$origin = Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json
$port = 9090
$opts = @('--silent','--show-error','--max-time','8','--noproxy','proxyguy-invalid.test','--proxy',"http://127.0.0.1:$port")
$ip = "http://127.0.0.1:$($origin.Http)/acceptance"
$local = "http://localhost:$($origin.Http)/acceptance"
$payload = "$manifest.payload.json"
[IO.File]::WriteAllText($payload, '{"user":"ficticio","payload":"demo-221"}')
curl.exe @opts "$ip/items?order=1"
curl.exe @opts -X POST -H 'Authorization: Bearer ficticio-sin-validez' -H 'Content-Type: application/json' --data-binary "@$payload" "$local/auth"
curl.exe @opts -X PUT -H 'Content-Type: application/json' --data-binary "@$payload" "$ip/items"
curl.exe @opts -X DELETE "$local/items"
curl.exe @opts --compressed "$ip/gzip"
curl.exe @opts -o NUL -w '%{http_code}\n' "$local/error"
curl.exe @opts -o NUL -w '%{http_code}\n' "$ip/empty"
curl.exe @opts -o NUL -w '%{size_download}\n' "$ip/large"
```

Espera 503 y 204 en los dos casos de estado. El último descarga algo más de 2 MiB; la vista previa puede limitarse, pero el cliente debe recibir la respuesta completa. Este fixture no autentica ni guarda datos; POST/PUT/DELETE son operaciones ficticias.

## 2. Navegación, scroll y selección — 6 min

- Selecciona ambas autoridades y **All**. Favorita una, búscala por nombre y confirma que conserva el puerto. Desde **Structure**, entra a `/acceptance`, vuelve al host y compara **This endpoint** con el alcance por prefijo. No deben cambiar los contadores totales al retroceder.
- Deja Follow Live desactivado. Genera tráfico concurrente en la segunda terminal: `1..150 | ForEach-Object { curl.exe @opts -o NUL "$ip/items?sequence=$_"; Start-Sleep -Milliseconds 60 }`. Selecciona un intercambio anterior, desplázate con rueda, barra y Page Up/Down; usa Home/End y flechas con foco en la tabla. No deberían volver a la cola ni cambiar la selección por sí solos. Prueba **Columns** ensanchando Path y desplaza horizontalmente la cabecera; las filas deben quedar alineadas.
- Selecciona filas consecutivas rápidamente, incluida una petición `/pending` enviada desde la otra terminal. Cambia inspector de Request a Response. Verifica que URL, cabeceras, cuerpo JSON y `X-TLS-Origin` repetida pertenecen al intercambio elegido. Revisa un 503, un 204 sin cuerpo, gzip y vista previa grande. Copia cURL y cuerpo a un editor local; usa Composer solo con la URL del fixture.
- Activa Follow Live con ID descendente. Debe seguir la fila nueva sin seleccionarla. Navega hacia peticiones antiguas y confirma que se suspende. Repite una búsqueda `method:POST status:2xx`, limpia el filtro y cambia el orden. Una selección que el filtro oculta no debe dejar visible su inspector; si sobreviven otras filas seleccionadas, la vista debe mostrar una de ellas.
- Para comprobar expulsiones sin modificar el perfil normal, usa `Measure-Windows.ps1 -ScrollAtCapacity -VerifyScrollAnchor` con un build de laboratorio, un puerto libre y un directorio nuevo. Al expulsar el ID seleccionado solo debe quedar otra selección superviviente; ninguna fila posterior debe heredar su inspector.

## 3. HAR y TLS autorizado — 6 min

1. Desde Tools guarda un HAR de sesión en `artifacts/manual`. Repite con un dominio, un filtro, dos filas seleccionadas y una sola petición. Activa el generador de la sección anterior mientras guardas una vez. Comprueba que el diálogo está delante, permite cancelar y confirma explícitamente si vuelves a guardar sobre el mismo nombre. Un intento cancelado no debe alterar el HAR anterior.
2. Analiza el archivo con `Get-Content -Raw -LiteralPath $har | ConvertFrom-Json` y recorre `log.entries`. Confirma que las URLs corresponden al scope, que `log.version` es `1.2` y que no aparece el valor ficticio de `Authorization` en un export redactado.
3. Para HTTPS, añade una regla exacta `localhost` en **SSL proxying** e importa **solo como confianza de origen de esa regla** el certificado público `$manifest.origin.cer`. En **Tools → Root certificate**, exporta la CA pública de ProxyGuy a un archivo, sin instalarla. Desde la segunda terminal:

   ```powershell
   $pem = 'RUTA_PEM_PUBLICO_DE_PROXYGUY'
   dotnet run --project tests/LoopbackTls/LoopbackTls.csproj -c Release -- captured $manifest $pem $port
   ```

   El cliente usa confianza propia, no el almacén Windows. Filtra `url:tls-post` y confirma HTTPS, POST y el JSON. Desactiva la regla al terminar; los nuevos CONNECT no deben exponer el cuerpo TLS.

## 4. Pausa, cierre y limpieza — 2 min

Pausa la grabación y ejecuta un GET: debe responder sin sumar una fila. Reanuda y verifica un GET nuevo. Prueba **Clear** con confirmación y comprueba que no reaparece una selección antigua. Pulsa **Stop proxy**, verifica que el cliente ya no conecta y cierra la ventana. Detén el fixture con Ctrl+C. Elimina únicamente las carpetas y HAR de esta prueba cuando ya no los necesites.

Anota la versión, escala de pantalla, pasos exactos y estado final. Distingue «no se encontró el control», «entrada enviada sin estado observado» y comportamiento erróneo confirmado en pantalla.

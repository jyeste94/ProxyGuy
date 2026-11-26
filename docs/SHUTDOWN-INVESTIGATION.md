# ProxyGuy 2.2 — investigación del cierre

## Evidencia histórica, no causa

En 2.1 llegaron al origen las primeras 104.046 peticiones consecutivas de la prueba de 100/s. La última muestra del PID original precedió a errores de conexión a los 17 min 20 s. Salió con código 0 y no hubo un evento Windows Application Error/.NET Runtime atribuible en la ventana revisada. Un segundo proceso usó después el puerto y su tramo no demuestra continuidad. Nada de esto distingue cierre de ventana, automatización, cierre de sesión o una solicitud externa; tampoco demuestra un fallo de GC o de red como causa primaria.

La investigación encontró dos rutas explícitas: `MainViewModel.ExitApplication` → `Application.Quit()` y `Measure-Windows.ps1` → `CloseMainWindow()`/terminación tras su período de gracia. WinUI encadena `AppWindow.Closing` → shutdown → `Window.Destroying`; Mac Catalyst tiene su propio callback de destrucción. Una excepción no controlada no se marca como manejada para mantener vivo el proceso.

## Logs correlacionados

Solo el build aislado acepta `PROXYGUY_RUN_ID` y ruta absoluta `PROXYGUY_LIFECYCLE_PATH`. `app-lifecycle.jsonl` registra inicio, creación/activación/desactivación/cierre/destrucción, motivo observable, shutdown, listener, cambios de grabación, fallo de proyección, excepción fatal y salida. Incluye PID, creación UTC, sesión, secuencia monotónica, última actividad/heartbeat y un GUID distinto por adquisición del listener. El heartbeat se emite cada cinco segundos. Excepciones: tipo y HRESULT, no mensaje ni payload.

`harness-journal.jsonl` registra acciones del runner, incluida la intención de enviar el cierre antes de publicarla; `watchdog.jsonl` registra identidad y ownership del puerto. Un `WindowClosing` no identifica al emisor de `WM_CLOSE`. Un `ProcessExit` ausente no prueba un kill: el proceso no siempre puede escribir. Atribuir un nuevo fallo exige cruzar ambas fuentes y el último heartbeat, no inferir por código 0.

El supervisor invalida resultados si faltan el proceso original, el origen o el listener esperado. No se deshabilita el cierre normal. Si se reproduce, conservar los tres logs, Event Viewer del intervalo y el resultado del generador antes de iniciar otra instancia. No publicar dumps con tráfico, tokens o claves de laboratorio.

## Repetición de 30 minutos

El PID 6044 (creación `2026-11-26T21:35:47.8513126Z`) conservó el listener 19229 durante la ventana completa y validó exactamente 180.000 intercambios, sin error de cliente. El watchdog observó 1.793 comprobaciones de puerto, 361 heartbeats y una brecha máxima de heartbeat de 5.021,55 ms. `RunnerCloseRequested` solo aparece tras la ventana de carga; la secuencia WinUI de shutdown llega a `ListenerStopped`, `ShutdownCompleted`, `WindowDestroyed` y `ProcessExit`, código 0. No se reprodujo el cierre espontáneo en esa ejecución. La corrida global quedó **invalid** por acciones UIA no observadas, no por pérdida de identidad ni transporte. Esto no atribuye ni cierra por sí solo el incidente de 2.1.

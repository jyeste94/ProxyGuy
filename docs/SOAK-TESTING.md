# Prueba continuada en Windows

Usa una compilación Release de laboratorio y un escritorio interactivo dedicado. Cierra instancias anteriores; reserva un puerto y un directorio nuevo por ejecución. No se adquiere el proxy global, no se instala confianza y los dos orígenes son Kestrel IPv4 loopback.

```powershell
$script = '.\tests\Measure-Windows.ps1'
& $script -App $app -OutputDirectory "$out\proof" -ProxyPort 19320 -ProveLab
& $script -App $app -OutputDirectory "$out\soak-30" -ProxyPort 19321 -SustainedMinutes 30 -RetentionLimit 50000
& $script -App $app -OutputDirectory "$out\soak-60" -ProxyPort 19322 -SustainedMinutes 60 -RetentionLimit 100000
```

`-ProveLab` ejecuta 25 s a 100/s. Los escenarios de 30 y 60 minutos planifican 180.000 y 360.000 peticiones; el segundo intenta exportación HAR periódica mediante el picker (no pasar `-SkipExport` para evaluar ese requisito). Selección, filtros, navegación por autoridad y scroll se registran como acciones observadas o no observadas. Estos comandos son carga constante; no equivalen a los 120 minutos mixtos con TLS, inactividad y Clear/Pause. No unir resultados de procesos distintos.

El runner y el generador retienen exclusión por puerto hasta salir. El watchdog independiente vigila handles con PID/creación, mismo Run ID, secuencia y cadencia de heartbeat, GUID del listener y el PID que posee el puerto TCP. Una salida prematura cancela la carga al detectarse; `requests.csv` parcial se conserva pero el escenario queda inválido. El resultado para distribución requiere `run.json` sin error, contadores coherentes, periodo completo y revisión de acciones UI y logs. Los p95 de aplicación son máximos de ventanas completas y no miden FPS.

Los artefactos crudos son locales. El directorio `profile` puede contener una CA de laboratorio y otros datos de prueba: no copiarlo al repo ni a un ZIP. Ver [investigación de cierre](SHUTDOWN-INVESTIGATION.md).

## Controles 2.2.1

```powershell
& $script -App $app -OutputDirectory "$out\sweep" -ProxyPort 19325 -InteractionSweep
& $script -App $app -OutputDirectory "$out\selection" -ProxyPort 19326 -SelectionBurst
& $script -App $app -OutputDirectory "$out\capture-100k" -ProxyPort 19327 -Scenario None -FilterAt100k -PerformanceOnly
& $script -App $app -OutputDirectory "$out\filter-100k" -ProxyPort 19328 -Scenario None -FilterAt100k
```

No ejecutes dos escenarios WinUI juntos. `-PerformanceOnly` conserva las ventanas de tráfico y deja deshabilitado el observador durante la carga; `-FilterAt100k` sin él ejecuta las interacciones comparables al resultado histórico. `-InteractionSweep` prueba niveles de 1.000, 10.000, 50.000 y 100.000. El diario de fases `ui-actions.jsonl` separa descubrimiento, entrada, observación y estado terminal. El diario nativo `viewport.jsonl` se correlaciona con reloj monotónico, no es un sustituto del teclado/ratón.

`-InteractionSweep -SweepSize 100000` repite solo ese nivel desde un perfil nuevo; usa también `1000`, `10000` o `50000` para separar fallos de la carga o de la transición Clear. El barrido usa un presupuesto de metadatos de 192 MiB solo en el perfil de laboratorio: la precarga a 100.000 usa además 350/s. Los comparables de filtro/soak conservan los 128 MiB de referencia. Una precarga que no envía lo planificado o que no alcanza el recuento requerido no se contabiliza como éxito de interfaz.

### Sesión mixta de 120 min

En otro escritorio de pruebas, con un build marcado y el fixture `LoopbackTls.dll` de [aceptación manual](MANUAL-ACCEPTANCE-TEST.md):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/Soak-MixedWindows.ps1 `
  -App $app -Fixture $fixture -OutputDirectory "$out\mixed-120" -ProxyPort 19324
```

Cuatro bloques de 20 min de ráfagas HTTP mixtas con pruebas HTTPS seguidas de 10 min sin carga. Antes de empezar, añade solo el host exacto `localhost` y la CA de origen del fixture a esa regla, y exporta únicamente la CA pública de ProxyGuy para el cliente aislado. Sigue los avisos para observar inspector, Pause/Resume, Clear, Composer y HAR real; registra esos resultados por separado. Entre bloques detén y reinicia el listener desde la misma ventana, sin reemplazar el proceso. `phases.jsonl` comprueba el PID original y el estado del puerto y `lifecycle.jsonl` distingue listeners; el tiempo empleado en contestar prompts no cuenta como carga ni inactividad verificada. Un smoke acortado usa `-TrafficSeconds 15 -IdleSeconds 5`; no equivale a 120 min.

## Corrida de 30 minutos ejecutada

`%TEMP%\ProxyGuy-22-ffcde5e\soak-22`: primer build con virtualización e instrumentación de identidad. En un solo proceso: 180.000 iniciadas, validadas y recibidas, 0 errores, 50.000 retenidas, 130.000 expulsadas, 0 activas al drenar. Salida ordenada solicitada por el runner, código 0. El watchdog cubrió 361 heartbeats y 1.793 comprobaciones del mismo listener; ver [investigación](SHUTDOWN-INVESTIGATION.md).

El veredicto del protocolo es **Failed** por interfaz: dominios 30/30, filtros 28/30, scroll 5/30 y selección 8/30 dentro de la ventana. Esto separa red y continuidad verificadas de una interfaz sostenida no verificada. El proceso siguió recibiendo exactamente 100/s hasta el final. No se encadenaron reinicios para completar la cifra.

Durante la retención estable, el working set mediano subió de 454,6 a 505,0 MiB entre las primeras y últimas 60 muestras de cinco segundos en capacidad; el heap administrado estimado de 113,3 a 114,0 MiB. Picos: 522,2 MiB de working set y 130,2 MiB administrados. No se demostró un plateau de memoria nativa ni una fuga. No se declara ejecutado el soak de 60 ni el de 120 minutos mixtos.

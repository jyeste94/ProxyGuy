# Rendimiento de WinUI — ProxyGuy 2.1

## Protocolo

El generador .NET 8 y Kestrel ejecutan procesos independientes, con dos puertos IPv4 loopback. Un cuarto proceso muestrea CPU y memoria de origen, generador, app y automatización. `requests.csv` registra tiempos QPC planificado/inicio/fin, respuesta validada o error y puerto elegido. `ui-actions.jsonl` declara si la interacción se observó durante su ventana. No se redirige el proxy global. No se usan servidores públicos, ni se minimiza la ventana durante la prueba.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests/Measure-Windows.ps1 `
  -App "$out/lab/ProxyGuy.exe" -OutputDirectory "$out/measure-21" -ScrollAtCapacity -Cycles 100
```

`-Smoke` acorta las ventanas a 8/8/4 s. Usa `-Scenario A`, `B` o `C` para aislar una carga, o `-Scenario None` para ejecutar solo `-ScrollAtCapacity`, `-FilterAt100k`, `-Cycles` o `-SustainedMinutes`. Usa un directorio nuevo por ejecución. La prueba de 30 minutos (`-Scenario None -SustainedMinutes 30`) requiere un escritorio interactivo dedicado, sin bloqueo de pantalla. Espera a `run.json` y al fin del generador antes de reusar un puerto; que WinUI se cierre no significa que haya terminado el escenario. El build de laboratorio solo escribe métricas con una ruta absoluta en `PROXYGUY_METRICS_PATH`.

| Medida de app | Fronteras |
|---|---|
| `captureToUi` | Timestamp al admitir metadatos → inserción en la colección de UI; no mide filas excluidas o píxeles presentados por DWM. |
| `dispatch` / `batch` | Solicitud de dispatch → entrada al callback; tiempo sincrónico de aplicar colecciones/bindings dentro del callback. |
| `domainSelection` / `filter` | Solicitud UI → aplicación de proyección; el filtro escrito incluye debounce y los reemplazos cancelados no aportan muestra. |
| `requestSelection` / `inspector` | Actualización de metadatos desde selección → publicación al VM; lectura/decodificación asincrónica vigente → publicación. No mide el lexer ni composición. |
| `dirtyRows` / `realizedRows` | Revisiones incluidas en el lote / grids de fila conectados; no son profundidad de socket ni cantidad en historial. |
| `counters` | Working Set, heap administrado estimado/tras último GC, tasa de asignación, recuentos por generación, CPU normalizada, retenidas, revisiones coalescidas y disco. |

Los p50/p95/p99 de app usan ventanas de cinco segundos. No se promedian percentiles de ventanas para producir un percentil de toda la ejecución. Los percentiles de RTT se calculan directamente sobre todas las solicitudes validadas del escenario. `resources.json` calcula percentiles de cada proceso sobre muestras completas de su propia ventana. Los tiempos de Scroll UI Automation incluyen el costo del observador. No hay medición de FPS o frame time.

## Windows real

WinUI Release aislado en Windows 10.0.26300 x64, 8 procesadores lógicos, ventana de 2160×1241 px. Cargas locales medidas en ejecuciones independientes. Cada celda de latencia contiene p50/p95/p99 en ms. Para la app se muestra el máximo de cada percentil entre las ventanas completas; los RTT usan la muestra completa.

| Carga | Validadas / origen | Errores | RTT | Captura → UI | Lote UI |
|---|---:|---:|---:|---:|---:|
| 100/s × 60 s | 6.000 / 6.000 | 0 | 0,75 / 1,50 / 2,98 | 22,05 / 74,54 / 113,69 | 0,71 / 1,70 / 6,87 |
| 500/s × 30 s | 15.000 / 15.000 | 0 | 0,70 / 1,87 / 6,64 | 18,22 / 32,63 / 44,79 | 0,98 / 1,76 / 4,03 |
| 1.000/s × 10 s | 10.000 / 10.000 | 0 | 0,40 / 8,50 / 135,00 | 17,85 / 32,92 / 44,59 | 1,49 / 2,75 / 3,07 |

| Proceso, métrica | A | B | C |
|---|---:|---:|---:|
| App, máximo de working set muestreado (MiB) | 350,4 | 351,0 | 354,4 |
| App, máximo de heap administrado estimado (MiB) | 32,0 | 48,3 | 41,4 |
| App, CPU p95 (100% = un núcleo) | 96,9% | 72,2% | 187,0% |
| Generador / origen, CPU p95 (100% = un núcleo) | 7,5% / 6,0% | 24,0% / 19,5% | 55,2% / 58,0% |
| Filas WinUI realizadas, máximo durante captura | 28 | 28 | 28 |

**Verified:** en A se observaron cambios de dominio, búsqueda rápida, selección de seis cuerpos JSON, scroll y ambos temas mientras continuaba el tráfico. p95 de dominio 42,13 ms (`n=3`), metadatos 9,45 ms e inspector 26,17 ms (`n=6` cada uno). En C Clear retiró la fila anterior y la vista volvió a poblarse en 416 ms desde UI Automation. Por separado, 100/100 ciclos reales de Start → captura → Pause → Resume → Clear → Stop: el tráfico de Pause llegó al cliente, no apareció en la lista, el proceso salió con código 0 y no quedaron archivos en la caché de cuerpos del perfil de laboratorio.

**A capacidad de 50.000:** el prefill y su continuación validaron 55.000 + 2.000 respuestas con cero errores. La interfaz conservó exactamente 50.000 y pasó de 5.000 a 7.000 expulsiones contabilizadas. Los intentos de scroll no verificaron un cambio estable de posición y primera fila bajo expulsión simultánea. Durante esos intentos se observaron hasta 183 grids conectados, working set de 626 MiB y una ventana con p95 de captura→UI de 1.352 ms. El lote síncrono conservó p95 de 2,97 ms; la demora está principalmente antes del inicio del lote. Esto no prueba que sea únicamente coste de layout; el observador UIA también compite por el dispatcher. No se certifica scroll fluido a capacidad.

**A capacidad de 100.000:** 105.000 + 3.000 respuestas validadas, cero errores, 100.000 retenidas antes y después; expulsiones 5.000 → 8.000. Se observaron cinco secuencias de escritura rápida y restablecimiento. Con el debounce reducido, el máximo del p95 por ventana de filtro fue **513,33 ms** (10 muestras), superior a la meta de 200 ms. Captura→UI p95 máximo 259,68 ms; lote p95 máximo 3,06 ms, pero un lote de reemplazo llegó a 250,23 ms con hasta 100.000 filas reevaluadas. Pico de working set de 986 MiB y heap estimado de 331 MiB. La reproyección completa (filtrado, ordenación, asignación de filas y reemplazo en WinUI) sigue siendo un cuello; el presupuesto de retención no limita el working set total del proceso.

La revisión de la reproyección encontró formato anticipado de duración, TTFB y bytes incluso para filas nunca realizadas. Se difirió el formato hasta la primera lectura y se invalidó al aplicar una revisión nueva. En una prueba de los ensamblados Release, construir 100.000 modelos fuera de pantalla pasó de 101,10 a 36,88 ms (mediana de cinco ejecuciones) y de 20.000.000 a 9.600.000 bytes asignados en el hilo. Se comprobó que las tres celdas y las notificaciones cambian al completar una petición.

**Repetición aislada con el ZIP candidato como base de código:** mismo prefill y carga, en otro puerto, cinco filtros observados y 108.000 respuestas validadas sin errores. Máximos por ventana del filtro: p50/p95/p99 = **166,14 / 473,27 / 473,27 ms**; captura→UI p95 249,86 ms y lote p95 4,27 ms. Picos: 919 MiB de working set y 292 MiB de heap administrado estimado. Mejoró el coste de construcción y bajaron esos picos en esta ejecución; **no se alcanzó la meta de 200 ms**. Se descartó un intento intermedio con reutilización solapada del puerto de la sesión larga.

**Sesión de 30 minutos — Failed.** A 100/s el cliente planificó e inició 180.000 peticiones. Validó las primeras **104.046 consecutivas** sin error hasta 17 min 20 s; entonces dejó de haber muestras del proceso WinUI original y aparecieron errores de conexión. El proceso salió con código 0 y no quedaron archivos de cuerpos. El motor registró errores al abrir una conexión cuando se produjo la salida; eso no identifica qué cerró la ventana. El generador siguió e hizo coincidir temporalmente el mismo puerto con una ejecución posterior: las respuestas de ese tramo se excluyen como evidencia de continuidad. En el tramo original se observaron dos scrolls, no una sesión de UI completamente operable. Working set mediano: 333 MiB en min 0–5 y 453 MiB en min 10–15 con 50.000 filas retenidas. No hay datos del proceso original para los últimos cinco minutos, por lo que no se certifica estabilidad ni ausencia de fugas.

**Failed / Partially verified:** el intento de exportar HAR en plena carga no confirmó el guardado en el selector nativo. En la ejecución B usada para la tabla, el observador UI Automation dejó de identificar los controles: solo se verificaron la carga de red y la instrumentación de la app, no todas las acciones B. En A, el filtro escrito antes del ajuste dio p95 de 381,56 ms incluyendo debounce, con seis muestras; en una compilación posterior se redujo de 150 a 90 ms. No se compara esa muestra pequeña con la de 100.000 como si fueran la misma carga. C confirmó Clear y tráfico, no el conteo final de UI Automation.

La comparación sintética de ingestión y snapshot está en [PERFORMANCE.md](PERFORMANCE.md). No mide composición ni disco. No hay comparación WinUI 2.0 con el mismo método, atribución de `Measure`/`Arrange`, FPS ni garantía de ausencia de fugas por estos picos.

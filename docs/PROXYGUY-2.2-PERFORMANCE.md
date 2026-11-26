# ProxyGuy 2.2 — rendimiento reproducible

## Método y línea base

Referencia Release: `ffcde5eede6c50baa9b34dbf4ed35a7e07f2eda8`, recompilada y medida antes de editar. Se usó el script original congelado, mismo escritorio y runtime que para 2.2. Los valores publicados por 2.1 (filtro 473,27 ms, working set 919 MiB) son **históricos**, no el lado izquierdo de la comparación. [Equipo y alcance](PROXYGUY-2.2-AUDIT.md).

A = 6.000 a 100/s × 60 s; B = 15.000 a 500/s × 30 s; C = 10.000 a 1.000/s × 10 s; Scroll = precarga 55.000 y 2.000 a 100/s con 50.000 retenidas; Filtro = precarga 105.000 y 3.000 a 100/s con 100.000 retenidas. La red de referencia confirmó todos los intercambios y arrivals del origen, con cero errores. En C no confirmó el recuento final UIA; en Scroll no confirmó ninguna de cuatro acciones. No equivale a cinco aprobaciones completas de interfaz.

| Escenario 2.1 reproducido | RTT p95 (ms; n válido) | Captura→UI p95 (ms; n) | Dispatcher p95 (ms; n) | Lote p95 / máximo (ms; n) |
|---|---:|---:|---:|---:|
| A | 1,57; 6.000 | 33,08; 5.501 | 0,47; 1.666 | 1,67 / 44,99; 1.666 |
| B | 1,66; 15.000 | 56,13; 12.100 | 32,78; 756 | 2,53 / 37,78; 755 |
| C | 11,26; 10.000 | 38,52; 5.015 | 7,72; 151 | 2,99 / 11,35; 151 |
| Scroll 50k | 1,28; 2.000, fuera de precarga | 2.082,01; 1.500 | 224,58; 331 | 1.031,40 / 1.069,99; 331 |
| Filtro 100k | 118,39; 3.000, fuera de precarga | 230,76; 2.403 | 56,26; 653 | 4,87 / 355,03; 654 |

RTT: población completa de `requests.csv`. Las latencias de la app son el máximo del p95 entre ventanas de cinco segundos completas en `app-metrics.jsonl`; para eventos poco frecuentes de filtro/selección se incluyen ventanas solapadas, con el tamaño de muestra explícito. No se promedian percentiles. CPU por proceso y memoria externa usan `resources.json`; la latencia UIA incluye tráfico entre procesos y el tiempo de observación. Los picos de memoria externos (muestreo ≈1/s) no son intercambiables con los internos (≈1/5 s).

```powershell
.\tests\Measure-Windows.ps1 -App $app -OutputDirectory "$out\a" -ProxyPort 19326 -Scenario A -SkipExport
.\tests\Measure-Windows.ps1 -App $app -OutputDirectory "$out\b" -ProxyPort 19327 -Scenario B
.\tests\Measure-Windows.ps1 -App $app -OutputDirectory "$out\c" -ProxyPort 19328 -Scenario C
.\tests\Measure-Windows.ps1 -App $app -OutputDirectory "$out\scroll50k" -ProxyPort 19329 -Scenario None -ScrollAtCapacity
.\tests\Measure-Windows.ps1 -App $app -OutputDirectory "$out\filter100k" -ProxyPort 19330 -Scenario None -FilterAt100k
```

## Escenarios A, B y C

B completó las 12 acciones y conservó 15.000 filas. C confirmó Clear y repoblación (799 → 368 ms, una acción por versión); no confirmó el contador final en ninguna versión. A sin exportación validó todo el transporte, pero en 2.2 no observó sus ocho acciones UIA. Solo el RTT de A se usa como delta de la misma carga de red; el camino de UI no se ejecutó de forma equivalente.

| Escenario y métrica | 2.1 | 2.2 | Diferencia |
|---|---:|---:|---:|
| A RTT p95 | 1,57 (n=6.000) | 1,30 (n=6.000) | −0,27 ms (−17,1%) |
| B RTT p95 | 1,66 (n=15.000) | 1,33 (n=15.000) | −0,33 ms (−19,9%) |
| B captura→UI p95 | 56,13 (n=12.100) | 45,34 (n=12.116) | −10,79 ms (−19,2%) |
| B dispatcher p95 | 32,78 (n=756) | 20,98 (n=758) | −11,79 ms (−36,0%) |
| B lote p95 | 2,53 (n=755) | 1,75 (n=758) | −0,78 ms (−30,9%) |
| B selección de petición p95 | 9,81 (n=23) | 10,72 (n=20) | +0,91 ms (+9,3%) |
| B working set interno máximo | 395,0 (n=5) | 332,6 (n=5) | −62,3 MiB (−15,8%) |
| B memoria administrada estimada máxima | 65,4 (n=5) | 45,1 (n=5) | −20,4 MiB (−31,2%) |
| B CPU app p95, % de un núcleo | 137,9 (n=28) | 106,9 (n=28) | −30,9 pp (−22,4%) |
| C RTT p95 | 11,26 (n=10.000) | 2,37 (n=10.000) | −8,89 ms (−79,0%) |
| C captura→UI p95 | 38,52 (n=5.015) | 37,25 (n=4.990) | −1,27 ms (−3,3%) |
| C dispatcher p95 | 7,72 (n=151) | 0,65 (n=151) | −7,07 ms (−91,6%) |
| C lote p95 | 2,99 (n=151) | 1,80 (n=151) | −1,19 ms (−39,8%) |

En la corrida A separada con intento de HAR, se observaron captura→UI 75,76 ms p95 (n=5.466), lote 1,50 ms p95 / 32,44 ms máx. (n=1.656), working set 333,8 MiB, dominio 32,99 ms p95 **n=3** y petición 9,55 ms p95 **n=5**. No se usa como delta de la ventana A sin exportación. La selección estuvo por debajo de 50 ms en las muestras disponibles; dominio tiene pocas muestras y el soak registró 76,58 ms p95 (n=55), fuera de meta. El lote estuvo por debajo de 8 ms p95 en las ventanas normales verificadas; no a 50k durante scroll ni durante el soak. La captura→UI p95 fue <150 ms en las cargas normales observadas; el soak llegó a 1.120,71 ms.

## A 100.000 retenidas: filtro y recursos

Mismo prefill (105.000) y ventana separada (3.000) con cero errores y 100.000 retenidas antes y después. Cinco ciclos UIA observados en ambas versiones. Última corrida 2.2: `measured-filter-final`; guarda los tamaños de muestra en lugar de extrapolar las diez aplicaciones a otros filtros.

| Medición | 2.1 | 2.2 | Diferencia |
|---|---:|---:|---:|
| Filtro p95, debounce incluido | 577,27 (n=10) | 142,46 (n=10) | −434,81 ms (−75,3%) |
| Captura→UI p95 | 230,76 (n=2.403) | 38,01 (n=2.421) | −192,75 ms (−83,5%) |
| Dispatcher p95 | 56,26 (n=653) | 8,68 (n=758) | −47,59 ms (−84,6%) |
| Lote p95 | 4,87 (n=654) | 1,64 (n=758) | −3,22 ms (−66,3%) |
| RTT p95 | 118,39 (n=3.000) | 1,61 (n=3.000) | −116,78 ms (−98,6%) |
| Working set interno máximo | 965,5 (n=5) | 511,3 (n=5) | −454,2 MiB (−47,0%) |
| Memoria administrada estimada máxima | 331,2 (n=5) | 204,1 (n=5) | −127,1 MiB (−38,4%) |
| Private bytes externos máximos | 904,3 (n=29) | 380,1 (n=29) | −524,2 MiB (−58,0%) |
| CPU app p95, % de un núcleo | 123,9 (n=28) | 91,3 (n=28) | −32,6 pp (−26,3%) |
| CPU UIA p95, % de un núcleo | 7,4 (n=28) | 5,9 (n=28) | −1,5 pp (−19,9%) |
| Asignación máxima | 23,23 (n=5) | 8,95 (n=5) | −14,28 MiB/s (−61,5%) |
| Gen0 / Gen1 / Gen2 | 421 / 132 / 18 (n=5) | 358 / 103 / 11 (n=5) | −63 (−15,0%) / −29 (−22,0%) / −7 (−38,9%) |
| Contenedores realizados máximos | 67 (n=654) | 46 (n=758) | −21 (−31,3%) |
| `RequestItem` de presentación | Hasta 100.000 por implementación, sin dump de 2.1 | 22 en LRU; 4.590 construidos acumulados; 46 contenedores realizados | No se comparan caché, asignaciones históricas y objetos vivos |
| Ciclo UIA completo máximo | 4.380 ms (n=5) | 636 ms (n=5) | −3.744 ms (−85,5%) |

Primera 2.2 a 100k (`measured-filter100k`): 259,57 ms de filtro y 141,22 ms de orden p95 (n=10), fuera de la meta. Reponer el orden directamente para IDs densos y evitar el comparador de columnas en ID disperso redujo la fase de orden a 29,77 ms p95 (n=10). La meta de <200 ms con debounce se observó en la repetición. El residuo tras quitar los 90 ms fijos es 52,46 ms; es un cálculo sobre esa serie, no otra prueba con debounce desactivado.

En la última corrida: planificación 35,00 ms p95, compilación 1,47 ms, candidatos 5,57 ms, evaluación 0,002 ms, proyección 0,002 ms y aplicación 14,13 ms (n=10 cada una; no sumar p95). El caso `method:POST` sobre GET carece de candidatos; no representa filtros mixtos. Layout y callback de composición 56,88/57,07 ms p95 (n=94 cada uno), rebind 8,49 ms p95 (n=93). No se midieron frames DWM.

## A 50.000 retenidas: comparación durante scroll

Ambas corridas retuvieron exactamente 50.000 y validaron 55.000 de precarga más 2.000 en la ventana comparada. Toda la tabla usa esa segunda ventana. Los tiempos de app usan el número de eventos; los recursos externos, el número de muestras del proceso. Las colecciones GC son acumuladas desde el arranque, no tasas.

| Medición | 2.1 | 2.2 | Diferencia |
|---|---:|---:|---:|
| Captura→UI p95 | 2.082,01 (n=1.500) | 50,46 (n=1.498) | −2.031,55 ms (−97,6%) |
| Dispatcher p95 | 224,58 (n=331) | 17,85 (n=454) | −206,73 ms (−92,1%) |
| Lote p95 | 1.031,40 (n=331) | 8,84 (n=454) | −1.022,56 ms (−99,1%) |
| RTT p95 | 1,28 (n=2.000) | 1,32 (n=2.000) | +0,03 ms (+2,6%) |
| Working set interno máximo | 593,7 (n=3) | 424,2 (n=3) | −169,6 MiB (−28,6%) |
| Memoria administrada estimada máxima | 166,9 (n=3) | 114,5 (n=3) | −52,5 MiB (−31,4%) |
| Private bytes externos máximos | 470,6 (n=19) | 295,6 (n=19) | −174,9 MiB (−37,2%) |
| CPU app p95, % de un núcleo | 111,9 (n=18) | 117,8 (n=18) | +5,9 pp (+5,3%) |
| CPU UIA p95, % de un núcleo | 11,8 (n=18) | 5,9 (n=18) | −5,9 pp (−50,3%) |
| Asignación máxima | 9,26 (n=3) | 9,64 (n=3) | +0,38 MiB/s (+4,1%) |
| Gen0 / Gen1 / Gen2 | 209 / 68 / 12 (n=3) | 212 / 74 / 12 (n=3) | +3 (+1,4%) / +6 (+8,8%) / 0 |
| Contenedores realizados máximos | 66 (n=331) | 46 (n=454) | −20 (−30,3%) |

La corrida UIA fue **Failed**: en 2.1 hubo 0/4 cambios de scroll observados; en 2.2, 1/4 transitorio, pero su lectura final volvió a 0%. No hay p95 de scroll comparable. En la ventana adicional `-VerifyScrollAnchor`, se observó el mismo path y coordenada de pantalla (±3 px) tras 54 expulsiones al buscar 65%; el intento al 35% agotó el plazo. No se certifican rueda, drag, teclas, scroll horizontal bajo retención ni todos los anclajes.

En 2.2, primer callback layout/composición p95 301,86/303,17 ms (n=56 cada uno) durante scroll; 16,39/16,43 ms (n=56) en la ventana adicional de ancla. Rebind p95 0,79 ms (n=55) durante scroll. Los dos callbacks se miden por separado; no se interpretan como tiempo por frame ni draw efectivo.

## Prueba portátil de ingestión y snapshot

`TrafficSessionTests.Scale_ConcurrentIngressAndBackpressureKeepTerminalRows`, una corrida de la suite por versión (una muestra por tamaño; dos revisiones por intercambio, hasta 1.000 autoridades). Cronometra un snapshot más una consulta compuesta positiva y disyuntiva; no mide debounce, filtros nativos, red ni p95. El test corre junto a otras pruebas; es una señal de coste, no un control aislado de CPU. La actualización incremental de Structure mueve trabajo al ingreso; no se presenta como una reducción del coste de captura.

| Metadatos | Ingestión 2.1 → 2.2 (ms) | Cambio de ingestión | Snapshot y filtro 2.1 → 2.2 (ms) | Cambio de snapshot y filtro |
|---:|---:|---:|---:|---:|
| 10.000 | 74,84 → 138,81 | +63,97 ms (+85,5%) | 18,84 → 11,47 | −7,37 ms (−39,1%) |
| 50.000 | 361,13 → 657,96 | +296,83 ms (+82,2%) | 26,57 → 26,93 | +0,36 ms (+1,4%) |
| 100.000 | 670,63 → 1.123,13 | +452,50 ms (+67,5%) | 33,86 → 89,69 | +55,83 ms (+164,9%) |

## CodeViewer: preparación fuera de pantalla
JSON ASCII generado a tamaño exacto; 31 repeticiones por tamaño tras cinco calentamientos. p95 de `CodeDocument.Create`, `Project` de primera página, proyección con primer fold y `Find` hasta un marcador al final. Mide el modelo del código Release, sin red, decode, layout, automatización ni `RichEditBox`. El experimento pasó un límite de análisis de 96.000 caracteres; la paginación limitó el formato a una página igualmente. El preview de texto del producto está limitado a 1 MiB por defecto y 8 MiB como máximo; 10 MiB es solo prueba sintética de la paginación.

| JSON | Páginas | Tokens | Preparación p95 (ms) | Proyección p95 (ms) | Plegado p95 (ms) | Búsqueda p95 (ms) |
|---|---:|---:|---:|---:|---:|---:|
| 1 KiB | 1 | 427 | 0,081 | 0,014 | 0,007 | <0,001 |
| 10 KiB | 1 | 1.200, límite alcanzado | 0,321 | 0,138 | 0,137 | 0,003 |
| 100 KiB | 3 | 0, paginado | 0,148 | 0,506 | — | 0,023 |
| 1 MiB | 27 | 0, paginado | 1,685 | 0,472 | — | 0,602 |
| 2 MiB | 53 | 0, paginado | 3,944 | 0,602 | — | 1,189 |
| 10 MiB | 265 | 0, paginado | 17,436 | 0,397 | — | 6,377 |

Se mantienen vista normal, búsqueda y plegado; las páginas grandes son texto plano. Los spans de RichEdit se aplican en grupos de 128; el siguiente lote se cancela si su documento/revisión ya no es vigente. No se usan WebViews.

## Presentación

En 2.2 `layoutCallback` y `compositionCallback` son tiempos al primer callback WinUI desde el final de publicación, a lo sumo una muestra cada 250 ms (si hay presentación). `rowCreate` y `rowRebind` cronometran el primer trabajo de cada tipo en otro intervalo de muestreo; `realizedRows` cuenta hosts presentes. `CaptureToUi` no es latencia a píxel; `CompositionTarget.Rendering` no confirma una presentación final de DWM, FPS, frames perdidos, ni los costes individuales de `Measure`/`Arrange`. WPR tiene perfiles CPU/GPU/DesktopComposition y WPA está instalado; no se toma una traza global del escritorio personal para suplir la falta de una medición DWM aislada. PresentMon no está en PATH.

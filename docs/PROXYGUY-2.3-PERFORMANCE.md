# Rendimiento de ProxyGuy 2.3

| Evidencia histórica | 2.2 | 2.2.1 |
|---|---:|---:|
| Filtro a 100.000 p95, A/B de la misma geometría | 183,89 ms | 160,72 ms, diez aplicaciones |
| Captura → UI p95 | 99,35 ms | 44,14 ms |
| Working set máximo a 100.000 (ventana de 30 s) | 555,81 MiB | 554,59 MiB |
| Continuidad | 180.000 en 30 min, mismo PID/listener; veredicto UI fallido | 109.000 sin errores en barrido, no es el soak de 30 min |

Fuentes: [2.2](PROXYGUY-2.2-PERFORMANCE.md), [2.2.1](PROXYGUY-2.2.1-QUALITY-REPORT.md) y [A/B](FILTER-VALIDATION.md). No son cifras de 2.3.

Protocolo: un build Release de laboratorio por commit (2.2.1 y candidato), mismo equipo, ventana/DPI, runner y corpus, uno a la vez. Ejecutar `tests/Measure-Windows.ps1 -Scenario None -FilterAt100k` en directorios y puertos nuevos; revisar cuantiles de ventanas completas, concordancia de cliente/origen, working set y contadores. Repetir a 100/500/1000 rps con A/B/C y `-SelectionBurst`/`-ScrollAtCapacity -VerifyScrollAnchor` para interacción. Un delta repetido >10% requiere investigación; no usar los p95 del PoC del motor como evidencia de interfaz.

## Ejecución local con 2.3

Mismo equipo, runner/corpus, límites de 128 MiB y geometría **2160 × 1241** en control y candidato, pero posiciones distintas de ventana y sin registrar DPI explícitamente. En 2.2.1 se validaron **105.000/105.000** a 500/s y la telemetría interna mostró 100.000 retenidas, pero UIA no observó el contador antes del timeout de 15 s. No se abrió su ventana de filtro; no comparar como A/B las cifras de UI o memoria. RTT de precarga p50/p95/p99: 0,697/1,370/5,733 ms en 2.2.1, 0,662/1,180/2,830 ms en 2.3. Una muestra por build, no demuestra mejora atribuible a .NET.

En **2.3**, el observador vio 100.000 retenidas y 5/5 ciclos de filtro. Se validaron **108.000/108.000** (210 s a 500/s + 30 s a 100/s), 0 errores, 8.000 expulsiones y 0 activas al final. Tabla: máximo del p95 entre ventanas completas de ~5 s; filtro incluye la pareja inicial correlacionada con las acciones. Una compilación/PoC corta coincidió con parte de esa ventana; no es captura sin interferencias.

| Medición 2.3 | Resultado |
|---|---:|
| Filtro POST ausente/restablecer GET, debounce incluido | 152,47 ms p95 (10 aplicaciones) |
| Captura → UI | 42,47 ms p95 (n=2.412) |
| Dispatcher | 16,24 ms p95 (n=756) |
| Lote UI | 1,70 ms p95 (n=756) |
| RTT 100/s | 0,674/1,180/6,789 ms p50/p95/p99 (n=3.000) |
| Working set máximo interno | 543,30 MiB (5 muestras) |
| Private bytes / memoria administrada máx. | 411,53 / 212,16 MiB |
| Asignación máx. / contenedores / modelos LRU | 10,90 MiB/s / 46 / 21 |

Excluyendo todas las ventanas solapadas con la otra compilación/PoC y las ventanas parciales, solo quedan dos muestras de contadores. La señal de esas dos ventanas: captura → UI 38,19 ms p95 (n=963), lote 1,15 ms p95 (n=304), working set máx. 543,30 MiB. No sumar percentiles ni generalizar a otros filtros.

En `-SelectionBurst`: 4.500/4.500, 100 IDs distintos y estables observados, 16 variantes, URL/cuerpo correctos y una selección Pending que conserva su ID hasta completar. Telemetría: máximo p95 por ventana **9,66 ms** (n=101 en todas las muestras); el gesto completo de 100 selecciones tardó 12,15 s con UIA, no es esa misma métrica.

En `-ScrollAtCapacity -VerifyScrollAnchor`: **59.000/59.000** intercambios, 50.000 retenidas, 6/6 acciones observadas y salida 0. A 35% conservó ID `24720` y offset `-15,8125 DIP` tras 52 expulsiones; a 65% conservó ID `40615` y `-0,25 DIP` tras 56. El seek nativo no sustituye una prueba de arrastre físico ni de scroll horizontal.

En `-Scenario C -PerformanceOnly`: **10.000/10.000** a 1.000/s durante 10 segundos, cero errores y salida 0. RTT p95 **5,16 ms**, p99 **209,76 ms**. La cola alta requiere repetir y explicar antes de certificar 1.000/s; no es regresión demostrada frente a 2.2.1 porque no se ejecutó un control equivalente C en la misma sesión.

Logs locales de laboratorio: `%LOCALAPPDATA%\Temp\opencode\ProxyGuy-230-perf`. No se aplicaron optimizaciones en ingesta, filtros, XAML, GC o JIT. Faltan A/B repetidos válidos de UI, arranque, cargas representativas variadas y soak de 30/60 min en escritorio dedicado.

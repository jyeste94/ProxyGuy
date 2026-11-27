# Rendimiento de ProxyGuy 2.3

| Evidencia histórica | 2.2 | 2.2.1 |
|---|---:|---:|
| Filtro a 100.000 p95, A/B de la misma geometría | 183,89 ms | 160,72 ms, diez aplicaciones |
| Captura → UI p95 | 99,35 ms | 44,14 ms |
| Working set máximo a 100.000 (ventana de 30 s) | 555,81 MiB | 554,59 MiB |
| Continuidad | 180.000 en 30 min, mismo PID/listener; veredicto UI fallido | 109.000 sin errores en barrido, no es el soak de 30 min |

Fuentes: [2.2](PROXYGUY-2.2-PERFORMANCE.md), [2.2.1](PROXYGUY-2.2.1-QUALITY-REPORT.md) y [A/B](FILTER-VALIDATION.md). No son cifras de 2.3.

Protocolo: dos builds Release de laboratorio del mismo commit de referencia y candidato, mismo equipo, ventana/DPI, runner y corpus, uno a la vez. Ejecutar `tests/Measure-Windows.ps1 -Scenario None -FilterAt100k` en directorios y puertos nuevos; revisar cuantiles de ventanas completas, concordancia de cliente/origen, working set y contadores. Repetir a 100/500/1000 rps con A/B/C y `-SelectionBurst`/`-ScrollAtCapacity -VerifyScrollAnchor` para interacción. Un delta repetido >10% requiere investigación; no usar los p95 del PoC del motor como evidencia de interfaz.

No se aplicaron optimizaciones en ingesta, filtros, modelo, XAML, GC o JIT para atribuir el delta a la plataforma. La comparativa completa (arranque, RSS/GC, cargas A/B/C, scroll y selección a todos los niveles, soak de 30/60 min) no se acredita por pruebas portables ni por smokes de interfaz.

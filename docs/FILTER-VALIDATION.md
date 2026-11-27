# Validación representativa de filtros — 2.2.1

`RepresentativeTrafficFilterTests` genera 100.000 metadatos deterministas con métodos, estados, hosts/puertos, MIME, duración, tamaños, URL y queries codificadas, pendientes y errores. Los oráculos comparan las secuencias exactas de IDs con predicados y claves definidos independientemente de `TrafficFilter`, `TrafficOrder` y sus índices. No basta con comparar la cantidad de resultados. No se cambió el motor al añadir esta validación.

Casos: método ausente indexado, coincidencia ausente con barrido, diez filas, 10%, 50%, casi todas, URL/querie libre, dominio con puerto, consulta AND/OR/negación, pendientes, errores, regex de URL y URL larga, regex inválida, rangos numéricos y ordenación por duración, tamaño y estado. Structure valida navegación exacta/prefijo y expulsión en 2.048 autoridades. Hay una prueba separada de búsqueda inline en el cuerpo; no equivale a descompresión ni a lectura de disco durante una captura.

```powershell
$env:PROXYGUY_FILTER_PERF = '1'
dotnet test tests/ProxyGuy.Tests/ProxyGuy.Tests.csproj -c Release `
  --filter 'FullyQualifiedName~RepresentativeTrafficFilterTests' --logger 'console;verbosity=detailed'
Remove-Item Env:PROXYGUY_FILTER_PERF
```

Los p95 del motor usan rango más próximo sobre 80 muestras tras cinco calentamientos por caso. Incluyen compilación, candidatos, evaluación, preparación de reemplazo y ordenación; no incluyen debounce, dispatcher ni composición. El p95 nativo de 2.2 de 142,46 ms sigue siendo la referencia solo para POST ausente + restablecer GET; no sumes percentiles de fases distintas ni describas el benchmark del motor como presentación al usuario.

## Resultados del motor (Release Windows x64)

El benchmark específico terminó **24/24**. Cada fila de metadatos/regex en la tabla tiene 100.000 entradas de origen; la columna de tiempo es el p95 conjunto, no la suma de los p95 por fase. Esta pasada compartió equipo con una compilación y parte del smoke: sirve como medición observada, no como comparación controlada con 2.2.

| Caso | Coincidencias | Candidatos p95 (ms) | Evaluación p95 (ms) | Proyección p95 (ms) | Orden p95 (ms) | Total p95 (ms) |
|---|---:|---:|---:|---:|---:|---:|
| POST ausente con índice | 0 | 0,00 | 0,00 | 0,00 | 0,00 | 0,001 |
| Ausente con barrido | 0 | 2,18 | 6,53 | 0,00 | 0,00 | 8,31 |
| Diez filas | 10 | 6,07 | 35,34 | 0,01 | 0,01 | 41,97 |
| 10% | 10.000 | 2,64 | 8,46 | 0,02 | 1,55 | 12,09 |
| 50% | 50.000 | 2,53 | 7,75 | 0,12 | 10,45 | 20,39 |
| Casi todas | 99.990 | 2,60 | 21,22 | 0,24 | 27,66 | 52,49 |
| Búsqueda libre de URL/query | 33.333 | 3,33 | 22,68 | 0,12 | 8,01 | 35,05 |
| Autoridad con puerto | 9.091 | 1,09 | 1,80 | 0,01 | 1,67 | 4,71 |
| AND, OR y negación | 5.792 | 6,55 | 23,93 | 0,02 | 1,64 | 35,93 |
| Pendientes | 7.693 | 2,38 | 7,90 | 0,02 | 1,18 | 11,42 |
| Errores | 46.154 | 4,30 | 9,51 | 0,17 | 16,39 | 29,85 |
| Numérico combinado | 1.596 | 2,46 | 10,07 | 0,01 | 0,22 | 12,82 |
| Límite numérico | 39.167 | 5,34 | 28,48 | 0,24 | 15,15 | 50,99 |
| Duración descendente | 100.000 | 6,92 | 0,00 | 0,00 | 150,57 | 159,85 |
| Tamaño descendente | 100.000 | 5,59 | 0,00 | 0,00 | 394,49 | 396,53 |
| Estado descendente | 100.000 | 9,70 | 0,00 | 0,00 | 255,82 | 261,86 |
| Regex URL | 9.523 | 6,38 | 74,63 | 0,05 | 3,89 | 119,16 |
| Regex URL larga | 6.926 | 9,82 | 145,45 | 0,06 | 3,72 | 242,15 |

Compilación p95: `0,068` ms o menos para los casos de metadatos listados; `40,09` y `104,74` ms para las regex. Orden ascendente p95 total: duración `75,71`, tamaño `377,19` y estado `142,32` ms. Ordenar las 100.000 filas por tamaño es más costoso que filtrar metadatos; no se extrapola el objetivo de 200 ms a estas ordenaciones ni a regex. Búsqueda inline de 1.000 previews de ≈1 KiB: 250 coincidencias, evaluación `4,25` ms p95. Regex inválida: error verificado y no publica una proyección parcial.

Logs de la corrida: `%TEMP%\ProxyGuy-221\representative-filters.log`. Sin una UI real estas cifras no muestran si el p95 que ve el usuario, incluido el debounce, es menor de 200 ms para cada consulta.

## WinUI: comparación histórica de POST ausente + restablecer GET

`%TEMP%\ProxyGuy-221\final-FilterAt100k`: 105.000 de precarga a 500/s, después 3.000 a 100/s con 100.000 retenidos, todos validados. Cinco ciclos observados, dos aplicaciones por ciclo. Los p95 de app son los máximos entre ventanas completas de 5 s, con recuento en toda la ventana; RTT es p95 del cliente. Mismo patrón y equipo, pero distinta geometría de ventana (2.2: 2160×1241; 2.2.1: 1920×1007); no atribuye causalidad.

| Métrica | 2.2 histórica | Primera 2.2.1 |
|---|---:|---:|
| Filtro con debounce (ms, n=10) | 142,46 | 232,72 |
| Debounce programado (ms, n=10) | 90 | 90 |
| Planificación (ms, n=10) | 35,00 | 81,00 |
| Compilación (ms, n=10) | 1,47 | 1,41 |
| Candidatos (ms, n=10) | 5,57 | 7,01 |
| Evaluación (ms, n=10) | 0,002 | 0,001 |
| Proyección (ms, n=10) | 0,002 | 0,001 |
| Orden (ms, n=10) | 29,77 | 52,30 |
| Aplicación (ms, n=10) | 14,13 | 38,54 |
| Captura→UI (ms) | 38,01 (n=2.421) | 84,94 (n=2.330) |
| Primer callback de layout / composición (ms) | 56,88 / 57,07 | 200,06 / 372,00 |
| RTT (ms, n=3.000) | 1,61 | 3,38 |
| Working set máximo, muestras internas (MiB, n=5) | 511,30 | 574,94 |

La compilación/evaluación no explican la diferencia; subieron planificación, orden y aplicación, junto con RTT y CPU del proceso. No se suman los p95 ni se confunden callbacks con frames visibles. La primera pasada no acredita el objetivo de 200 ms.

### A/B con la ventana y el runner actuales

`ab-baseline` (2.2) y `ab-revised` (2.2.1 sin IDs UIA por fila fuera del diario de laboratorio), ambos a 1920×1007, sin diario de viewport y ejecutados de forma consecutiva. Cada build validó 108.000 intercambios y completó los cinco ciclos observados. Para no introducir ventanas parciales, algunos recuentos de filtro no incluyen las diez aplicaciones.

| Métrica | 2.2 control | 2.2.1 revisada |
|---|---:|---:|
| Filtro con debounce (ms) | 183,89 (n=10) | 153,53 (n=8) |
| Planificación (ms) | 50,00 (n=10) | 51,00 (n=9) |
| Orden (ms) | 43,49 (n=10) | 32,12 (n=8) |
| Aplicación (ms) | 24,89 (n=10) | 18,77 (n=8) |
| Captura→UI (ms) | 99,35 (n=2.352) | 44,14 (n=2.406) |
| Dispatcher (ms) | 46,43 (n=732) | 8,57 (n=743) |
| Callback layout / composición (ms) | 102,09 / 330,61 (n=93) | 33,27 / 59,47 (n=94) |
| RTT (ms, n=3.000) | 1,79 | 1,28 |
| Working set máximo (MiB, n=5) | 555,81 | 554,59 |
| Private bytes máximo (MiB, n=5) | 427,70 | 424,84 |

La revisada queda bajo el objetivo de 200 ms en las muestras comparables; no se generaliza a los filtros del corpus ni a otras cargas. El número reducido de filtros no permite atribuir la mejora a una sola causa. Los cinco ciclos también registran tiempos de interacción del harness, que incluyen descubrimiento y son distintos de las métricas internas.

La primera pareja de 2.2.1 (UIA a 1,89 y 2,16 s) cayó en una ventana abierta antes de la carga, sin otros eventos de filtro. Al correlacionarla con las entradas se obtienen las **diez** aplicaciones: p95 de **160,72 ms** con debounce; p95 de aplicación de 39,92 ms. La tabla conserva el criterio estricto de ventanas enteras para todos los recursos y fases.

# Filtrado de tráfico

La espera por escritura es de 90 ms; una selección explícita no espera debounce. El worker obtiene un snapshot bajo el lock del historial, evalúa y ordena fuera del lock y publica en el dispatcher. Si no hay predicados ni exclusiones, se reutiliza la matriz de referencias del snapshot; el orden por ID se verifica antes de ordenar. Una autoridad seleccionada obtiene candidatos de su índice; para un método obligatorio sin ninguna coincidencia, un histograma de nueve métodos evita copiar el historial. El histograma no duplica IDs y no se aplica a OR, negación, prefijos, comodines o regex. Headers, tamaños, tiempos, status y texto normal conservan la evaluación completa; el modo cuerpo conserva lectura cancelable y acceso bajo demanda. Los snapshots de niveles de Structure no son candidatos de búsqueda de texto.

`FilterRequest.Version`, `TrafficChanges.SnapshotVersion` y `Generation` tienen propósitos diferentes: consulta, orden de publicación y barrera de Clear. El worker no confirma dominios hasta que la UI ha aplicado su versión; si se desecha un resultado, un reset repara los deltas drenados. La UI no vuelve a ordenar dominios por un filtro que no cambió sus contadores. Las revisiones viejas no restauran metadatos en un modelo más nuevo. Las pruebas cubren OR, negación, regex, método mixto, entrada durante el filtro, expulsión, Clear y cancelación de cuerpos.

En una tabla llena el diccionario reutiliza huecos de entradas expulsadas; enumerar sus valores no garantiza ID ascendente. Si los IDs cubren un rango continuo, se colocan en sus posiciones por diferencia del mínimo/máximo, en tiempo lineal y sin copiar a un segundo array. Los IDs dispersos (p. ej. pins antiguos o un filtro parcial) conservan la comparación numérica. Otros campos conservan sus comparadores, desempate por ID e índice de proyección.

## Medir

```powershell
.\tests\Measure-Windows.ps1 -App $app -OutputDirectory "$out\filter100k" `
  -ProxyPort 19325 -Scenario None -FilterAt100k
```

El laboratorio reproduce el criterio de 2.1: 105.000 intercambios de precarga objetivo con retención 100.000 y luego tráfico GET continuo a 100/s. Envía siete prefijos rápidos hasta `method:POST`, confirma cero visibles y restaura la consulta vacía. No es una prueba de regex, selectividad mixta o lectura de cuerpos. Las fases `filterDebounce`, `filterSchedule`, `filterCompile`, `filterCandidates`, `filterEvaluate`, `filterProjection`, `filterOrder` y `filterApply` se registran aparte. Tiempos totales `filter` desde la última edición, y cronómetro UIA desde la ráfaga hasta comprobar el estado efectivo: no se suman ni se restan percentiles de distinta población. Comparaciones y tamaños de muestra en [rendimiento](PROXYGUY-2.2-PERFORMANCE.md).

WinUI a 100k: 259,57 ms p95 con la primera versión de orden (141,22 ms solo el orden) y **142,46 ms** con el cambio (29,77 ms de orden; n=10 en cada corrida). Debounce de 90 ms sin cambios. El cálculo sin la espera fija es de 52,46 ms en esa muestra; no se ejecutó una corrida sin debounce.

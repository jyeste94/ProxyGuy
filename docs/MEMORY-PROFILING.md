# Perfil de memoria y presupuestos

| Superficie | Límite o representación |
|---|---|
| Historial | Retención por cantidad/edad y presupuesto configurables. El valor predeterminado del presupuesto es 128 MiB **estimados**, no una reserva ni un límite de proceso. El índice Structure se incluye; segmentos únicos terminales reutilizan su propio string en la tabla. |
| Fila | LRU de 512 `RequestItem` más los modelos de contenedores activos y de la inspección. Los accesos de selección/orden no materializan las demás filas. |
| Proyecciones | En x64, una matriz de 100.000 referencias ocupa aproximadamente 0,76 MiB; dos versiones pueden coexistir en el intercambio. Un orden no cronológico añade un lookup por ID. El store limita deltas pendientes a 8.192 antes de rehidratar la proyección. |
| Cuerpos | Caché de memoria de 64 MiB por defecto; cuota de archivos de 256 MiB por defecto, ajustable. Captura wire 10 MiB por cuerpo, decodificación 1 MiB por defecto y máximo 8 MiB para texto decodificado. No modifica los bytes reenviados. |
| Inspector | Dos slots de cuerpo para el intercambio activo; las selecciones viejas se cancelan. Cada CodeViewer presenta una página de 48 Ki caracteres o 1.200 líneas, no renderiza un RichEdit para cada representación de cada petición. |
| HAR | Snapshot de referencias ordenado, salida a disco en streaming con flush por umbral de 32 KiB. El archivo temporal ocupa espacio proporcional a la captura seleccionada; no hay cuota de exportación independiente. Cancelación/error limpian el temporal; el selector podría haber creado/truncado el destino. |

`workingSetBytes` es memoria residente (no exclusivamente privada). `privateBytes` es memoria privada comprometida; no se puede atribuir restando el heap administrado al working set. `managedBytes` es `GC.GetTotalMemory(false)`; `heapAfterGcBytes` y `committedAfterGcBytes` son datos del último GC. `allocationBytesPerSecond` es caudal de asignación durante la ventana, no crecimiento de memoria retenida. Contadores Gen0/1/2 son acumulados. `bodyDiskBytes` estima almacenamiento activo; no mide la caché de Windows. Los valores máximos por escenario pueden caer en instantes distintos.

La revisión de referencias identificó tres propietarios legítimos tras una expulsión: una lectura en curso, el modelo temporal de un contenedor por reciclar y el snapshot de exportación en curso. `RequestRows.Remove` quita el LRU y la vista resuelve selección por ID; el inspector deja de mostrar un ID que ya no existe. Pin evita la expulsión dentro del presupuesto, no autoriza excederlo. Las mediciones nativas y su alcance se registran en [rendimiento](PROXYGUY-2.2-PERFORMANCE.md).

## Diagnóstico fuera de una corrida comparable

En la identidad aislada localiza el PID original y el timestamp de creación en `watch-ready.json`. Comprueba que sigue siendo el PID de ese ejecutable y que el listener del run tiene ese dueño. Después, en una corrida separada:

```powershell
dotnet-trace collect --process-id $pidOriginal --profile gc-verbose --duration 00:00:00:15 -o "$out\memory.nettrace"
dotnet-dump collect --process-id $pidOriginal --type Heap -o "$out\heap.dmp"
dotnet-dump analyze "$out\heap.dmp" -c 'dumpheap -stat' -c 'exit'
```

Usa `gcroot` para una instancia de `RequestItem`/`RequestInfo` o para un buffer de cuerpo; los conteos de `rowModels` solo miden LRU, no objetos vivos tras una GC. Perfila el mismo estado antes y después del plateau. Un volcado o trazado puede perturbar la latencia; no agregarlo a la muestra comparable ni distribuirlo. No se añadió GC forzado en producción.

Se ejecutaron ambos comandos en `profile-22`, sobre un PID WinUI aislado cuyo tiempo de inicio y puerto se comprobaron antes de conectar. EventPipe registró 15 s de `Microsoft-Windows-DotNETRuntime` a nivel Verbose (14.192.478 bytes). El volcado ocupa 234.795.364 bytes; `dumpheap -stat` enumera 313.326 objetos y 25.039.099 bytes superficiales. La perturbación coincidió con una carga inválida (5.475/6.000 y 525 errores); esta corrida no es una comparación de red/latencia ni representa retención llena.

| Tipo en el volcado | Instancias | Bytes superficiales |
|---|---:|---:|
| `RequestItem` | 45 | 4.320 |
| `RequestInfo` | 2.308 | 978.592 |
| `TrafficSession.Entry` | 1.504 | 72.192 |
| `RequestInfo[]` | 104 | 20.424 |
| `CancellationTokenSource` | 319 | 15.312 |
| Strings | 36.723 | 2.019.002 |
| `byte[]` (toda la app, no solo cuerpos) | 5.698 | 1.045.901 |
| Arrays de pares de strings (incluye cabeceras) | 3.331 | 217.288 |
| Wrappers `WinRT.ObjectReference<IUnknownVftbl>` | 8.756 | 560.384 |

`dumpheap -live` encontró 23 de los 45 `RequestItem`; `gcroot` para un modelo vivo mostró rutas vía `MainViewModel`/`AppShell`/`MainPage`. `dumpheap -stat` también cuenta objetos pendientes de recolección. Los bytes son tamaños directos, no memoria retenida recursiva. `CapturedBody` es un valor almacenado con su intercambio; los buffers aparecen bajo tipos de array. Los wrappers no cuantifican documentos de RichEdit ni recursos nativos. No hay análisis con `gcdump` ni se atribuye una fuga a partir de estas cifras.

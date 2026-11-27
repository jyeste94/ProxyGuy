# Arquitectura de ProxyGuy

En 2.3, .NET 11 y MAUI 11 sustituyen a .NET 8/MAUI 8; se conservan CommunityToolkit MVVM y Titanium 3.1.1397. `MauiProgram` registra una instancia de `ProxyServerService`, `TrafficSession`, `BodyStorage`, `MainViewModel` y la página principal. `App` crea la ventana con el Shell después de inicializar los recursos. El resto de ventanas no crea otro listener. El [motor futuro](PROXY-ENGINE-EVALUATION.md) queda fuera del producto.

```mermaid
flowchart LR
    T[Titanium: metadatos y payload reenviado] --> P[ProxyServerService: snapshots y taps acotados]
    P --> S[TrafficSession: revisiones y retención]
    S --> D[Índice de autoridades]
    S --> W[Worker de proyección y filtros]
    D --> W
    W --> U[MainViewModel: colecciones MAUI]
    U --> I[RequestInspectorViewModel]
    I --> C[RichEditBox pasivo o Editor de solo lectura]
    P --> B[BodyStorage: memoria y caché local]
    B --> I
    O[Regla HTTPS exacta y confianza de origen] --> P
    S --> E[Exportación y archivos de sesión explícitos]
```

- `RequestInfo` es un registro inmutable; las cabeceras son `ImmutableArray` y conservan duplicados. El contexto mutable del motor no sale de Titanium. Los tamaños desconocidos se presentan como desconocidos.
- `TrafficSession` es la fuente de verdad. Un índice por ID resuelve actualizaciones y búsquedas; el de autoridad conserva los IDs y contadores por host/puerto efectivo. La tabla no es el historial.
- `TrafficFilter` prepara una consulta y `TrafficOrder` compara medidas numéricas. Se prepara la proyección en un worker. La UI aplica deltas o reemplaza una proyección explícita, no lee cuerpos para filtrar metadatos.
- El inspector conserva el modo Request/Response independiente de la fila. Las lecturas son cancelables y comprueban la selección y la referencia de carga. CodeViewer procesa una vista acotada; el buffer de análisis no es el cuerpo original.
- Solo el lease de Windows escribe la configuración global del proxy. El listener se agrega a Titanium después de `Start()` para evitar que esa versión limpie entradas del registro que coincidan con el endpoint. La toma del proxy del sistema es opt-in.
- Las preferencias se guardan usando un archivo temporal y renombrado en el directorio de datos. Un archivo corrupto o de una versión futura no se sobrescribe. Los cuerpos de sesión se guardan temporalmente en caché; un archivo de sesión permanente solo se crea mediante acción del usuario.
- Sequence y Structure consultan el mismo historial. Structure conserva los segmentos y la query sin desescapar; no altera la identidad ni las revisiones.

## Corte de presentación en 2.2

- En Windows, `RequestRows` publica snapshots de referencias y expone IDs al `ListView`. El observer de contenedores alimenta un LRU de 512 y retiene por separado los modelos activos. La sesión, el inspector y el exportador no recorren modelos de UI. [Detalle y virtualización](DATA-VIRTUALIZATION.md).
- Los filtros versionan consulta, generación y snapshot. El índice de autoridad y el histograma fijo de métodos limitan el conjunto cuando pueden demostrar que no se omiten coincidencias. La sidebar solo confirma versiones que realmente llegaron al dispatcher. [Consistencia de filtros](FILTER-OPTIMIZATION.md).
- Structure indexa segmentos y contadores por autoridad, invalida solo niveles afectados y cobra sus nodos al presupuesto de retención. Los terminales únicos no necesitan un objeto por nodo. [Presupuestos y medición](MEMORY-PROFILING.md).
- La instrumentación de laboratorio correlaciona el ciclo de vida, la cola UI, eventos nativos de presentación y la propiedad del listener. No cambia el shutdown normal ni adquiere WinINet. [Investigación](SHUTDOWN-INVESTIGATION.md).

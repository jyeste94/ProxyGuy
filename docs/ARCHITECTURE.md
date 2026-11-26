# Arquitectura de ProxyGuy

Se conserva .NET 8 MAUI y CommunityToolkit MVVM. `MauiProgram` registra una instancia de `ProxyServerService`, `TrafficSession`, `BodyStorage`, `MainViewModel` y la página principal. `App` crea la vista después de inicializar los recursos. El resto de ventanas no crea otro listener.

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

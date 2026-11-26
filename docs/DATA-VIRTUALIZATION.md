# Proyección virtual de tráfico

MAUI 8.0.100 construye un `ItemTemplateContext` para cada entrada en [ObservableItemTemplateCollection](https://github.com/dotnet/maui/blob/8.0.100/src/Controls/src/Core/Platform/Windows/CollectionView/ObservableItemTemplateCollection.cs). Cambiar `ObservableCollection<RequestItem>` por `IList` observable, sin cambiar el handler, seguía materializando toda la proyección. La variante no observable también guarda los contextos consultados y no cubre los cambios incrementales.

Windows usa un `ListView` nativo y reutiliza la plantilla MAUI existente solo en `ContainerContentChanging`. El origen del `ListView` contiene IDs, no `RequestItem`; la selección múltiple, `IndexOf` y la exportación filtrada no crean modelos. Se mantiene un fallback `CollectionView` para otras plataformas.

```mermaid
flowchart LR
    S[TrafficSession - snapshots inmutables] --> F[Filtro y orden fuera del dispatcher]
    F --> R[RequestRows - buffer indexado]
    R --> V[ListView - IDs]
    V --> M[Modelo por contenedor y LRU de 512]
    R --> E[Snapshot de exportación sin modelos]
```

El buffer circular mueve el tramo más pequeño en una inserción intermedia, y elimina o añade en los extremos sin desplazar el resto de las filas. Para ID ascendente o descendente no hay un diccionario adicional de proyección; otros órdenes preparan el índice por ID fuera del hilo principal. Una revisión que permanece entre los mismos vecinos modifica el modelo en sitio. Un reset publica referencias a un nuevo orden, no construye una colección masiva de modelos.

El caché no cambia el número de peticiones retenidas. Evicción elimina la entrada del LRU; los contenedores activos retienen solo su modelo hasta que el ListView los recicla. La selección se expresa como IDs y el inspector valida el snapshot en el almacén. La exportación usa snapshots, no el enumerador de modelos.

El ancla WinUI guarda ID, índice y desplazamiento relativo observados; deja actuar al panel nativo y corrige solo cuando el ID deja de estar en la posición esperada. Para un ID eliminado usa el vecino del orden cronológico o una posición acotada del orden no cronológico. Los eventos de entrada se separan de los desplazamientos programáticos de Follow Live. El fallback conserva ID cuando la plataforma admite `ScrollTo`; no se certifica desplazamiento relativo en Mac Catalyst.

En el recorrido nativo comparable a 100.000, la antigua proyección construía por código hasta 100.000 modelos aunque realizaba solo 67 controles. En la primera corrida 2.2 a la misma capacidad, el máximo registrado fue **21 en el LRU** y **46 contenedores realizados**, no 21 objetos totales vivos. Se habían creado acumulativamente 4.390 modelos desde el inicio de la corrida hasta la última ventana completa; esa cuenta no sube por cada ID de cada reset. Con selección y más scroll, cambia la proporción entre LRU y activos.

`-VerifyScrollAnchor` usa el `ScrollPattern` real: busca a 35% y 65% y exige observar la misma primera URL y coordenada (±3 px) tras al menos 50 expulsiones. No representa entradas físicas con ratón o teclado. En la prueba a 50.000, solo el segundo intento pasó.

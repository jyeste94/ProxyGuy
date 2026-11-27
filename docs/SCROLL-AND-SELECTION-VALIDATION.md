# Scroll y selección de ProxyGuy 2.2.1

## Auditoría de 2.2

Fuente: `%TEMP%\ProxyGuy-22-ffcde5e\soak-22\ui-actions.jsonl`, ventana de 30 minutos. Las 49 acciones no observadas no equivalen a 49 fallos del producto.

| Evidencia observada | Acciones | Clasificación histórica |
|---|---:|---|
| Menos de dos filas accesibles; no se llamó a seleccionar | 14 | Descubrimiento / accesibilidad antes de entrada |
| Tabla no expuesta al observador | 1 | Descubrimiento antes de entrada |
| Primera fila no encontrada antes de scroll | 1 | Descubrimiento antes de entrada |
| Excepción COM al llamar a `SelectionItemPattern.Select` | 7 | Error del proveedor; aceptación de entrada desconocida. Reciclaje o pérdida de foco no demostrados |
| Cambio de posición más cambio de primera fila no observados tras llamar a ScrollPattern | 24 | Timeout posterior a entrada; estado nativo no registrado, no se distingue sincronización de un defecto de viewport |
| Cero coincidencias POST no observado tras SetValue | 2 | Timeout posterior a entrada; no distingue observador y publicación |

En código sí había dos riesgos concretos: la restauración podía aplicar una estimación de altura y un offset de una versión anterior del viewport; y el inspector podía conservar el intercambio que el filtro acababa de quitar de la selección visible. También se infería la fila más reciente de `SelectedItems`, en vez de usar `SelectionChanged.AddedItems`.

## Contrato actual

- WinUI conserva el viewport durante deltas con `KeepItemsInView`, incluso si el panel se crea con el primer contenedor y no en `Loaded`. No se usa una corrección manual por cada inserción o expulsión.
- En un reemplazo, una corrección solo puede usar la misma sesión, versión de proyección e input que la originaron. Si el panel ya mantuvo la geometría no hay corrección; si no existe un contenedor válido se navega por el ID, sin multiplicar índice por altura. Un comando de scroll cancela la corrección anterior.
- Seguir tráfico no selecciona ni reordena; sigue el ID nuevo en el orden vigente. La navegación manual alejándose de él suspende el seguimiento. El pan horizontal se controla desde `TrafficColumnScroll`; las filas realizadas reciben el mismo offset.
- El inspector obtiene el snapshot por ID. Si el ID desaparece de la proyección, se conserva otro ID ya seleccionado o se limpia el inspector. La reconciliación no borra y vuelve a agregar elementos que WinUI ya tiene seleccionados.

`PROXYGUY_VIEWPORT_PATH` solo tiene efecto con la identidad y métricas de laboratorio. El diario escribe fuera del dispatcher IDs numéricos, índices nativos, offsets, generación, versión, expulsiones, motivo, entrada, selección y Follow Live. Un ID nulo indica que no se pudo comprobar un contenedor de ese índice, no que se haya sintetizado. No se registran URLs o payloads. El diario corrobora la geometría; no sustituye una acción real de usuario.

## Comparación con el observador de 2.2

En `%TEMP%\ProxyGuy-221\frozen-scroll-50k`, el runner sin modificar de 2.2 validó **59.000/59.000** intercambios y mantuvo 50.000 retenidos. Observó **2/2** anclas intermedias: a 35% permanecieron el ID `24779` y el offset `−12,125` DIP durante 451 expulsiones producidas tras el establecimiento del ancla; a 65%, el ID `40671` y `−7,875` DIP durante otras 446. Son muestras nativas desde el asentamiento de cada salto; no son todos los frames.

Las otras tres acciones de scroll vencieron y la cuarta no se ejecutó antes de acabar la ventana. Las posiciones nativas sí llegaron de `0` a `354` DIP y luego volvieron a `0` al expulsar las filas que separaban el viewport del inicio a 100/s. En ese caso el requisito de detectar simultáneamente, de forma tardía, un cambio de fila y de posición era inadecuado. No se da por probado el input físico con ese protocolo.

## Selección bajo captura mixta

`%TEMP%\ProxyGuy-221\final-SelectionBurst`: 4.500/4.500 respuestas validadas por método, estado, tamaño/bytes y contenido cuando procede. Una secuencia de 100 acciones UIA seleccionó los IDs `1..100`, en orden, mientras el tráfico seguía entrando. El diario confirmó los 100 IDs distintos y el inspector confirmó URL y JSON de `/measure/mix-selection/99`. La acción completa duró 13,87 s, incluidas la navegación, comprobaciones y apertura del inspector; no es p95 de selección individual. La secuencia cubrió las 16 variantes del generador, entre ellas 204, 503, gzip, 64 KiB y headers duplicados. La primera prueba de seleccionar *antes* de que lleguen los headers se agotó buscando el marcador UIA; no se incluye en aquel éxito.

`verified-SelectionBurst` añadió una petición deliberadamente demorada e independiente: el inspector mostró `Pending`, mantuvo el ID `216`, mostró después el JSON de `/measure/mix-selection-pending/0` y el cliente recibió un 200. Ese mismo run volvió a observar los 100 IDs consecutivos y el cuerpo correcto al final (10,92 s para la acción completa). El transporte paralelo se validó aparte: 4.500/4.500.

Una ventana en primer plano no basta para que `FindFirst` resuelva la página: WinUI llegó a responder solo con `PopupHost`/tooltip mientras la captura mostraba la tabla intacta y el aviso de HAR guardado. El observador aparca el puntero en el título de la misma ventana, sin cambiar el foco de otra aplicación, y vuelve a comprobar la raíz. Para la selección ascendente el punto de inicio es **First**, no **Latest**: en un ID ascendente este último navega hacia el final. La corrección del oráculo no se contabiliza como corrección del producto.

## Teclado, rueda y scrollbar

Primera corrida `verified-InteractionSweep`: 19.000/19.000 intercambios de loopback, incluidos 4.000 durante cada nivel con interacción. El observador se quedó sin raíz con controles al salir de 10.000; esta corrida no valida los niveles posteriores. Los controles visibles se tocaron solo en el HWND y PID que se lanzaron para el laboratorio.

| Comprobación | 1.000 antes de carga | 10.000 antes de carga |
|---|---|---|
| Follow Live mantiene selección; rueda lo suspende | Verified | Verified |
| Page Down | Verified cambio de viewport | Verified cambio de viewport |
| Page Up | Failed: WinUI recibió entrada, sin cambio de offset | Partially verified: desplazamiento observado, no se había aislado el efecto de enfocar |
| Barra vertical (seek nativo por UIA) | Verified | Verified |
| Arrastre de la barra | Unsupported por el observador: no expuso thumb | Unsupported por el observador: no expuso thumb |
| Home/End, cambio de orden, dominio y All | Verified | Verified |
| Filtro, multiselección, flecha abajo | Verified | Not verified: controles no observados antes de enviar entrada |

El segundo protocolo aparca el puntero después de rueda/arrastre y, para Page Up/Down y Home/End, enfoca una fila visible y compara con el instante en que WinUI recibió la tecla. Que un intento marque `ActionNotSupported` por falta de thumb no demuestra que un usuario no pueda arrastrarlo. Usa `-InteractionSweep -SweepSize 50000` o `100000` para repetir esos niveles desde un proceso nuevo.

Primera prueba aislada a 100.000: el cliente y el origen validaron las 100.000; el modelo informó 99.855 retenidas y 145 expulsiones, sin pérdida silenciosa. Configurar el máximo de filas no desactiva el presupuesto de memoria. El runner no envió gestos en esa situación; el protocolo usa 105.000 intercambios de precarga y sigue comprobando el recuento antes de empezar.

`sweep-100k-budget` alcanzó 100.000 retenidas con el presupuesto de laboratorio ajustado. Validó 105.000 de precarga y 4.000 de tráfico mixto (109.000/109.000) en el mismo proceso, con cierre `0`. Tras el seek al 40%, el ID `46412` mantuvo offset `−1,25` DIP durante otras 62 expulsiones. Verified: rueda que suspende Follow Live sin selección automática, seek, Home/End, orden ID, autoridad y All. El arrastre quedó Unsupported por falta de thumb. No se llegaron a ejecutar el filtro, la multiselección, la flecha y el pan horizontal: el proveedor no volvió a exponer los controles. El A/B de filtro y la selección de 100 IDs sí corren por separado.

En esa corrida Page Up y Page Down llegaron a WinUI, pero no desplazaron una página. Los offsets bajaban al expulsar filas anteriores mientras el primer ID se mantenía en torno a `105381`. No se contabiliza esa compactación como movimiento físico de la página.

La corrección final convierte Page Up/Down en un cambio de un viewport nativo, acotado al scroll disponible, sin seleccionar por posición. En `page-key-correction`, con entrada física y capturas en paralelo (5.000/5.000 intercambios), Page Down avanzó de `46.407` a `46.761` DIP y del ID `1365` al `1376`; Page Up volvió a `46.407` DIP y al ID `1365`. Los demás límites de UIA siguen siendo independientes. No se repitió esa corrección física a 100.000.

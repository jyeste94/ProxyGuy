# Auditoría de ProxyGuy 2.0

## Punto de partida

`main` limpio al comenzar; rama de trabajo `feature/proxyguy-2-professional-overhaul`. La solución contiene una aplicación .NET 8 MAUI; no contiene proyectos de pruebas. Windows es el destino predeterminado en Windows; Mac Catalyst, en otros hosts. Android e iOS son opt-in. Dependencias directas: MAUI Controls y Compatibility, CommunityToolkit.Maui 8.0.1, CommunityToolkit.Mvvm 8.2.2, Logging.Debug 8.0.1 y Titanium.Web.Proxy 3.1.1397. Se conserva MAUI y el motor actual; no se presupone soporte de captura HTTP/2 ni inspección de frames WebSocket. Referencias de producto: [Proxyman para Windows](https://proxyman.com/windows) e [inspector](https://proxyman.com/docs/basic-features/request-response-viewer).

El primer `dotnet build ProxyGuy.csproj -c Release` restauró y compiló C#/XAML, pero falló en PRI con `MSB4062`: el proyecto fija una ruta de Visual Studio 2022 Enterprise que no existe en el equipo. SDK 8.0.428, workload MAUI 8.0.100, Intel Core i5-1135G7 (8 procesadores lógicos). No hay medición inicial de arranque, latencia o FPS en esa ejecución.
La línea base compiló al indicar el AppxPackage de VS 18 Enterprise: tres advertencias C# y cero errores. No se ejecutó la GUI original debido a la modificación global no reversible con seguridad. La rama nueva elimina la ruta fija.

## Verificación de la auditoría preliminar

Estado en el checkout original: todos los hallazgos de la tabla se reproducen por inspección; el n.º 10 describe un helper, no necesariamente llamadas en el flujo caliente. No es una afirmación de que todos hayan ocurrido en ejecución.

| # | Gravedad | Evidencia original | Corrección requerida |
|---|---|---|---|
| 1 | Alta | `MainViewModel.cs` (1.482 líneas) mezcla ciclo de vida, captura, filtro, detalles y proyecciones. | Separar almacén, proyección e inspector. |
| 2 | Alta | `MainViewModel.MaxTrackedRequests = 500`. | Política explícita y contadores de retención. |
| 3 | Alta | `MaxDomainEntries = 200` retira entradas con peticiones todavía retenidas. | Indexar autoridades del historial retenido. |
| 4 | Media | `PageSize = 100`; la expansión depende del umbral y de un botón. | Lista virtualizada sin paginación visible. |
| 5 | Alta | `OnRequestCaptured` elimina la cabeza sin aviso al llegar a 4.000. | Coalescer por ID y medir pérdidas reales. |
| 6 | Alta | `FlushCapturedQueue` procesa hasta 180 eventos en UI. | Procesar estado e índices fuera de UI. |
| 7 | Media | Publicación fija cada 33 ms, sin medir coste. | Presupuesto de presentación y métricas. |
| 8 | Crítica | `ProxyServerService` guarda `RequestInfo` en `UserData`, lo publica y lo vuelve a mutar junto con los headers. | Revisiones inmutables y propiedad exclusiva. |
| 9 | Alta | `RefreshVisibleRequests` lee filas mutables en `Task.Run` y restablece la colección. | Consultar una proyección consistente y validar su generación. |
| 10 | Media | `ObservableRangeCollection.AddRange` y `RemoveRange` emiten `Reset`. | Notificaciones incrementales en captura; reservar Reset a reemplazos explícitos. |
| 11 | Alta | `UpdateVisibleDomains` compara todos los pares para buscar y reordenar. | Índice por autoridad con altas/bajas incrementales. |
| 12 | Alta | La búsqueda de la sidebar limpia `_selectedDomainKey` si no es visible. | Separar selección del filtrado de la sidebar. |
| 13 | Media | `AddToVisible` y `RefreshVisibleRequests` invierten el orden si hay dominio. | Un criterio de orden para ambos modos. |
| 14 | Alta | `Sidebar.xaml` aloja `CollectionView` en `ScrollView` y stacks. | Viewport finito en una fila `*`. |
| 15 | Alta | `IsBusy` activa una capa sobre toda `MainPage` durante lecturas del inspector. | Estado de carga local. |
| 16 | Media | `OnCurrentRequestChanged` carga los dos cuerpos incluso sin abrir Body. | Carga selectiva por pestaña. |
| 17 | Alta | `BodyStorage.LoadBodyAsync` no recibe token y oculta errores. | Propagar token y mostrar errores locales. |
| 18 | Alta | `ProxyServer` trunca a 200.000 caracteres y omite cargas por encima de 512 KiB. | Política en bytes; separar vista y captura. |
| 19 | Alta | `ResponseSizeBytes = body.Length` pisa longitud declarada. | Conservar medidas independientes y no inventar tamaños. |
| 20 | Alta | `CompletedAt` se asigna antes de leer el cuerpo; usa reloj de pared. | Reloj monotónico y etiquetas con alcance real. |
| 21 | Crítica | `ProxyServer` y `MainPage` cambian a la vez el proxy de Windows. | Un responsable; opt-in. |
| 22 | Crítica | `WindowsProxyHelper.Disable` elimina `ProxyServer` anterior. | Restaurar valores exactos solo con ownership. |
| 23 | Crítica | `App.Window.Destroying` solicita guardado pero no detiene ni restaura proxy. | Garantizar parada en cierre normal y recuperar cambios huérfanos. |
| 24 | Crítica | `Clear` vacía cola y disco pero no identifica callbacks de la sesión anterior; tampoco invalida el filtro en vuelo. | Generación, rechazo de eventos tardíos y limpieza coordinada. |
| 25 | Alta | `GetHostSafe` usa `Uri.Host`; mezcla autoridades con puertos distintos. | Autoridad normalizada, con IPv6, IDN y puerto no predeterminado. |
| 26 | Alta | Los editores Raw enlazan únicamente el body. | Reconstruir línea inicial, headers repetidos y cuerpo disponible; distinguir de bytes de red. |
| 27 | Crítica | `rootCert.pfx` se exporta con contraseña vacía. | Clave protegida, migración y exportación pública solamente. |
| 28 | Crítica | `ShouldCaptureBody` acepta longitud desconocida y no acota la descompresión. | No invocar buffering completo para mensajes que no se puedan acotar. |

## Riesgos adicionales

| Gravedad | Evidencia original | Corrección requerida |
|---|---|---|
| Crítica | El Composer acepta cualquier certificado mediante `DangerousAcceptAnyServerCertificateValidator`. | Validación TLS del sistema sin excepciones. |
| Alta | SSL descifra todo sin reglas habilitadas, e identifica certificados por nombre de emisor. | Descifrado opt-in, identificación por huella y consentimiento explícito. |
| Alta | Reglas de SSL, Map Local y breakpoints enumeran colecciones editadas por UI desde callbacks de red. | Configuración sincronizada o snapshots para lectura. |
| Alta | Los breakpoints no tienen timeout ni cancelación al parar. | Espera acotada y resolución explícita. |
| Alta | `BodyStorage` reutiliza nombres entre ejecuciones y la retención no borra archivos. | Cuota, nombres por sesión y eliminación por referencia. |
| Alta | `PersistenceService` sobrescribe JSON directamente; la carga asíncrona puede competir con arranque. | Arranque ordenado y guardado atómico. |
| Alta | Integración PHP restaura backups pisando cambios externos. | Restauración únicamente si conserva ownership. |
| Media | HAR/Postman toman la proyección visible y crean buffers completos. | Alcance explícito, exportación progresiva y redacción. |
| Media | `MainPage` crea sus propias instancias aunque existen registros DI. | Una instancia y ciclo de vida administrado. |

## Estado de implementación

| Hallazgos | Estado en la rama |
|---|---|
| 1, 8–11, 13, 24, 25 | Store, filtros/orden, adaptador y proyección separan la propiedad. Se eliminaron las colecciones redundantes y su helper Reset. `MainViewModel` aún coordina los comandos y deltas del workspace. |
| 2–7 | Historial con retención y metadatos de 10k/50k/100k. Sin límite independiente de autoridades ni paginación visible. El presupuesto de cambios provoca resincronización, no descarte real. Worker en intervalos de 33 ms y medición del apply; no intervalo adaptativo. |
| 12, 14–17 | Se conserva la selección lógica aunque la búsqueda oculte la autoridad. Viewport virtualizado, sin overlay global, lectura local con cancelación y estado. |
| 18–20, 28 | Límite por bytes, tamaño desconocido explícito y política conservadora para framing/encodings. Duración hasta `AfterResponse`; no es una medición de todos los tramos. |
| 21–23 | Lease exclusivo y reversible con diario, y ciclo de vida Windows probado en loopback sin toma global. Validación manual de WinINet real pendiente. |
| 26, 27 | Raw reconstruido (no bytes de red) y CA protegida; prueba de confianza HTTPS real pendiente. |

No se declara paridad: faltan el coloreado sintáctico, folding/números de línea, captura streaming y la matriz completa de carga/visual. La búsqueda en cuerpos solo lee texto retenido. El motor no da captura streaming sin reemplazar o extender el adaptador.

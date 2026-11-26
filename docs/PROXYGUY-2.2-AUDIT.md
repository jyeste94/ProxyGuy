# Auditoría ProxyGuy 2.2

Rama `feature/proxyguy-2.2-performance-stability` creada desde `ffcde5eede6c50baa9b34dbf4ed35a7e07f2eda8`. Se conservaron el código y documentación históricos 2.0/2.1. Sin cambio de framework ni motor de red.

La referencia se recompiló en Release desde ese commit antes de editar, con scripts de carga congelados en un directorio temporal. Equipo i5-1135G7 (8 hilos lógicos), 16.952.647.680 bytes físicos, Windows 10.0.26300, x64, SDK 8.0.428, ejecución .NET 8.0.34, MAUI 8.0.100, Windows App Runtime 1.5. Pantalla 2880×1800; la ventana normal de validación es 2160×1241 píxeles a 200%. Procesos separados: WinUI, Kestrel, generador, observador UIA y muestreador. Se usó captura de texto por defecto, sin proxy global; retención 50.000/100.000 según escenario. Puertos y perfiles distintos para cada corrida.

Hallazgos reproducidos o leídos en código:

- El pipeline HTTP/1 validó las tasas cortas; el observer no siempre verificó la UI, aun con conteo de red exacto. Separar ambas columnas.
- `ObservableItemTemplateCollection` de MAUI 8 materializa toda la proyección aunque solo recicle unas decenas de controles. Las eliminaciones al principio inducían desplazamiento lineal del array por revisión.
- La vista Structure anterior volvía a escanear un snapshot completo cada vez que cambiaba su versión global. El índice incremental conserva exactamente los segmentos codificados, contabiliza su memoria dentro de retención y poda al expulsar.
- WinUI RichEdit era acotado por página y límite de tokens, pero hasta 1.200 formatos se aplicaban sincrónicamente. La aplicación se divide en lotes de 128 con invalidación por revisión del documento.
- HAR ya escribía incrementalmente, pero descargaba al stream por entrada. El exportador agrupa escrituras (32 KiB), conserva duplicados, no crea modelos de fila y señala errores de disco. El picker nativo sigue siendo una superficie separada.
- La interrupción histórica con código 0 no se atribuyó a memoria ni a otro origen sin evidencia. Ver [cierre](SHUTDOWN-INVESTIGATION.md).

Estrategia de dependencias: medir primero con las versiones fijadas; actualizar SDK/MAUI/Windows App SDK en una rama separada, revalidando el handler, WinINet y las mismas trazas. Un cambio de versión no sustituye una reproducción.

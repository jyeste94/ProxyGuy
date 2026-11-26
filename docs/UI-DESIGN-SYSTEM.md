# Diseño de escritorio

`Resources/Styles/Desktop.xaml` contiene los colores claros/oscuros del workspace y las bases de texto, botón, control de columna, separador y fila. `Styles.xaml` mantiene las tipografías nativas (Segoe UI/SF Pro Text) y Consolas/Menlo para código. Priorizar dimensiones compactas y herramientas nativas antes que iconos dependientes de fuentes de Windows.

- **Toolbar:** listener y grabación independientes; acciones de captura; Composer y reglas. **Tools** abre acciones menos frecuentes y diagnósticos encima del workspace; **Settings** abre puerto, toma del proxy del sistema, tema, layout y retención.
- **Fuentes:** la búsqueda de autoridades no altera la consulta de tráfico. Una selección fuera de la búsqueda sigue activa. `CollectionView` está en una fila `*`, no dentro de `ScrollView`. El modo jerárquico usa una copia local de la [Public Suffix List](https://publicsuffix.org/list/public_suffix_list.dat), MPL 2.0, revisión `88260fe6a68fd46fbf3af5d6df49a575551d4728`; no descarga datos durante la captura.
- **Tráfico:** cabecera fija, ordenación numérica, multiselección y acciones contextuales, filas de 28/34 DIP y navegación First/Latest. **Columns** permite mostrar, ocultar, reordenar y ajustar anchos; la barra horizontal de la cabecera desplaza también las filas sin anidar la lista vertical. Follow Live sigue el orden cronológico ascendente.
- **Inspector:** abajo, derecha, expandido o escondido. Vistas independientes de request/response en modo único, lado a lado o apilado, con separadores. Metadatos inmediatos, raw reconstruido, pretty JSON, árbol JSON perezoso, texto y vista hexadecimal. No ejecuta HTML ni JavaScript. El visor nativo proporciona selección/copia y búsqueda; no ofrece coloreado sintáctico, folding de código o numeración de líneas.
- **Preferencias:** Light/Dark/System, ancho de sidebar, proporción del inspector, densidad, ventana Windows, favoritos, filtros guardados y reglas. Los cuerpos e historial no forman parte de preferencias.

Atajos Windows: Ctrl+F (búsqueda), Ctrl+Shift+F (fuentes), Ctrl+B (sidebar), Ctrl+L (Clear con confirmación), Ctrl+N (Composer), Ctrl+R (abrir en Composer), Ctrl+Shift+C (cURL), Ctrl+S (HAR), Ctrl+Shift+D (densidad), Delete y Home/End fuera de campos de edición.

Referencias de flujo: [Proxyman Windows](https://proxyman.com/windows), [Request/Response Viewer](https://proxyman.com/docs/basic-features/request-response-viewer). Sin assets, marca ni código de terceros.

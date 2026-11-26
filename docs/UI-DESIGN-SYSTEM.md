# Diseño de escritorio

`Resources/Styles/Desktop.xaml` contiene los colores claros/oscuros del workspace y las bases de texto, botón, control de columna, separador y fila. `Styles.xaml` mantiene las tipografías nativas (Segoe UI/SF Pro Text) y Consolas/Menlo para código. Priorizar dimensiones compactas y herramientas nativas antes que iconos dependientes de fuentes de Windows.

- **Toolbar:** listener y grabación independientes; acciones de captura; Composer y reglas. Clear requiere una segunda acción visible sin bloquear la representación con un diálogo. **Tools** abre diagnósticos y prueba local; **Settings** incluye transporte, temas, layout, retención y límites de cuerpos.
- **Fuentes:** la búsqueda de autoridades no altera la consulta de tráfico. Una selección fuera de la búsqueda sigue activa. `CollectionView` está en una fila `*`, no dentro de `ScrollView`. El modo jerárquico usa una copia local de la [Public Suffix List](https://publicsuffix.org/list/public_suffix_list.dat), MPL 2.0, revisión `88260fe6a68fd46fbf3af5d6df49a575551d4728`; no descarga datos durante la captura.
- **Navegación:** Sequence mantiene intercambios independientes. Structure permite explorar host, segmentos exactos y endpoint con breadcrumb y contadores sin quitar tráfico del historial. El modo plano permite ordenar autoridades por nombre o última actividad.
- **Tráfico:** cabecera fija, ordenación numérica, multiselección y acciones contextuales, filas de 28/34 DIP y navegación First/Latest. **Columns** permite mostrar, ocultar, reordenar y ajustar anchos; la barra horizontal de la cabecera desplaza también las filas sin anidar la lista vertical. Follow Live sigue el orden cronológico ascendente.
- **Inspector:** abajo, derecha, expandido o escondido. Request/Response en modo único, lado a lado o apilado con separadores; el panel activo se puede maximizar temporalmente. CodeViewer usa RichEditBox de WinUI para selección, resaltado, números de línea, plegado JSON/XML, wrap, zoom y búsqueda. Es pasivo y paginado, no un WebView ni un IDE. macOS usa un Editor de solo lectura sin esas extensiones nativas.
- **Preferencias:** Light/Dark/System, ancho de sidebar, proporción del inspector, densidad, ventana Windows, favoritos, filtros guardados y reglas. Los cuerpos e historial no forman parte de preferencias.

Atajos Windows: Ctrl+F (búsqueda), Ctrl+Shift+F (fuentes), Ctrl+B (sidebar), Ctrl+L (Clear con confirmación), Ctrl+N (Composer), Ctrl+R (abrir en Composer), Ctrl+Shift+C (cURL), Ctrl+S (HAR), Ctrl+Shift+D (densidad), Delete y Home/End fuera de campos de edición.

Referencias de flujo: [Proxyman Windows](https://proxyman.com/windows), [Request/Response Viewer](https://proxyman.com/docs/basic-features/request-response-viewer). Sin assets, marca ni código de terceros.

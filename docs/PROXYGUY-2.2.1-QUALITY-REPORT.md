# ProxyGuy 2.2.1 — estabilización Windows x64

Rama `feature/proxyguy-2.2.1-final-stabilization`, base publicada `855d0ad7a37c377672ee9bcf3c8ffea7c1ced964`. Los resultados de 2.1 y 2.2 siguen en sus informes separados. Esta rama no es una release pública.

## Verificación de producto

| Comprobación | Estado | Evidencia y límite |
|---|---|---|
| Release de laboratorio Windows x64 | Verified | .NET 8 / WinUI; compilación sin warnings ni errores; identidad y perfil aislados. |
| Suite de regresión | Verified | **250/250**, conserva las 218 de 2.2 y añade 25 pruebas representativas de filtros/Structure y siete de destino atómico. |
| HTTP, grabación e inspector | Verified | GET, POST, gzip, chunked, longitud desconocida, 204/503, reenvío de 2 MiB, duplicados de headers, JSON/Hex, plegado, búsqueda de cuerpos, pausa sin perder reenvío, reinicio y cierre. |
| Herramientas | Verified | Map Local (bytes/estado), Breakpoint (Pause/Resume) y Composer (consentimiento más respuesta local) con `-VerifyTools`. |
| HTTPS autorizado | Verified | Confianza propia del cliente, cuerpo POST/PUT, reuso y concurrencia, CONNECT opaco sin regla, upstream expirado/hostname incorrecto, puerto ocupado y CA protegida persistida. No se instaló confianza global. |
| Dominios y Structure | Partially verified | Smoke real entra en el host con puerto y en el endpoint exacto antes de volver a Sequence. Modelo independiente: 2.048 autoridades, exacto/prefijo y expulsión. No equivale a miles de controles UI, ni cubre todos los favoritos/IPv6/subdominios. |
| Viewport a retención | Partially verified | WinUI mantuvo ID y offset durante expulsiones a 50.000 y 100.000. Rueda, Follow Live y Home/End verificados; Page Up/Down corregidos y repetidos con carga desde 1.000 filas. No se verificaron arrastre de thumb ni pan horizontal bajo carga. [Evidencia](SCROLL-AND-SELECTION-VALIDATION.md). |
| Selección de peticiones | Verified | `verified-SelectionBurst`: 100/100 IDs observados, todas las variantes mixtas y URL/cuerpo correctos. Una petición con espera deliberada pasó de `Pending` a un cuerpo JSON correcto conservando el ID seleccionado. |
| Exportación HAR WinUI | Verified (cinco ámbitos); Partially verified (cancelación de escritura) | Fila, varias seleccionadas, autoridad, filtradas y sesión con captura; resultados parseados, redacción, cancelación del picker, conservar/reemplazar con consentimiento, permisos denegados y cierre. `-ProveHar`: 640 entradas parseadas durante 2.500/2.500 respuestas. No se pulsa Cancel export a mitad de escritura en WinUI; la cancelación a mitad y disco lleno se verifican con tests de destino. |
| Filtro representativo | Verified (modelo) | Proyecciones exactas frente a oráculo independiente y 80 muestras/caso en Release. Los cuantiles de motor no incluyen debounce, aplicación ni composición; regex larga y ordenaciones completas pueden superar 200 ms. [Resultados](FILTER-VALIDATION.md). |
| Filtro WinUI comparable a 100.000 | Verified (POST ausente + restablecer GET) | 5/5 ciclos por build y 108.000/108.000 intercambios por build. A/B contemporáneo: 183,89 → 160,72 ms p95 con debounce (`n=10` por build; 153,53 con ventanas estrictamente dentro de la carga). Primera 2.2.1 a 232,72 ms, conservada en el informe. [Fases y memoria](FILTER-VALIDATION.md). |
| Carga continua y observador | Partially verified | 109.000/109.000 con un PID a 100.000: transporte verificado y cierre normal; solo 7/14 acciones completadas en esa corrida anterior a corregir Page Up/Down. `-PerformanceOnly` verificó 800/800 sin acciones UIA ni diario de viewport en la ventana. Soaks de 60/120 min no ejecutados completos. |
| UX WinUI | Partially verified | Vista real 1920×1007 en claro/oscuro; se conserva el layout y se distingue el estado sin tráfico del filtro sin coincidencias. [Vacío](screenshots/v2.2.1/proxyguy-empty.png) · [JSON](screenshots/v2.2.1/json-code.png) · [Oscuro](screenshots/v2.2.1/proxyguy-dark-inspector.png) · [Structure](screenshots/v2.2.1/url-structure.png). No hay matriz completa de DPI/lectores de pantalla. |
| WinINet/PAC, confianza de sistema y primer inicio limpio | Not verified | Windows Sandbox no disponible. No se usaron proxy global ni certificados del usuario. La prueba de lease simulada no sustituye un perfil descartable. |
| macOS y protocolos fuera del alcance | Not verified / Unsupported | No se ejecutó Mac Catalyst en Windows. Sin inspección de HTTP/2 o frames WebSocket; no se promete paridad con Proxyman. |

### Memoria a retención estable

Ventanas a 100/s de `frozen-scroll-50k`, mismo proceso y 50.000 retenidas. Se tomaron solo muestras completas de cinco segundos contenidas en cada ventana de 20 s (`n=3` cada una).

| Mediana (MiB) | Scroll cercano al inicio | Ancla intermedia posterior |
|---|---:|---:|
| Working set | 472,75 | 490,62 |
| Private bytes | 343,00 | 360,83 |
| Administrada estimada | 131,07 | 124,76 |
| Heap tras GC | 138,88 | 140,97 |
| Comprometida tras GC | 153,67 | 155,06 |

El crecimiento de working set coincide con `private bytes` mayores, y es mucho mayor que el aumento del heap tras GC. No aísla WinUI, RichEdit, recursos residentes ni fragmentación; falta instrumentación nativa y un periodo suficientemente largo. No se declara fuga ni plateau. El 2.2 histórico, de 30 min completos, no se sustituye con 40 s ni se compara como si fueran ventanas equivalentes.

A 100.000 retenidas, cinco muestras completas de `ab-revised`: máximo de 554,59 MiB de working set y 424,84 MiB privados, frente a 555,81/427,70 MiB en el control 2.2. La primera 2.2.1 había llegado a 574,94 MiB. Los tres máximos se observaron en ventanas de 30 s; no demuestran estabilidad prolongada. No se ejecutaron completos los soaks de 60 ni 120 minutos.

Registros locales bajo `%TEMP%\ProxyGuy-221`; no copiar `profile` ni capturas/HAR del laboratorio al portable. [Recorrido manual](MANUAL-ACCEPTANCE-TEST.md) y [pruebas prolongadas](SOAK-TESTING.md).

## Criterios de distribución

**Candidato interno:** exige evidencia de la compilación, suite, arranque seguro, cierre, scroll y selección representativos, autoridad/Structure, inspector, HTTP, HTTPS, HAR nativo, retención y rendimiento comparable. Una limitación demostrada del observador no se clasifica como fallo de producto, pero tampoco se contabiliza como prueba positiva.

**Portable interno generado.** Abre `artifacts/ProxyGuy-2.2.1-win-x64/portable/ProxyGuy.exe` o extrae `artifacts/ProxyGuy-2.2.1-win-x64/ProxyGuy-2.2.1-win-x64.zip`. ZIP **Verified**: extracción vacía, tamaño y SHA-256 verificados para los 371 archivos, manifiesto de PE `ProxyGuy.WinUI.app 2.2.1.0`, versión de ensamblado `2.2.1.0`, PRI, icono y dependencias .NET 8 x64 / Windows App Runtime 1.5 x64. No contiene perfil, marcador de laboratorio, claves privadas, logs, sesiones/capturas ni dumps. El primer empaquetado se rechazó porque `dotnet publish` omitía `ProxyGuy.pri`; el proyecto lo incluye explícitamente ahora.

SHA-256 del ZIP: `1aefea8493a1920a6bb7b46a841a0fd610fa93353a19088f7daaec27ae31e840`. Versión informativa: `2.2.1+f587bb41196c5d213d9a20e903377264c13ea290`. La extracción verificada no se lanzó en el perfil personal; la ejecución de las pruebas fue con el build aislado. [Ejecución, actualización y retiro](RELEASE-CHECKLIST.md).

**Release pública:** además exige WinINet/PAC y recuperación real en usuario descartable, instalación limpia desde ZIP, soak prolongado satisfactorio, revisión visual amplia, seguridad/dependencias y aprobación explícita. [Checklist de distribución](RELEASE-CHECKLIST.md).

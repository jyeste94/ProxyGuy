# Checklist de distribución Windows x64 — 2.1

## Construir sin publicar

Desde PowerShell en Windows con SDK .NET 8, workload MAUI y Visual Studio con las herramientas de Windows/PRI:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build-WindowsCandidate.ps1 `
  -OutputDirectory "$env:TEMP/ProxyGuy-2.1-candidate"
```

El directorio debe ser nuevo. El resultado es una carpeta `portable`, un ZIP y su SHA-256. Este script no firma binarios, no instala runtimes, no modifica el proxy y no publica una GitHub Release. El workflow de CI empaqueta y sube un artefacto de Actions, no una release. No uses el ejecutable de laboratorio ni un ZIP que contenga `ProxyGuy.Validation`.

## Portable frente a instalador

El portable framework-dependent es la opción para esta rama: conserva WinUI/PRI/MAUI juntos, es fácil de extraer/eliminar y no precisa firma para producir el ZIP. El `runtimeconfig.json` exige `Microsoft.NETCore.App` 8.0 x64; WinUI usa Windows App Runtime 1.5 x64. Instala ambos runtimes de Microsoft si faltan. No se entrega un `.exe` suelto. MSIX/instalador requiere validar firma, identidad, instalación de dependencias, actualización preservando el perfil y reglas de eliminación; no se genera ni se firma aquí.

## Comprobaciones de entrega

- Confirmar `ProxyGuy.exe` con nombre ProxyGuy, versión 2.1.0 y recursos de Windows. Comprobar SHA-256 y extraer a un directorio vacío. Ejecutar desde el directorio extraído, no desde el árbol de compilación.
- En una VM x64 limpia Windows 10/11: comprobar instalación de dependencias, primer inicio sin listener, localhost, apagado y segundo inicio con las preferencias. La compilación de laboratorio no sustituye una instalación limpia.
- Activar la toma del proxy y la CA de prueba solo en un usuario descartable. Verificar Stop, cierre inesperado y **Settings → Restore previous proxy**. Eliminar confianza por huella en **Tools → Root certificate**, no por nombre. Revisar [HTTPS](HTTPS-VALIDATION.md) y [seguridad](SECURITY.md).
- Antes de retirar el portable, para la captura y restaura el proxy; retira la CA si se instaló. Después elimina la carpeta extraída. Eliminar también datos de aplicación es opcional y elimina preferencias, no sesiones guardadas en otros lugares.
- No publicar, etiquetar ni firmar una release hasta aprobar explícitamente la matriz de [calidad](PROXYGUY-2.1-QUALITY-REPORT.md).

## Ejecución local

Extrae el ZIP completo, abre `ProxyGuy.exe`, deja desactivado **System proxy on start** y pulsa **Start proxy**. Configura únicamente el cliente que vas a depurar con `127.0.0.1:9090`, o usa **Tools → Test local proxy** para comprobarlo sin cambiar el sistema. La build de producción usa el perfil de la aplicación; no confundas su configuración con `PROXYGUY_VALIDATION_DIR`, disponible solo en el build de laboratorio.

**Validación registrada:** versión `2.1.0.0`, identidad `ProxyGuy`, icono, runtimeconfig, PRI de WinUI y ausencia del marcador de laboratorio en el ZIP. Extracción en directorio vacío: 370 archivos y hashes de ejecutable, ensamblado, PRI e icono iguales a los del directorio de empaquetado. Se verificó arranque y cierre con la variante Release aislada; no se ejecutó el ZIP de producción en el perfil personal ni en una VM limpia.

Artefacto local: `%TEMP%\ProxyGuy-21\release\ProxyGuy-2.1.0-win-x64.zip` (SHA-256 `fe6cccf8387e0a319e1105d66f33f295a2ab80111e321b1f342c827c25a09be9`). El contenido corresponde al código de aplicación de `049502acea`; no está incluido en Git.

## Puerta de 2.2 — no distribuir el binario de laboratorio

- Exigir continuidad del PID original, del tiempo de inicio y del listener durante las sesiones largas; no contar una sesión reemplazada ni un éxito solo de HTTP como estabilidad total.
- Confirmar retención y navegación bajo expulsión, consistencia de inspector/filtro, p95 de filtrado a 100.000 y ausencia de regresiones HTTP, HTTPS, HAR y WinINet/PAC. Consultar las pruebas y bloqueos en [calidad 2.2](PROXYGUY-2.2-QUALITY-REPORT.md).
- Solo entonces versionar y generar un candidato portable Windows x64 2.2.0, verificar arranque limpio en un guest y comprobar runtime, permisos, liberación de puerto y recuperación exacta del proxy. Inventariar y verificar SHA-256 al extraer el ZIP. Excluir perfiles, dumps, capturas, HAR, CA y marcadores de laboratorio.
- No etiquetar ni publicar sin autorización. El artefacto y SHA-256 anteriores son exclusivamente de 2.1.

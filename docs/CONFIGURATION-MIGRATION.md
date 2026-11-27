# Actualización y rollback

El candidato no cambia `ApplicationId`, identidad PE ni serialización de preferencias/sesiones. Cambia la versión, no la identidad. Se conservan ajustes de ventana, tema, columnas, paneles, filtros/favoritos, SSL, reglas, PHP, puerto y retención en las mismas rutas previstas. No se introduce versión de esquema ni se reescribe un archivo futuro o corrupto a propósito.

1. Detener el listener en 2.2.1 y cerrar la ventana. Si existía un lease, confirmar su restauración antes de actualizar.
2. Guardar una copia privada del perfil y sesiones explícitas. No mover ni publicar `rootCert.protected`: la protección de Windows está ligada al usuario. No copiar certificados de trabajo a un lab.
3. Extraer el ZIP completo de 2.3 a otra carpeta. Primero comprobar el flujo en un perfil descartable con datos sintéticos. En 2.3 verificar que ajustes y huella de CA no cambian antes de habilitar el proxy global o la confianza.
4. Para volver a 2.2.1, detener y cerrar 2.3, comprobar el lease y ejecutar el portable anterior desde su propia carpeta. Si una preferencia cambió durante evaluación, restaurar la copia privada para recuperar su valor anterior; no borrar archivos ajenos.

**Verificado en un perfil de laboratorio:** `Smoke-Https.ps1 -PreviousApp ...` generó la CA con el build 2.2.1, hizo HTTPS con 2.3 usando esa CA y volvió a 2.2.1, que leyó la regla desactivada y reenvió CONNECT opaco. Hashes de CA pública y `rootCert.protected` idénticos durante actualización y rollback. Se usaron un puerto no predeterminado y una regla de origen v1; no certifica todas las preferencias ni la apertura de sesiones guardadas provenientes de instalaciones reales. No se instaló confianza en Windows.

La prueba usó una CA vigente. El código heredado rota una CA **caducada** al iniciar el listener, independientemente de la actualización, y no instala confianza en la nueva CA. Comprueba vigencia y huella antes de actualizar. Conversión de esa rotación en un flujo explícito y validación de CA caducada quedan pendientes; no se promete conservar la huella de una CA caducada.

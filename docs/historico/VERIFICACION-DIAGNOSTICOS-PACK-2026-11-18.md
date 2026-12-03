# Diagnósticos del pack en el asistente 1.5.14

Fecha 18 de noviembre de 2026. Implementado y verificado en local.

El 3 de diciembre de 2026 se comprobó que la ruta de diagnósticos estaba
disponible en producción. Las ediciones Online y Completa de 1.5.14 se
importaron como candidatas privadas desde `11aad8c`. La descarga habitual
que se probó ese día aún servía 1.5.12. Quedan pendientes el piloto y la
activación. [Ejecución de publicación](https://github.com/zetaits/KioskClinicaPC/actions/runs/47133725671)

El asistente conserva y envía el diagnóstico de cada ejecución. El panel
permite localizarla por aplicación, versión y resultado. El procedimiento
está en la [guía del asistente](../ASISTENTE-EQUIPOS.md#estado-y-diagnósticos).

## Verificación

- Compilación de la solución con .NET 10, cero errores. La consulta de
  avisos de vulnerabilidades de NuGet no estuvo disponible (`NU1900`).
- 110 pruebas relevantes del servidor y 27 del asistente superadas. Las
  pruebas de canales de Windows se repitieron fuera del aislamiento.
- Los casos de diagnóstico cubren descarga fallida de Chrome y LibreOffice
  con resultados simulados, pérdida de conexión, recuperación de una
  ejecución interrumpida, reenvío sin duplicados, credenciales, tamaño,
  filtrado, descarga autenticada y caducidad.

## Pendiente de validación y activación

- Probar ambas ediciones en Windows 10 y 11, repetir el pack en un equipo
  afectado y comprobar en el panel los resultados de Chrome y LibreOffice
  antes de activar la candidata.

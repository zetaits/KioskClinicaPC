# Asistente 1.5.15 y manifiestos WinGet en la VPS

Verificación local del 3 de diciembre de 2026.

| Comprobación | Estado |
| --- | --- |
| Pruebas de la solución | 640 superadas. Incluyen importaciones en conflicto, conservación de la copia válida, caducidad, selección exacta, versión anterior del mismo canal, conservación de una instalación superior y envío de un informe parcial. Las pruebas de canal Win32 necesitaron ejecutarse fuera del sandbox. Tras añadir la comprobación de cobertura para publicar, se repitieron las 10 pruebas del filtro de manifiestos y API del pack. |
| Sincronización | La prueba local con un repositorio Git de ejemplo confirmó la extracción selectiva desde un solo commit y el reintento tras HTTP 409. |
| Servidor Linux | Generado en modo Release. |
| Builds de prueba 1.5.15 | Online (64 846 392 bytes) y Completa (266 257 365 bytes) generadas y comprobadas con `--diagnose-json`, incluido el trabajador. Usan credenciales de prueba y `setup.invalid`. |
| Despliegue en la VPS | Release `20261203173448-bde52d1f8c946690`, generada desde `ae2432d`. La comprobación pública devolvió HTTP 200 en `/health/ready` y HTTP 401 en la ruta de manifiestos sin credenciales. |
| Primera sincronización en producción | 226 manifiestos importados para la revisión 26 desde `9196d762427fde06496d0a4d6d5ee997788884d9`. El workflow no registró paquetes pendientes de copia. [Ejecución de sincronización](https://github.com/zetaits/KioskClinicaPC/actions/runs/47153342676) |
| Candidata privada 1.5.15 Online y Completa | Importada en la VPS el 3 de diciembre de 2026 desde `ae2432d`. CI confirmó 640 pruebas en Release, el diagnóstico de ambas ediciones y la importación. Online ocupa 65 386 220 bytes y Completa, 268 458 494 bytes. [Ejecución de publicación](https://github.com/zetaits/KioskClinicaPC/actions/runs/47154243040) |
| Piloto limpio, desfase y diagnóstico de LibreOffice | Pendientes en las VMs de prueba. |
| Activación | Pendiente del piloto y de los informes del panel. La 1.5.14 debe seguir disponible para recuperación. |

## Evidencia del piloto

1. En Windows 11 limpio con WinGet preparado, bloquear
   `raw.githubusercontent.com` y ejecutar el pack de referencia. Registrar la
   edición del asistente, la revisión del pack y el ID del diagnóstico.
2. Con una versión reciente disponible en WinGet y todavía ausente en la copia
   de la VPS, verificar la selección de una versión anterior del mismo canal y
   el motivo en el resultado. En un equipo donde ya esté instalada una versión
   superior, verificar que se conserva. Tras sincronizar la versión reciente,
   repetir desde una instantánea limpia y verificar que se elige.
3. En la VM afectada por LibreOffice, capturar el HRESULT, la versión, el Visual
   C++ Redistributable declarado y el log nativo. Si reaparece `0x8A150110`,
   determinar con ese log si falló la descarga, instalación o detección de la
   dependencia.
4. Confirmar en **Instalador → Diagnósticos del pack** el informe del piloto
   limpio y el de un fallo controlado. Activar la candidata solo con ambos
   informes y el pack de referencia verificado. Confirmar que 1.5.14 sigue
   disponible para recuperación.

La [guía del pack](../PACK-WINGET.md#sincronización-de-manifiestos) describe el
orden de despliegue. Los [códigos de WinGet](https://github.com/microsoft/winget-cli/blob/master/doc/windows/package-manager/winget/returnCodes.md)
y el [manifiesto de LibreOffice 26.8.3.1](https://github.com/microsoft/winget-pkgs/blob/master/manifests/t/TheDocumentFoundation/LibreOffice/26.8.3.1/TheDocumentFoundation.LibreOffice.installer.yaml)
documentan el código de dependencias y los paquetes Visual C++ por arquitectura.

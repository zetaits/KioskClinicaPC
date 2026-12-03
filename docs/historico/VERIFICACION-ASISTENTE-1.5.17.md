# Requisitos del pack WinGet en el asistente 1.5.17

| Comprobación | Estado |
| --- | --- |
| Pruebas Release | 660 superadas. Las pruebas de canalización local se ejecutaron fuera del sandbox. |
| Resolución y cola | Verificación automatizada de requisitos instalados, compartidos, indirectos y con mínimos distintos. Incluye una característica deshabilitada, bibliotecas y dependencias externas sin verificar, manifiestos ambiguos, ciclos, fallos, reinicios y reanudación. |
| Alcance de la sincronización | Pruebas de API con y sin solicitud de requisitos. Prueba local del script de sincronización con un repositorio Git de prueba, un requisito indirecto y un ciclo. |
| Compilación local | Trabajador y ediciones Online y Completo compilados y comprobados con `--diagnose-json`. Los asistentes locales contienen configuración ficticia. |
| Piloto limpio con las seis aplicaciones | Pendiente de la prueba del usuario. Verificar la ausencia de Visual C++ x64 antes de instalar. |
| Despliegue de la VPS y sincronización de producción | Pendientes de acceso SSH. |
| Candidata privada 1.5.17 | Pendiente del despliegue y de la sincronización. |
| Activación | Pendiente del piloto y la revisión de diagnósticos. |

Usar dos ejecuciones sobre el mismo estado limpio de Windows, una con 1.5.16 y
otra con 1.5.17, y seleccionar las mismas seis aplicaciones de la misma revisión
del catálogo. Registrar la edición del asistente, el commit de los manifiestos,
la versión de WinGet y el ID de cada ejecución.

Para 1.5.17, el resultado exigido es **6 de 6 aplicaciones verificadas en la
primera ejecución**. En **Instalador → Diagnósticos del pack**, comprobar que
Visual C++ x64 se verificó antes del inicio nativo de LibreOffice y que el
resultado conserva el total de seis aplicaciones. Comparar el tiempo de
comprobación previa y el de cola con 1.5.16. En 1.5.17, `PackPreflight` mide
la comprobación antes de autorizar la cola y `PackExecution` mide su ejecución. En 1.5.16,
usar también los eventos locales `Preflight` y los tiempos de preparación del
requisito al interpretar la comparación.

Conservar la candidata 1.5.16 para la comparación. Tras desplegar y sincronizar
la VPS, publicar 1.5.17 como candidata privada. Activarla después de comprobar
el piloto y sus diagnósticos en el panel.

Desde la copia de publicación de 1.5.17, ejecutar
`.\deploy-equipment-candidate.ps1`. El comando usa el despliegue habitual,
verifica la disponibilidad pública y espera a que GitHub Actions sincronice
los manifiestos y publique la candidata privada.

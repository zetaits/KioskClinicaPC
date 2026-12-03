# Visual C++ x64 antes de LibreOffice

El piloto de 1.5.15 verificó cinco de seis aplicaciones. WinGet devolvió
`0x8A150110` al preparar una dependencia de LibreOffice. El registro nativo
identificó `0x80070020` por un archivo en uso. LibreOffice se instaló al
reabrir el asistente en el mismo arranque.

| Comprobación | Estado |
| --- | --- |
| Solución en Release | 656 pruebas superadas. |
| Dependencia x64 y versión mínima del manifiesto | Pruebas automatizadas superadas. |
| Dependencia ya instalada, fallo, aviso de reinicio y reinicio que impide continuar | Pruebas de cola y reanudación superadas con resultados simulados. |
| Piloto limpio con las seis aplicaciones | Pendiente. Verificar primero que el Redistributable x64 está ausente. |
| Candidata privada 1.5.16 | El workflow de publicación privada terminó correctamente desde `a829fac`. [Ejecución de publicación](https://github.com/zetaits/KioskClinicaPC/actions/runs/47202231346) |
| Activación | Pendiente del piloto y la revisión de diagnósticos en el panel. |

En **Instalador → Diagnósticos del pack**, registrar el ID de la ejecución y
la revisión del pack. Confirmar seis de seis aplicaciones verificadas en la
primera ejecución y comprobar que la verificación de
`Microsoft.VCRedist.2015+.x64` precede a la instalación de LibreOffice.
Comprobar el aviso de reinicio, el estado pendiente al bloquearse la
instalación y el código nativo de un fallo antes de activar la candidata.

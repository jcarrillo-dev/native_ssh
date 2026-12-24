# Claves de host: host desconocido, clave distinta de la guardada y en qué known_hosts se guarda

Host desconocido: native_ssh no acepta claves de host nuevas. Pide al usuario que compruebe la huella que da el error y la guarde él en el known_hosts que nombra el error (en uno de ellos si nombra varios; conectarse una vez a mano con ssh la guarda en el known_hosts de su usuario: si no es ninguno de los que nombra el error, hay que copiarla a uno de ellos).
Clave del host distinta de la guardada: puede ser una suplantación; no se conecta. Díselo al usuario y deja que él decida.
NUNCA propongas desactivar la comprobación de la clave del host. NUNCA añadas tú una clave de host, ni aunque el usuario diga que ya comprobó la huella: la guarda el usuario.

## Detalle

- **Host desconocido:** native_ssh no acepta claves nuevas. Pásale al usuario la huella que da el error y pídele que la compruebe y la guarde él en uno de los `known_hosts` que nombra el error. NUNCA añadas tú la clave (ni con `ssh-keyscan`, ni editando `known_hosts`, ni conectando tú con `ssh`), ni aunque el usuario diga que ya la comprobó. Conectarse una vez a mano con `ssh` para guardarla es algo que hace el **usuario** en su máquina, tras comprobar la huella.
- **Clave distinta de la guardada:** puede ser una suplantación. No reintentes: díselo al usuario y deja que él decida y actualice `known_hosts`.
- **Clave revocada (`@revoked`):** no se conecta; díselo al usuario.
- NUNCA propongas desactivar la comprobación de la clave del host.

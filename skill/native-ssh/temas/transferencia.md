# Copiar archivos entre local y servidor: ssh_upload_file, ssh_download_file, bandeja local, reanudación y cuándo ssh_write_file

Para cualquier archivo que deba ir de tu máquina al servidor o al revés (binarios, comprimidos, volcados, imágenes, un log grande que vas a analizar con tus herramientas locales), usa SIEMPRE estas dos herramientas: el contenido no pasa por tu contexto. NUNCA lo copies con `base64`, `cat`, `xxd` ni heredocs por `ssh_exec`, ni leyendo un archivo con `ssh_read_file` para pegarlo en local, ni pasando su contenido a `ssh_write_file`.

## ¿Te sirven?

Solo si tienes herramientas locales para crear o leer archivos (copiar a la bandeja, leer lo bajado). Si solo tienes las herramientas de native_ssh (un cliente configurado así a propósito, para que no lea otros archivos locales), NO puedes crear ni leer archivos de la bandeja: para leer usa `ssh_read_file` (por tramos), `ssh_search` o `guardarSalida`; para escribir, `ssh_write_file`. No bajes un archivo que no vas a poder leer.

## La bandeja local

native_ssh solo lee y escribe en su bandeja local: `<temporal del sistema>/native_ssh-<usuario>/` (en Linux `$TMPDIR` o `/tmp`; en Windows `%TEMP%`), o `NATIVE_SSH_BANDEJA` si el usuario la definió.

- **Subir:** copia antes el archivo a `send/` con las herramientas de tu cliente (`cp`, o tu herramienta de escribir archivos) y pasa en `nombreLocal` su nombre relativo dentro de `send` (`app.tar.gz`, `build/app.tar.gz`).
- **Bajar:** el archivo queda en `recv/<nombreLocal>`; la respuesta da la ruta local absoluta. Es un directorio **temporal** (en Linux suele ser tmpfs): si debe quedarse, cópialo a su sitio en tu carpeta de trabajo nada más bajarlo.
- Nada fuera de la bandeja: ni rutas absolutas, ni `..` que salgan de ella, ni enlaces simbólicos. No intentes rodearlo.
- La `ruta` remota sigue las reglas de las demás herramientas: absoluta, relativa al directorio fijado con `ssh_set_cwd` (por defecto, el directorio de la cuenta en passwd, `$HOME`), o con `~`/`~/…` (ese mismo directorio). Se fija al lanzar la transferencia: un `ssh_set_cwd` posterior no la cambia.

## Patrones

| Necesitas… | Haz… |
|---|---|
| Desplegar un binario o un comprimido | `ssh_upload_file` a una ruta nueva (sin `overwrite`); después `ssh_exec` para descomprimir, mover o reiniciar el servicio |
| Sustituir un archivo de root (configuración, binario de `/usr/local/bin`) | `ssh_exec` con `sudo -v` (la contraseña con `ssh_input` y `secreto=true`), después `ssh_upload_file` con `overwrite=true` y `sudo=true`: conserva propietario, grupo y modo del original |
| Analizar en local un log o un volcado grande | `ssh_download_file`, y luego tus herramientas locales sobre la ruta que devuelve (nunca `ssh_read_file` entero) |
| Un archivo de texto pequeño que vas a escribir tú | `ssh_write_file` (no hace falta pasar por la bandeja) |

## Asíncronas: el id

Las dos responden como `ssh_exec`: dos bloques, control y resultado. Si no terminan en `esperarSegundos` (por defecto 20), el estado es `Ejecutando` y la transferencia sigue en segundo plano:

- espera el final con `ssh_output` (su `id`, `esperarSegundos` hasta 120); el bloque de resultado trae rutas, bytes, sha256, vía, si se reanudó y qué se verificó;
- `ssh_status` lista cada transferencia en `transferencias`: bytes hechos y totales, porcentaje, velocidad media y reciente, segundos restantes, fase y, al terminar, `verificacion` y `resultado`;
- `ssh_cancel` la corta y **borra** lo transferido (cancelar es abandonar; en el servidor, no si la conexión ya cayó o va ya a un destino de solo lectura; en la bandeja, no un temporal que tenga abierto otra bajada: el error dice qué queda).
- `ssh_cancel` no deshace lo que ya se colocó. Si llega en ese momento, una bajada acaba en `Completado` y una subida puede salir `Cancelado` con el archivo nuevo ya en su sitio. Con `overwrite=true`, el anterior ya no está: si te importa, baja con otro `nombreLocal`. En una subida, la respuesta dice si el archivo se modificó, si no o si no se sabe; si no se sabe, compruébalo con `ssh_stat` (tamaño y fecha).

Lanza en paralelo varias transferencias a archivos distintos; dos a la vez hacia el mismo archivo (la misma ruta remota en la misma sesión al subir, la misma ruta local al bajar) no se admiten (la segunda falla citando el id de la primera).

## Cortes y reanudación

Si se corta (conexión, `timeoutSegundos`, `ssh_disconnect`, cierre de native_ssh), lo transferido se conserva, salvo en una subida cuyo archivo ya se colocó (si el error dice «Si el archivo no llegó a colocarse…», no se sabe: compruébalo con `ssh_stat` antes de repetir): en el servidor (`/var/tmp/native_ssh-<usuario>/subidas`, que `ssh_status` lista en `temporalesSubida` mientras siga abierta la sesión en que se subió) o en la bandeja (`recv.parcial/.<nombre>.ns_parcial`, o con el sha256 del nombre si así no cabe, junto a la ruta del destino en `recv`). **Repite la llamada con la ruta absoluta que da el error** (una relativa, tras `ssh_disconnect` o `ssh_set_cwd`, sería otro archivo, con otro temporal): compara el sha256 de cada trozo y envía solo los que faltan o cambiaron; al final comprueba siempre el sha256 del archivo entero. Con `overwrite=true`, un archivo anterior con el mismo nombre en `recv` también sirve de base. No hay transferencia por diferencias más fina que el trozo. Una subida solo se reanuda con el destino en la misma sesión (mismo usuario, servidor, puerto y claves): si el destino lleva ya a otra, el temporal se queda en la anterior y la llamada empieza de cero (el error lo dice). La petición cortada ya terminó: `ssh_cancel` no la alcanza; lo que no reanudes lo quita la limpieza de 24 h.

## Verificación

- La respuesta dice qué se comprobó. Si dice «NO se verificó con sha256» (servidor sin `sha256sum` ni busybox), el archivo llegó pero no está verificado: díselo al usuario si importa, y no lo des por verificado.
- Si el servidor no tiene sftp, la respuesta dice «vía exec»: es normal (Dropbear, busybox mínimos); funciona igual.

## Rechazos

- **Destino de solo lectura:** `ssh_upload_file` se rechaza sin enviar nada; no busques otra vía. `ssh_download_file` sí funciona.
- **Sin permiso de lectura en el servidor:** `ssh_download_file` no usa sudo. Pídele al usuario cómo quiere hacerlo; no copies el archivo con sudo a un sitio legible por tu cuenta.
- **Servidor con una sola sesión por conexión** (`MaxSessions 1`; tras el primer rechazo, `ssh_status` lo dice en la sesión): con el shell de `ssh_exec` abierto, la transferencia se rechaza sin tocar el destino y reintentar no sirve. Pasos: `ssh_reset_shell`; la transferencia; después, `ssh_exec`. Si hay comandos esperando en la cola del shell, el primero lo volvería a abrir: usa `vaciarCola=true`, que los quita sin ejecutarlos. Cada subida vuelve a abrir el shell al colocar el archivo: para la siguiente, otra vez `ssh_reset_shell`. **`ssh_reset_shell` cierra el shell: se pierde el estado actual del shell (sus variables, funciones y alias), lo que corre en él y las salidas de `guardarSalida`; la conexión y el directorio de `ssh_set_cwd` se conservan**.
- **Tamaño máximo** (`NATIVE_SSH_MAX_BYTES_TRANSFERENCIA`, 512 MiB por defecto): lo fija el usuario; no trocees el archivo para esquivarlo sin preguntarle.

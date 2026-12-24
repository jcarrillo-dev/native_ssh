# Escribir y editar archivos: atributos, escritura en el sitio, copia de seguridad, candado e interrupciones

## Elegir la herramienta

- Cambiar parte de un archivo: `ssh_replace_file_content`. Varias partes del mismo archivo: UNA llamada con `ediciones` (en orden, cada una sobre el resultado de la anterior, todas o ninguna). NUNCA varias llamadas seguidas recalculando números de línea.
- Archivo nuevo o reescrito entero: `ssh_write_file` (`overwrite=true` para sustituir uno que existe; `append=true` para anexar).
- NUNCA `sed -i`, `perl -i`, `echo >`, `printf >`, `tee` ni heredocs por `ssh_exec` para escribir o editar (únicas excepciones: las vías por `ssh_exec` del tema `edicion-grande`, para un archivo mayor que el límite, binario o con otra codificación, o un `\r` que quitar a propósito).

## Antes de editar

- Lee el trozo que vas a cambiar con `ssh_read_file` y copia `targetContent` EXACTO (espacios, tabuladores e indentación incluidos). No hace falta `ssh_stat` antes: `ssh_read_file` ya acota y dice si no existe.
- Si `targetContent` puede aparecer más de una vez, añade contexto (las líneas de alrededor) hasta que sea único, o acota con `lineaInicio`/`lineaFin`. `allowMultiple=true` SOLO si de verdad quieres cambiarlas todas.
- Si el error dice que el archivo cambió desde su lectura, vuelve a leer y repite: otro proceso lo tocó.
- Si dice que hay otra escritura en curso (candado), espera a que termine y reintenta; NO busques otra vía para escribir. Si pasan minutos y sigue, díselo al usuario: puede ser un proceso de native_ssh atascado en el servidor.

## Cómo viaja el contenido de ssh_write_file

Hasta 320 KiB (tal como llega en el mensaje), el contenido viaja en Base64 por el shell persistente (inmune a problemas de escaping de bash). Por encima, y hasta 64 MiB por mensaje, native_ssh lo guarda en un archivo temporal local que se borra al terminar y lo sube antes por un canal aparte (exec o sftp, como `ssh_upload_file`); si el servidor no admite otro canal (por ejemplo, MaxSessions 1 o todos ocupados), lo sube por ese mismo shell, por trozos. En todos los casos el archivo se coloca por el shell con el mismo script, las mismas garantías y el mismo resultado; una subida que falla da su propio error, sin tocar el archivo. Si la bandeja local no se puede usar, un contenido de más de 1 MiB se rechaza sin escribir nada (el error dice la causa).

Antes de colocar el archivo o de anexar, el script comprueba que lo que le llegó tiene el tamaño y el sha256 enviados (sin sha256sum, el cksum; sin ninguno, solo el tamaño, y la respuesta lo dice); si no, falla sin tocar el archivo. Si el destino (resuelto) existe y no es un archivo regular (FIFO, socket o dispositivo), falla sin tocarlo, también con append.

## Sobrescribir: atributos copiados y comprobados

Con `overwrite=true` (y en cada escritura de `ssh_replace_file_content`): si la ruta es un enlace simbólico escribe en su destino y conserva el enlace; escribe un temporal en el mismo directorio, le copia todos los atributos del original (modo con los bits setuid y setgid, ACL, propietario, grupo, atributos extendidos y contexto SELinux, con cp de GNU coreutils; la fecha de modificación es la de la escritura) y, si comprueba que coinciden (stat; ACL y atributos extendidos, security.capability incluida, con getfattr; sin getfattr, las ACL con getfacl y ls, y de los demás atributos extendidos responde cp), lo renombra encima (atómico; si entretanto el destino se ha convertido en un directorio, falla sin meter nada dentro).

Sobrescribe también los archivos de solo lectura propios (p. ej. 0444), y con `sudo=true` los de cualquier usuario, conservando su modo: la protección de solo lectura no impide la escritura, salvo si hay que escribir en el sitio (abajo): entonces, sin sudo, falla sin tocarlo.

## Escritura en el sitio (isAtomica=false)

Si no puede copiar o comprobar todos los atributos (p. ej. archivo de otro usuario sin sudo, cp que no es de GNU coreutils, contexto SELinux que no se puede asignar), el archivo tiene enlaces duros o su directorio no tiene permiso de escritura (el temporal va entonces a /tmp: el TMPDIR del shell no llega al script), lo sobrescribe en el sitio (NO atómico). Conserva inodo, enlaces duros, propietario, grupo, ACL, atributos extendidos y contexto SELinux. Al escribir, el núcleo quita las capacidades (security.capability) y, salvo si escribe root (`sudo=true`), los bits setuid y setgid: se le devuelven y se comprueban, las capacidades solo con `sudo=true` y setfattr o setcap; lo que no se pueda devolver o comprobar lo dice la respuesta, con el valor original de las capacidades. Sin getfattr ni getcap en el servidor no se puede saber si el archivo tenía capacidades y la respuesta lo avisa. Lo indica en la respuesta con `isAtomica=false`, igual que con un archivo nuevo que se creó copiando el contenido porque ahí no se pueden crear enlaces duros (si eso se interrumpe, puede quedar a medias).

## Copia de seguridad

Antes de escribir en el sitio hace una copia de seguridad del original (en su directorio o en /tmp; sin ella no escribe): si la escritura falla o se interrumpe, restaura el original. La copia solo se borra cuando el archivo ha quedado escrito por completo o restaurado, y si no se puede restaurar se conservan la copia y el contenido nuevo y el error da sus rutas.

`append=true` anexa al final con `>>` (no atómico).

## Candado

Mientras una escritura, un anexado o un reemplazo siguen en marcha sobre un archivo (también la restauración tras una interrupción), tienen tomado su candado (flock sobre el archivo, con flock, python3 o perl del servidor; sin ellos, con un flock sin -E como el de busybox si antes se comprueba que funciona) y las escrituras, anexados y reemplazos nuevos sobre él fallan al momento sin tocarlo: reintenta cuando termine (también fallan si otro programa tiene un flock sobre el archivo).

- El candado se toma también si el archivo tiene permiso de escritura pero no de lectura (se abre para anexar, sin truncarlo).
- Sin ninguna de esas herramientas, o si el archivo no se puede abrir ni para leer ni para anexar, se escribe sin exclusión y la respuesta lo avisa.
- Si no se puede comprobar que el candado quedó sobre el archivo que está en la ruta (sin /proc en el servidor ni stat de GNU coreutils, python3 o perl, o si no se puede consultar la ruta), también lo avisa.

## Interrupciones

Si la lectura (en `ssh_replace_file_content`) o la escritura no terminan (tiempo agotado, cancelación, `ssh_disconnect` o conexión perdida) o el script muere a mitad (p. ej. por SIGKILL), el error dice qué pasó con el archivo (no se llegó a modificar, se restauró, ya tiene el contenido nuevo o puede haber quedado a medias, con las rutas de la copia del original y del contenido nuevo; si no lo sabe, da lo último que anunció el script, si llegó a leerlo, y pide comprobarlo) y lo que el script llegó a escribir, con el id de la petición (sale en `ssh_status`; `ssh_output` no da la salida de una petición interna: la da este error). Interrumpida la escritura en el sitio, el script restaura el original por su cuenta aunque ya no pueda confirmarlo (salvo si un fallo de bash lo deja atascado: la copia sigue entonces en la ruta que da el error).

Léelo antes de reintentar y no borres esas copias sin decírselo al usuario.

## Detalles de ssh_replace_file_content

- Los saltos `\r\n` y `\n` de `targetContent` y `replacementContent` se adaptan a los del archivo (CRLF si todos sus saltos lo son, LF si ninguno). Si el archivo mezcla los dos, sin `saltos` se edita cuando ningún texto lleva salto de línea (cambios dentro de las líneas: se conserva el salto de cada una) y, si alguno lo lleva, da error sin escribir; con `saltos` (`crlf` o `lf`) se convierte entero a ese salto en la misma escritura (tema `edicion-grande`). Cualquier otro carácter, incluidos FF, NEL, LS, PS y un `\r` suelto, se busca y se escribe tal cual, salvo un `\r` (de tus textos o del archivo junto a la coincidencia) que forme o deshaga un salto en el resultado: un CRLF con salto LF, un LF con salto CRLF (p. ej. un `targetContent` terminado en el `\r` de un CRLF) o, en un archivo mixto editado sin `saltos`, cualquier línea que cambie de salto. Entonces da error sin escribir, con esas líneas; ese resultado solo se escribe con `ssh_write_file` y el archivo entero.
- El salto con que acaba la última línea cuenta como los demás: cambiar todos los `\n` de un archivo se lleva también el del final. Para unir sus líneas y conservarlo, da `lineaInicio` y `lineaFin` (de la primera a la última): en un rango de varias líneas, un `targetContent` que es un único salto son solo los que separan esas líneas; en el de una sola línea, es el del final.
- Justo antes de escribir comprueba que el archivo sigue siendo el que leyó (sha256sum o, si no lo hay, cksum): si otro proceso lo cambió o lo borró entretanto, no escribe y devuelve un error (vuelve a intentarlo).
- Si el destino no es un archivo regular (FIFO, socket o dispositivo), falla sin leerlo ni tocarlo.
- Con `ediciones`, cada una se busca en todo el archivo tal como lo dejaron las anteriores (no en el original); si una no se encuentra o aparece varias veces sin su `allowMultiple=true`, no se escribe nada y el error dice cuál; la escritura es una sola, con las mismas garantías.

## Archivos del sistema y sudo

- Archivos de root: `sudo=true` en la propia herramienta (no `sudo tee` por `ssh_exec`). Haz SIEMPRE antes `ssh_exec` con `sudo -v` (si pide contraseña, `ssh_input` con `secreto=true`): la escritura no te enseña la pregunta de la contraseña y, si sudo la pide, se queda esperando hasta su plazo y falla.
- Tras editar una configuración, valídala con la herramienta del servicio antes de recargar (`nginx -t`, `sshd -t`, `systemd-analyze verify`, `visudo -c -f`), y solo entonces `systemctl reload`/`restart`.
- Si la respuesta dice `isAtomica: false` o trae un aviso «ATENCIÓN» (permisos especiales o capacidades que no se pudieron devolver, o que has cambiado los saltos de línea del archivo que sobrescribiste), díselo al usuario.

## No escribas para leer

- Para ver una salida larga no la redirijas a un archivo tuyo: `guardarSalida=true` ya lo hace, con limpieza automática.
- Archivos temporales propios: en `/tmp`, con nombre único, y bórralos al terminar (y dile al usuario cuáles quedan si no puedes).

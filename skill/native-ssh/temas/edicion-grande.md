# Editar un archivo mayor que el límite de ssh_replace_file_content, con saltos CRLF y LF mezclados, binario o con otra codificación

`ssh_replace_file_content` solo edita texto UTF-8 válido de hasta su límite fijo (lo da su descripción; no es configurable), y un archivo que mezcla saltos CRLF y LF sin su parámetro `saltos` solo si ningún texto lleva salto de línea. Para lo demás, solo las vías de abajo, en su orden, y NUNCA con `echo >`, `tee` ni heredocs.

## Archivo mayor que el límite fijo

Solo estas vías, en este orden, y ninguna más:

1. Si el cambio es localizado (unas líneas, un valor): edítalo con herramientas del servidor por `ssh_exec`, como `sed -i`. Saldrá un aviso que sugiere `ssh_replace_file_content`: para un archivo mayor que su límite, ignóralo.
2. Si no, y puedes emitir el archivo entero en una sola llamada: reescríbelo con UNA `ssh_write_file` con `overwrite=true` (admite hasta 64 MiB por mensaje; atómica salvo cuando hay que escribir en el sitio: enlaces duros, atributos que no se pueden copiar o directorio sin permiso de escritura).
3. Solo si no puedes emitirlo entero: escríbelo por partes con `ssh_write_file`, la primera con `overwrite=true` y las demás con `append=true`. NO es atómico: un fallo a mitad deja el archivo a medias.
4. Si tienes herramientas locales, editarlo en local: `ssh_download_file`, editar con tus herramientas y `ssh_upload_file` con `overwrite=true` (tema `transferencia`).

## Archivo que mezcla saltos CRLF y LF

Un cambio dentro de las líneas (una palabra, un valor) se hace con `ssh_replace_file_content` sin `saltos`, con textos sin saltos de línea: si ningún `targetContent` ni `replacementContent` (tampoco los de `ediciones`) lleva `\n`, edita el archivo y conserva el salto de cada línea byte a byte; la respuesta dice «salto de línea: sin cambios (…)». Varios cambios en líneas distintas, con `ediciones`. NO lo reescribas ni uses `sed -i` para eso.

Si algún texto lleva salto (el cambio añade, quita o junta líneas), da error sin escribir, con cuántos saltos hay de cada tipo y en qué líneas. Si un `\r` de tus textos (o del archivo, junto a la coincidencia) cambiaría el salto de una línea, también da error sin escribir, con esas líneas. Para un cambio que toca saltos, dos vías:

1. Si puede quedar entero con un solo salto: repite la llamada con `saltos='crlf'` o `saltos='lf'`, que convierte todo el archivo a ese salto (un `\r` suelto no se toca) y aplica el reemplazo en la misma escritura. Cambia los saltos de todo el archivo: díselo al usuario antes. Con `saltos='lf'`, si alguna línea termina en un `\r` de contenido justo antes de su CRLF (`\r\r\n`), da error sin escribir con esas líneas: para conservar ese `\r`, la vía 2; para quitarlo a propósito, herramientas del servidor por `ssh_exec` (díselo al usuario antes).
2. Si debe conservar los dos saltos: reescríbelo entero con `ssh_write_file`, con el salto que deba llevar cada línea: `ssh_read_file` conserva los `\r`, así que léelo, copia cada salto tal cual (las líneas CRLF que da el error, con `\r\n`) y comprueba después con `ssh_read_file` que quedaron igual.

## Archivo binario o con otra codificación

`ssh_replace_file_content` tampoco lo edita y `ssh_write_file` solo escribe texto UTF-8 (no sirve para datos binarios). Edítalo con herramientas del servidor por `ssh_exec` si el cambio es localizado, o en local como en la vía 4 de arriba.

# Esperar a una condición: until/while con timeout, por qué no un sleep fijo, ssh_output y receta del log que crece

Esperar a una condición: con un bucle que la compruebe, 'until <condición>; do sleep 2; done' para esperar a que algo empiece a cumplirse y 'while <condición>; do sleep 2; done' para esperar a que algo deje de estar activo, los dos dentro de timeout <s> bash -c '…'; el sleep dentro del bucle es correcto, NUNCA un sleep fijo seguido de una comprobación (tampoco una pausa corta). Una orden ya lanzada que sigue en ejecución se espera con ssh_output.

## Detalle

- La regla, la misma que las `instructions`: el `sleep` DENTRO del bucle `until`/`while` que comprueba la condición es correcto; un `sleep` fijo seguido de una comprobación NUNCA (`sleep 60; systemctl status app`, y tampoco una pausa corta como `sleep 2 && systemctl status app`): o esperas de más o compruebas antes de tiempo. El aviso del detector solo sale a partir de 10 s, pero la regla vale para cualquier duración.
- Para esperar a que algo **empiece** a cumplirse (un puerto que escucha, un archivo que aparece, un servicio activo, una línea en un log): `timeout 120 bash -c 'until ss -ltn | grep -q ":8080 "; do sleep 2; done'`, o `timeout 60 bash -c 'until grep -q "listo" logs/app.log; do sleep 2; done'` (el `grep -q` sobre el archivo en la condición es correcto: es la comprobación, no una búsqueda).
- Para esperar a que un log reciba líneas nuevas tras reiniciar un servicio: `s=$(wc -c < app.log); sudo systemctl restart app && timeout 30 bash -c "until [ \$(wc -c < app.log) -gt $s ]; do sleep 1; done"` y después confirma con `ssh_read_file` (`lineaInicio` negativo).
- Para esperar a que algo **deje** de estar activo (un proceso, un archivo de bloqueo): `timeout 120 bash -c 'while pgrep -x apt >/dev/null; do sleep 2; done'`.
- El `bash -c` nuevo NO ve las variables del shell que no exportaste: pásalas exportadas o escribe el valor dentro de las comillas.
- Para un comando YA lanzado que sigue en `Ejecutando`, espera con `ssh_output` (con su `esperarSegundos`), no con otro `ssh_exec` con `sleep`.
- Un comando largo (compilación, despliegue) lánzalo con `timeoutSegundos` holgado (por encima de lo que esperas que tarde, dentro del rango de su descripción) y `esperarSegundos` corto (p. ej. 10–20); mientras sigue, puedes LEER con las herramientas de lectura (no esperan a la cola), pero NO escribir ni lanzar otro `ssh_exec` en ese destino: esperarían detrás.
- Seguir un log en vivo (`tail -f`, `journalctl -f`) SOLO con plazo corto (`timeout 20 tail -f app.log`); para revisar el log de un servicio, `ssh_logs` (con `guardarLocal=true` si es grande), y el de un archivo, `ssh_read_file` con `lineaInicio` negativo.

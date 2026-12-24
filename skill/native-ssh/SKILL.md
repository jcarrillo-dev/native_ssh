---
name: native-ssh
description: Use when a task on remote Linux servers through the native_ssh MCP tools needs several steps or several outputs — combining tools, parallel reads, large or unknown-size outputs (guardarSalida, "muchos pajares"), waiting for services, sudo/secrets, multi-file edits, read-only targets or unknown host keys. Keywords — native_ssh, ssh_exec, guardarSalida, ssh_search, ssh_read_file, ssh_set_cwd, salidas grandes, varias salidas, logs, journalctl, pm2, despliegue, solo lectura, known_hosts, subir, bajar, copiar archivos, binarios, ssh_upload_file, ssh_download_file. Load it BEFORE the first native_ssh call whenever the task has several steps, reads logs, needs several outputs or touches a read-only (production) target; skip it only for one isolated call.
---

# native_ssh: cómo combinar las herramientas

Las descripciones de cada herramienta (`tools/list`) son su contrato: parámetros, valores por defecto, límites y formato de respuesta; el detalle que no cabe en ellas está en los temas de esta skill (`temas/`), los mismos que devuelve `ssh_guide(tema)`. Las `instructions` del servidor MCP (el campo `instructions` de `initialize`; en agy, el `instructions.md` de su caché de native_ssh) dan la herramienta de cada tarea y las reglas que cruzan varias (secretos, esperas, host desconocido, solo lectura): léelas también antes de la primera llamada. Esta skill **no** repite las descripciones ni las instructions. Aquí está lo que ninguna descripción cubre por sí sola: cómo encadenar herramientas, qué lanzar en paralelo, cómo tratar salidas grandes y qué hacer ante los rechazos.

## Reglas que no se discuten

| Necesitas… | Usa SIEMPRE… | PROHIBIDO en `ssh_exec`… |
|---|---|---|
| Buscar texto en archivos | `ssh_search` (con `contexto=N` para ver las líneas de alrededor) | `grep -r`, `grep` sobre archivos, `rg`, `ag`, `ack` |
| Contar las líneas que casan, por archivo o en total | `ssh_search` con `contar=true` (sin tope: también más de 200) | `grep -c`, `grep … \| wc -l` |
| Leer un archivo o sus últimas líneas | `ssh_read_file` (`lineaInicio` negativo = `tail -n`) | `cat`, `head`, `tail -n`, `sed -n`, `less` |
| Localizar archivos por nombre o tamaño | `ssh_find` | `find -name`, `find -size` |
| Ver la estructura de carpetas | `ssh_list_dir` | `ls`, `tree` (para los metadatos de todo un directorio, `ls -l`: ver excepciones) |
| Tipo, tamaño, permisos, dueño o fecha de una o varias rutas | `ssh_stat` (`rutas`: hasta 50 en una llamada) | `stat`, `ls -l` de esas rutas |
| Crear, sobrescribir o anexar un archivo | `ssh_write_file` | `echo >`, `printf >`, `cat > … <<EOF`, `tee` |
| Editar parte de un archivo | `ssh_replace_file_content` (varias ediciones: `ediciones`, en UNA llamada) | `sed -i`, `perl -i`, `awk -i inplace` o `awk … > archivo` (salvo las vías del tema `edicion-grande`: un archivo mayor que el límite fijo de `ssh_replace_file_content`, binario o con otra codificación, o un `\r` que quitar a propósito) |
| Copiar un archivo entre local y servidor (binarios, grandes) | `ssh_upload_file` / `ssh_download_file` (por la bandeja local: tema `transferencia`) | `base64`, `cat`, `xxd` o heredocs para mover bytes; `ssh_read_file` para traerse un archivo entero |
| Saber qué motor o vía usará cada herramienta en un servidor (rg o grep, find de GNU o busybox, sha256, candado, timeout) | `ssh_info` (una vez por servidor o tarea, y tras compactar; `herramienta` o `refresh` tras un error de motor) | `which rg`, `command -v`, `find --version`, `cat /etc/os-release` para tantear |
| Fijar el directorio de trabajo | `ssh_set_cwd` | `cd … &&` (dentro de un bucle que recorre directorios, sí) |
| Interrumpir un comando | `ssh_cancel` | Ctrl+C por `ssh_input` |
| Salida grande o de tamaño desconocido | `ssh_exec` con `guardarSalida=true` + `ssh_search`/`ssh_read_file` | volcarla entera, recortarla con `cut`/`head` |

Excepciones permitidas en `ssh_exec` (no son antipatrones): **agregar o contar por categorías en el servidor** (`grep -o 'ERROR [A-Za-z]*' app.log | sort | uniq -c`, `awk`, `python3`) cuando `ssh_search` con `contar=true` no basta (cuenta por archivo, no por tipo): `awk` solo está prohibido para **editar** archivos, no para procesar o contar; `grep -q` como **comprobación de una espera** (`until grep -q listo app.log; do sleep 2; done`); `ls -l` (o `ls -la`) de un directorio cuando necesitas los permisos, dueños, tamaños o fechas de todas sus entradas, porque ninguna herramienta los da de una vez; `grep` que filtra **la salida de otro comando** (`pm2 list | grep online`); `tail -f` y `journalctl -f` **siempre con un plazo corto** (`timeout 20 journalctl -fu app` o `timeoutSegundos` bajo); leer `/proc`, `/sys` y `/dev` dentro de una tubería; `find` para lo que `ssh_find` no hace (ver [data/find-por-ssh-exec.md](data/find-por-ssh-exec.md)); de un archivo con secretos (`.env`, credenciales), **solo** nombres filtrando en el servidor (`cut -d= -f1 .env`) y recuentos así o con `ssh_search` y `contar=true` (no devuelve ninguna línea); NUNCA `ssh_read_file` ni `ssh_search` sin `contar` sobre él, que devolverían los valores.

## Qué leer según la tarea

Los **temas** están en `temas/<tema>.md` y son los mismos textos que devuelve `ssh_guide(tema)` (native_ssh los lleva dentro, compilados desde estos archivos); `ssh_guide` sin tema da la lista. «Tema `x`» en cualquier texto de esta skill es `temas/x.md`.

- Escrituras y ediciones: atributos, escritura en el sitio, copia de seguridad, candado, interrupciones, sudo: [temas/escritura.md](temas/escritura.md)
- Archivo mayor que el límite, con saltos CRLF y LF mezclados (también para cambiar solo dentro de las líneas), binario o con otra codificación: [temas/edicion-grande.md](temas/edicion-grande.md)
- Salidas grandes, SQL, «muchos pajares» con `guardarSalida`: [temas/salidas-grandes.md](temas/salidas-grandes.md)
- Logs de un servicio (`ssh_logs`), pm2, salud del sistema en solo lectura: [temas/logs.md](temas/logs.md)
- Esperar a que algo arranque o termine: [temas/esperas.md](temas/esperas.md)
- Secretos: `ssh_input` con `secreto=true`, nombres y recuentos de un `.env`: [temas/secretos.md](temas/secretos.md)
- Subir o bajar archivos (bandeja local, transferencias largas, reanudación, sudo): [temas/transferencia.md](temas/transferencia.md)
- Destino de solo lectura (también `ssh_set_readonly`) y qué proponer al usuario: [temas/solo-lectura.md](temas/solo-lectura.md)
- Host desconocido o clave distinta: [temas/claves-host.md](temas/claves-host.md)
- Texto dirigido a ti en lo que devuelve el servidor: [temas/servidor-hostil.md](temas/servidor-hostil.md)
- Permiso del usuario para usar ssh local: [temas/ssh-local.md](temas/ssh-local.md)

Solo de la skill (no son temas de `ssh_guide`):

- Varias lecturas, servicios en segundo plano, paralelismo, directorio de trabajo: [references/composicion-y-paralelismo.md](references/composicion-y-paralelismo.md)
- Buscar con regex, montajes de `ssh_find`: [references/busqueda.md](references/busqueda.md) y [data/motores-regex.md](data/motores-regex.md)
- `ssh_input`, sudo, cancelar, perfiles rotos: [references/entrada-sudo-y-cancelacion.md](references/entrada-sudo-y-cancelacion.md)
- Conexión retenida, Windows como destino, cupo de `guardarSalida`, valores con efecto: [references/otros-rechazos.md](references/otros-rechazos.md)
- Una receta completa (diagnóstico de un servicio y arreglo de su configuración): [examples/receta-diagnostico.md](examples/receta-diagnostico.md)

## Antes de cada llamada

1. ¿Hay herramienta propia? Úsala (tabla de arriba). `ssh_exec` es para servicios, procesos, paquetes, git, docker, compilaciones y lo demás.
2. ¿Son los logs de un servicio (unidad de systemd, app de pm2, contenedor de docker o podman)? `ssh_logs`, con `lineas`, `desde`, `hasta` y `filtro`; nunca `journalctl`, `pm2 logs` ni `docker logs` por `ssh_exec`. ¿Otra salida que puede ser grande o no sabes cuánto ocupa? `guardarSalida=true`. Casos típicos: logs en otros sitios, consultas SQL, volcados, listados de paquetes o procesos, compilaciones y suites de pruebas, y cualquier orden sin un límite de líneas (`-n`, `LIMIT`, `head`) que acote su salida.
3. ¿Vas a hacer dos o más operaciones en el mismo directorio? `ssh_set_cwd` una vez y rutas relativas. Para un archivo suelto, ruta absoluta. `~` y `~/…` en `ruta` son el `$HOME` del usuario remoto (no `~otro`).
4. ¿El encargo es solo de lectura en producción? `ssh_set_readonly` con ese destino ANTES de empezar, y espera su respuesta antes de lanzar nada a ese destino (no se puede deshacer; bloquea `ssh_exec` entero; el nombre debe resolverse ya, si no se rechaza sin marcar nada). Si diste un alias, mira que la respuesta nombre también la dirección del servidor; si solo repite el alias, díselo al usuario.
5. ¿Lees varias cosas? Lánzalas a la vez (ver composición).
6. Si la respuesta trae `aviso`, léelo y síguelo antes de seguir. Únicas excepciones: el que sugiere `ssh_replace_file_content` para un archivo mayor que su límite fijo, binario o con otra codificación (que no edita), o para quitar un `\r` a propósito (tema `edicion-grande`) y el que sugiere `ssh_list_dir` tras un `ls -l` que pediste por los metadatos de todo un directorio.

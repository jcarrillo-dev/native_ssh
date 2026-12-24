# Salidas grandes: guardarSalida, lectura por tramos, ssh_output, «muchos pajares» y guardarLocal de ssh_logs

## Cuándo `guardarSalida=true`

- **Si no sabes cuánto va a salir, o puede pasar de unas pantallas: `guardarSalida=true`.** Logs que no son de un servicio, consultas SQL (`psql`, `mysql`), volcados, listados de paquetes o de procesos, compilaciones verbosas. Los logs de un servicio (de systemd, pm2, docker o podman) NO van por aquí: `ssh_logs`, con `guardarLocal=true` si son grandes (abajo).
- No es por ahorrar contexto: la salida en memoria se corta (si pasa del tope por comando de la descripción de `ssh_exec`, se pierde su principio) y llega mezclada; en el archivo no se pierde nada y se puede releer y buscar las veces que haga falta.
- NUNCA recortes una tabla ancha con `cut` ni la salida con `head` para que quepa: guárdala y léela por tramos con `ssh_read_file` (`lineaInicio`/`lineaFin`).
- NO uses `guardarSalida` con comandos interactivos: lo que pregunte el comando va al archivo y no lo verás.
- Con `guardarSalida=false` y `hasMasSalida=true`, pagina con `ssh_output` desde `siguienteByte`. Si `hasSalidaDescartada=true`, ya perdiste el principio: repite con `guardarSalida=true`.

## Después de guardar

1. Lee el control: `archivo`, `lineas` y `bytes`. La vista previa son solo las 5 primeras líneas, detrás de su rótulo `[vista previa: 5 primeras líneas de N; …]` (ninguna si a ese mismo comando le enviaste por `ssh_input` un secreto de menos de 4 bytes; los más largos salen tapados): NO es la salida entera salvo que el rótulo lo diga. Si la respuesta llega en `Ejecutando` o `Encolado`, aún no hay `lineas` ni `bytes` (y en `Encolado`, tampoco `archivo`): espera con `ssh_output` y su `id`, que los da al terminar.
2. Busca lo que te interesa con `ssh_search` (`ruta` = `archivo`) y lee alrededor con `ssh_read_file` (`lineaInicio`/`lineaFin` en torno a la línea hallada) o el final con `lineaInicio` negativo.
3. NUNCA vuelques el archivo entero con `cat` ni lo leas entero de una vez si es largo.

## «Muchos pajares»: varias salidas, una búsqueda

Para buscar lo mismo en varias salidas (los logs de varios servicios, varias consultas):

1. Lanza cada comando con `guardarSalida=true` y **anota `id → comando`** (el nombre del `.out` es el `id` de la petición): native_ssh también lo recuerda, pero no si se reinicia o si la salida es de otra conversación. Van en cola por el mismo shell: si una respuesta llega sin `archivo`, espera con `ssh_output` antes de buscar.
2. Un solo `ssh_search` con `ruta` = el **directorio del shell** (el directorio de `archivo`, `/tmp/native_ssh-<usuario>/<id del shell>/`) busca en todas a la vez. Cada coincidencia lleva el `.out`, y delante de la línea del motor la respuesta da el comando de cada `.out` que native_ssh recuerda (`<id>.out: "comando"`, recortado a 120 caracteres). Los que lista como «native_ssh no recuerda el comando de …» NO tienen comando conocido: cásalos con tu nota y, sin nota, di que no sabes de qué comando salen; NUNCA lo adivines por su contenido.
3. Lee alrededor de cada coincidencia con `ssh_read_file` (`lineaInicio` = la línea hallada menos 20, nunca menor que 1; un valor negativo significa «las últimas N líneas» y no admite `lineaFin`).
4. NO llames a `ssh_reset_shell` ni a `ssh_disconnect` hasta terminar: borran los `.out`.

Avisos:

- NUNCA busques en el directorio base `/tmp/native_ssh-<usuario>/`: tiene también los shells de otras sesiones del mismo usuario (otras conversaciones, restos de menos de 24 h) y mezclarías contextos.
- Si el shell se recreó entre medias (plazo agotado, `ssh_cancel`, caída: el aviso «Shell remoto recreado…»), las salidas anteriores siguen en el directorio del shell VIEJO y las nuevas van a otro: busca en cada directorio o archivo por archivo.
- `ssh_search` devuelve como mucho `maxResultados` coincidencias **en total**: si un `.out` ruidoso se las come, pon `maxPorArchivo` (p. ej. 10) para que salgan de todos; si sale `[Límite alcanzado: …]`, afina el patrón. Para saber cuántas hay en cada `.out`, `contar=true`.
- De un `.out` con algún byte NUL (salida binaria) pueden faltar las líneas de detrás del NUL, o todas; si casa y puede faltarle alguna, la respuesta lo nombra (`[1 archivo casa con el patrón y pueden faltarle líneas: …/<id>.out. …]`), con su comando en la lista de salidas guardadas: léelo con `ssh_read_file`.

## Cupo y solo lectura

- Hay un cupo de salidas guardadas por shell (lo da la descripción de `guardarSalida`); por encima, el comando no se ejecuta y la respuesta dice cómo liberar sitio.
- En un destino de solo lectura no hay `guardarSalida` (`ssh_exec` se rechaza entero): los logs de un servicio, con `ssh_logs`; lo demás, con las herramientas de lectura (tema `solo-lectura`).

## Logs de un servicio grandes

Los logs de un servicio (unidad de systemd, app de pm2, contenedor de docker o podman) no van por `guardarSalida`: `ssh_logs` con `desde` y `filtro` o, si tienes herramientas locales, `guardarLocal=true`. Con `guardarLocal=true` va a un archivo LOCAL todo lo que caiga en `desde`, `hasta` y `filtro` (sin ellos, las últimas 100000 líneas, en systemd entradas del journal, y si había más lo dice) de la máquina donde corre native_ssh, no del servidor: NUNCA pases esa ruta a `ssh_read_file` ni a `ssh_search`; léela con las herramientas locales de tu cliente. Detalle en el tema `logs`.

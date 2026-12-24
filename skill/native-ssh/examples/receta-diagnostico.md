# Receta: diagnosticar un servicio caído y arreglar su configuración

Tarea: «la API de `app@prod` no responde; mira qué pasa y arréglalo». Todas las llamadas llevan `destino="app@prod"`.

1. **Estado y logs de la unidad:** `ssh_logs(destino="app@prod", fuente="systemd", nombre="api", desde="1h", lineas=200)`. La cabecera trae el estado (`ActiveState`, `SubState`, `NRestarts`…); si `LoadState` es `not-found`, el nombre está mal (prueba `api.service`).
2. **Buscar el error:** `ssh_logs(destino="app@prod", fuente="systemd", nombre="api", desde="1h", filtro="error")` (texto literal que distingue mayúsculas: repite con `ERROR`, `fail` o `denied` si hace falta). Si el log es grande y tienes herramientas locales, `guardarLocal=true` trae a un archivo LOCAL todo lo que cae en `desde`, `hasta` y `filtro` (sin ellos, las últimas 100000 entradas del journal), que lees con ellas (nunca con `ssh_read_file`).
3. **Leer alrededor** de una hora concreta: `ssh_logs(…, desde="2026-10-29 13:55", hasta="2026-10-29 14:05")`, la ventana exacta (solo con `desde` darías las últimas `lineas` desde esa hora hasta ahora, las más recientes).
4. **Ir al proyecto y leer la configuración** (dos o más operaciones en el mismo directorio):
   - `ssh_set_cwd(destino="app@prod", ruta="/srv/api")`
   - En el mismo turno o después, en paralelo: `ssh_read_file(destino="app@prod", ruta="config/app.yaml")` y `ssh_search(destino="app@prod", patron="port", ruta="config", contexto=2)`. Por stdio, las rutas relativas esperan solas a que `ssh_set_cwd` responda; por HTTP, espera su respuesta antes de lanzarlas.
5. **Corregir varias líneas en una sola llamada:** `ssh_replace_file_content(destino="app@prod", ruta="config/app.yaml", ediciones=[{targetContent: "port: 80\n", replacementContent: "port: 8080\n"}, {targetContent: "debug: true\n", replacementContent: "debug: false\n"}])`.
6. **Validar y reiniciar:** `ssh_exec(destino="app@prod", comando="./bin/api --check-config config/app.yaml && sudo systemctl restart api")` (con `sudo -v` antes si pide contraseña; la contraseña, con `ssh_input` y `secreto=true`).
7. **Esperar a que escuche, sin `sleep` fijo:** `ssh_exec(destino="app@prod", comando="timeout 60 bash -c 'until ss -ltn | grep -q \":8080 \"; do sleep 2; done' && echo escuchando")`.
8. **Comprobar el final del log:** `ssh_logs(destino="app@prod", fuente="systemd", nombre="api", lineas=50)`.

Qué NO hacer en esta receta: `journalctl` o `systemctl status` por `ssh_exec` para leer el log, `cat` del archivo de configuración, `sed -i` para el puerto, `sleep 30; systemctl status api`, `ssh_disconnect` para «limpiar» antes de terminar (borraría las salidas guardadas).

En un destino de solo lectura, los pasos 5, 6 y 7 se rechazan; los de `ssh_logs` y las lecturas, no: pide al usuario solo el cambio. Si el usuario solo pidió mirar, activa `ssh_set_readonly(destino="app@prod")` antes del paso 1 y haz solo los pasos de lectura.

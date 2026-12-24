# Otros rechazos

- **Conexión retenida localmente** (límite de conexiones nuevas frente a `ufw limit`): espera lo que dice el mensaje; NO repitas en bucle. Para no gastar conexiones, no uses `ssh_disconnect` sin necesidad.
- **Windows como destino:** no está soportado y el error lo dice. No lo intentes con otras órdenes ni otros shells: díselo al usuario.
- **Cupo de `guardarSalida` lleno:** si es el de un shell (archivos o bytes), borra las salidas que ya leíste (`rm` de esos `.out` por `ssh_exec`) o usa `ssh_reset_shell` (borra todas); si es el de shells de la sesión con salidas sin borrar, solo lo liberan `ssh_reset_shell` o `ssh_disconnect`. El mensaje dice cuál es.
- **Valores con efecto:** pasa SIEMPRE explícitos los parámetros que cambian algo (`contenido`, `texto`, `ruta`, `overwrite`, `sudo`). Un `null` en `contenido`, `texto` o la `ruta` de `ssh_set_cwd` se rechaza sin hacer nada; para un archivo vacío, `""`; para un Enter a secas, `texto: ""`; para volver a `$HOME`, `ruta: ""`.

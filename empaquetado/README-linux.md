# native_ssh @VERSION@ para Linux x64 (@VARIANTE@)

[English](README-linux_EN.md)

native_ssh es un servidor MCP que da a un cliente MCP @HERRAMIENTAS@ herramientas para trabajar en servidores Linux por SSH: un shell persistente por servidor (`ssh_exec`, con sus variables y el directorio de `ssh_set_cwd` entre comandos), lectura y búsqueda de archivos por canales aparte, sin pasar por el shell, escritura y edición de archivos, copia de archivos entre la máquina local y el servidor, logs de servicios y control de sesiones. Es un único binario nativo, sin dependencias de .NET.

Este README explica cómo instalarlo y configurarlo. Está escrito para que lo siga paso a paso quien configure el cliente MCP, sea una persona o el propio modelo.

## Versión

Este paquete es la **versión @VERSION@**. Para comprobarla, cuando esté instalado (ver «Instalación»):

```bash
~/.local/share/native_ssh/NativeSsh --version
```

Imprime `native_ssh @VERSION@` y termina con código 0, sin arrancar el servidor (es el mismo nombre y versión que da `serverInfo` al cliente MCP).

## Contenido del paquete

| Ruta | Qué es |
|---|---|
| `NativeSsh` | El servidor MCP (binario de Linux x64, @NIVEL@). |
| `skill-native-ssh/` | Skill con las pautas para combinar las herramientas (salidas grandes, paralelismo, rechazos). Ver «Instalar la skill». |
| `README.md` | Este archivo (en inglés, `README_EN.md`). |
| `LICENSE`, `THIRD-PARTY-NOTICES.md` | Licencia de native_ssh (MIT) y avisos de las bibliotecas de terceros que lleva el binario. |

## Qué paquete elegir

Hay tres paquetes de Linux con el mismo programa; solo cambia el juego de instrucciones de la CPU para el que se compiló:

- **`native_ssh-@VERSION@-linux-x64.tar.gz`**: nivel por defecto (x86-64 base). Funciona en cualquier CPU x64 y en cualquier máquina virtual. Es el de reserva.
- **`native_ssh-@VERSION@-linux-x64-v3.tar.gz`**: compilado para x86-64-v3 (AVX2, BMI1, BMI2, FMA, LZCNT, MOVBE, F16C): Intel desde Haswell (2013), AMD desde Excavator y todos los Zen. No arranca en CPU más antiguas ni en máquinas virtuales con una CPU genérica (p. ej. `qemu64`).
- **`native_ssh-@VERSION@-linux-x64-v4.tar.gz`**: compilado para x86-64-v4 (lo de v3 más AVX-512 F, BW, CD, DQ y VL): AMD desde Zen 4 e Intel con AVX-512 (Xeon desde Skylake-SP, Ice Lake, Tiger Lake, Rocket Lake…; no los Core de 12.ª a 14.ª generación, que lo traen desactivado).

La ganancia de v3 y v4 es pequeña: native_ssh pasa casi todo el tiempo esperando a la red. Ante la duda, el de nivel por defecto.

Para saber qué niveles admite la CPU (glibc 2.33 o posterior):

```bash
/lib64/ld-linux-x86-64.so.2 --help | grep -E 'x86-64-v[34]'
```

Si dice `x86-64-v4 (supported, searched)`, vale el `-v4`; si solo `x86-64-v3 (supported, searched)`, el `-v3`. Si ninguno sale como `supported`, usa el de nivel por defecto.

**Si el `-v3` o el `-v4` no arranca:** el proceso termina nada más empezar (código 134, señal SIGABRT) y escribe en su salida de errores:

```
The required instruction sets are not supported by the current CPU.
```

En el cliente MCP se ve solo que el servidor no conecta o se cierra al iniciar. Basta con cambiarlo por el binario de un nivel inferior (el `-v3` o el del paquete `native_ssh-@VERSION@-linux-x64.tar.gz`), con la misma configuración.

### Compilar para tu CPU

Desde el código fuente ([docs/compilacion.md](https://github.com/jcarrillo-dev/native_ssh/blob/v@VERSION@/docs/compilacion.md) del repositorio) se puede compilar para las instrucciones exactas de la CPU de la máquina que compila:

```bash
dotnet publish native_ssh/native_ssh.csproj -c Release -r linux-x64 -p:IlcInstructionSet=native -o artefactos
```

**Ese binario solo sirve en esa CPU o en otra que tenga todas sus instrucciones**; en cualquier otra aborta al arrancar con «The required instruction sets are not supported by the current CPU.». No lo repartas a otras máquinas: para eso están los paquetes normal, `-v3` y `-v4`.

## Requisitos de la máquina donde corre native_ssh

- Linux x86-64 con **glibc 2.34 o posterior** (p. ej. Debian 12, Ubuntu 22.04, Fedora 35, RHEL 9 o más recientes). No sirve en distribuciones con musl (Alpine).
- **OpenSSL** (`libssl.so.3`, o `libssl.so.1.1`): sin él, el proceso se cierra en la primera conexión con `No usable version of libssl was found`. Viene instalado en casi todas las distribuciones; en una imagen mínima, instala `libssl3` (Debian/Ubuntu) u `openssl-libs` (Fedora/RHEL).
- **Opcional, el cliente `ssh` de OpenSSH** (`openssh-client` en Debian y Ubuntu, `openssh-clients` en Fedora y RHEL): si está en el `PATH`, native_ssh resuelve cada destino con `ssh -G`, así que se pueden usar los alias de `~/.ssh/config` (`HostName`, `User`, `Port`, `IdentityFile`). También es lo que guarda la clave de un servidor nuevo (ver «Credenciales y `known_hosts`»). Sin él, el destino se usa tal cual (`usuario@servidor[:puerto]`), y el modo solo lectura necesita `NATIVE_SSH_CONFIG_SSH=none` (ver «Modo solo lectura»).
- **En el servidor remoto:** Linux con `bash` (4.2 o posterior), `tr`, y `env`, `stty` y `base64` (estos tres, en `/usr/bin` o en `/bin`; ver «Diferencias y límites»).

## Instalación

**Si actualizas desde otra versión,** mira antes en el [registro de cambios](https://github.com/jcarrillo-dev/native_ssh/blob/v@VERSION@/CHANGELOG.md) qué puede dejar de funcionar.

Da estas órdenes en la carpeta donde has descargado el paquete, no dentro de la descomprimida. La segunda borra la skill de una versión anterior, si la hay, y la última tiene que decir `native_ssh @VERSION@`:

```bash
mkdir -p ~/.local/share/native_ssh
ls @ZIP@ && rm -rf ~/.local/share/native_ssh/skill-native-ssh
tar -xzf @ZIP@ -C ~/.local/share/native_ssh --strip-components=1
chmod +x ~/.local/share/native_ssh/NativeSsh
~/.local/share/native_ssh/NativeSsh --version
```

**Si actualizas,** después de esas órdenes, y en este orden:

1. Si usas el modo HTTP, detén el servidor (`NativeSsh --http`) y arráncalo otra vez con las mismas variables (ver «Modo HTTP con token»): hasta entonces responde la versión anterior, aunque `--version` ya dé la nueva.
2. Cambia también la skill que tenga el cliente (ver «Instalar la skill»).
3. Reinicia el cliente: una sesión que ya estaba abierta sigue con las herramientas de la versión anterior.

No vuelvas a registrar native_ssh si la ruta es la misma: el registro sigue valiendo, y en agy perderías sus variables.

Los clientes MCP necesitan la **ruta absoluta** del binario: aquí, `/home/usuario/.local/share/native_ssh/NativeSsh`, con tu usuario.

### Credenciales y `known_hosts`

- **Claves:** por defecto, `~/.ssh/id_ed25519`, `~/.ssh/id_ecdsa` y `~/.ssh/id_rsa`, o los `IdentityFile` de `~/.ssh/config`. No se usa `ssh-agent`. Una clave con passphrase necesita `NATIVE_SSH_PASSPHRASE_FICHERO` (ver «Variables de entorno»).
- **`known_hosts`:** la clave de cada servidor tiene que estar ya en `~/.ssh/known_hosts` (o `known_hosts2`). native_ssh **no acepta claves de host nuevas**: si el servidor no está, falla con un error que dice `… no está en ninguno de estos known_hosts …` y da la huella. Entonces el usuario debe comprobar esa huella y conectarse él una vez a mano con el cliente de OpenSSH (`ssh usuario@servidor`), que la guarda. El modelo no debe añadirla nunca por su cuenta ni desactivar la comprobación.

## Registro en el cliente MCP (stdio)

Solo hace falta la primera vez o para cambiar el registro. En las órdenes, el shell cambia `~` por tu carpeta personal y el cliente guarda la ruta absoluta; en un JSON, escríbela entera. Después, reinicia el cliente o abre una sesión nueva: las que ya estaban abiertas siguen sin native_ssh o con las variables de antes.

### Claude Code

```bash
claude mcp add --scope user native_ssh -- ~/.local/share/native_ssh/NativeSsh
```

Si `native_ssh` ya está registrado, quítalo antes de cambiarlo (ponerle variables o pasarlo a HTTP) con `claude mcp remove native_ssh`: si no, la orden falla con `already exists`. Sus variables se van con él: apúntalas antes (`claude mcp get native_ssh` las enseña: `NATIVE_SSH_PASSPHRASE`, en claro; `NATIVE_SSH_PASSWORD`, tapada) y repítelas todas. Un registro hecho sin `--scope user`, como los que daba el README de la 2.0.0, solo vale en el proyecto donde se hizo, y allí manda sobre el nuevo, sin avisar si la ruta o la dirección son las mismas: quítalo dando en ese proyecto `claude mcp remove --scope local native_ssh`.

Con variables de entorno, cada una con `-e` después del nombre (delante, Claude Code toma el nombre por otra variable y falla). La del ejemplo pone un servidor en solo lectura: cambia `prod.ejemplo.com` por el tuyo, porque un nombre que no se resuelve bloquea `ssh_exec` y las escrituras en todos los destinos. Si en esta máquina no está el cliente `ssh`, pasa lo mismo aunque pongas una IP: añade también `-e NATIVE_SSH_CONFIG_SSH=none` (ver «Modo solo lectura»):

```bash
claude mcp add --scope user native_ssh -e NATIVE_SSH_SOLO_LECTURA=prod.ejemplo.com -- ~/.local/share/native_ssh/NativeSsh
```

### Gemini CLI y agy

agy (la CLI de Antigravity, de Google). Si `native_ssh` ya está registrado, esta orden sustituye la entrada entera sin avisar: las variables que no repitas se pierden, también `NATIVE_SSH_SOLO_LECTURA` (las que tienes están en `~/.gemini/config/mcp_config.json`):

```bash
agy mcp add native_ssh ~/.local/share/native_ssh/NativeSsh
```

Las variables de entorno, cada una con `-e CLAVE=valor`, van antes del nombre.

Gemini CLI: añade la entrada al bloque `mcpServers` de `~/.gemini/settings.json`, con el formato de la sección siguiente.

### Otros clientes con `mcpServers`

```json
{
  "mcpServers": {
    "native_ssh": {
      "command": "/home/usuario/.local/share/native_ssh/NativeSsh",
      "env": {
        "NATIVE_SSH_NIVEL_LOG": "Warning"
      }
    }
  }
}
```

`env` es opcional. Para un proyecto concreto, el mismo bloque va en un `.mcp.json` en su raíz (Claude Code lo lee de ahí, y la primera vez pide que lo apruebes). Allí manda sobre el registro hecho con `--scope user`, cuyas variables dejan de valer: repite en él `NATIVE_SSH_SOLO_LECTURA`, pero ninguna contraseña, porque ese archivo se comparte con el proyecto.

## Modo HTTP con token (opcional)

Además de stdio, native_ssh puede servir MCP por HTTP (Streamable HTTP) en `127.0.0.1` y `[::1]`, con un token obligatorio. La primera orden lo crea, si aún no lo hay. La segunda es el servidor y no termina: da la tercera en otro terminal, con él en marcha. Si `native_ssh` ya estaba registrado, quita antes ese registro (ver «Claude Code»); si era por stdio, apunta sus variables, que van en la segunda orden.

```bash
(umask 077; mkdir -p ~/.config; [ -s ~/.config/native_ssh_token ] || head -c 32 /dev/urandom | base64 > ~/.config/native_ssh_token)
NATIVE_SSH_TOKEN_HTTP_FICHERO=$HOME/.config/native_ssh_token ~/.local/share/native_ssh/NativeSsh --http
claude mcp add --scope user --transport http native_ssh http://localhost:8722/mcp --header "Authorization: Bearer $(cat ~/.config/native_ssh_token)"
```

- Puerto: `--puerto N` o `NATIVE_SSH_PUERTO_HTTP` (por defecto 8722).
- El token (al menos 16 caracteres) va en `NATIVE_SSH_TOKEN_HTTP_FICHERO` (un fichero propio con `chmod 600`, recomendado) o en `NATIVE_SSH_TOKEN_HTTP`; nunca las dos. Cada petición lleva `Authorization: Bearer <token>`.
- Las demás variables de entorno, también `NATIVE_SSH_SOLO_LECTURA`, se le dan al servidor, delante de su orden (la segunda). En el registro del cliente no tienen efecto.
- El servidor se para al cerrar su terminal o al apagar la máquina. Para arrancarlo otra vez, da la segunda orden con las mismas variables delante: sin `NATIVE_SSH_SOLO_LECTURA` arranca igual, sin avisar, y esos servidores admiten escrituras.
- Todos los clientes HTTP comparten las mismas sesiones SSH (shell, variables, directorio).
- `--http-unsecure` escucha en todas las interfaces **sin cifrar**: solo en una red de total confianza o detrás de un proxy con TLS.
- El token queda en claro en la configuración del cliente: protégela como el propio token.

## Variables de entorno

| Variable | Para qué |
|---|---|
| `NATIVE_SSH_DIRECTORIO_SSH` | Directorio de las claves, `known_hosts` y `config` (por defecto `~/.ssh`). |
| `NATIVE_SSH_IDENTIDADES` | Rutas de claves privadas separadas por `:`. Si está, manda sobre los `IdentityFile`. |
| `NATIVE_SSH_PASSPHRASE_FICHERO` | Fichero (propio, `chmod 600`) con la passphrase de las claves cifradas. Recomendado frente a `NATIVE_SSH_PASSPHRASE`; nunca las dos. |
| `NATIVE_SSH_PASSPHRASE` | Passphrase en la propia variable. Los demás procesos de tu usuario no pueden leer el entorno de native_ssh (se marca como no volcable al arrancar), salvo en sus primeros 10 a 20 ms; root sí. |
| `NATIVE_SSH_PASSWORD` | Contraseña SSH, si el servidor no usa claves. |
| `NATIVE_SSH_CONFIG_SSH` | Fichero de configuración de ssh para resolver los destinos, o `none` para no usar ninguno. |
| `NATIVE_SSH_SOLO_LECTURA` | Destinos de solo lectura, separados por comas (ver abajo). |
| `NATIVE_SSH_SOLO_LECTURA_ACTIVO` | `true` (por defecto) o `false`: con `false` la lista anterior se conserva pero no se aplica; otro valor impide arrancar. |
| `NATIVE_SSH_BANDEJA` | Bandeja local, una ruta absoluta (por defecto `/tmp/native_ssh-<usuario>`, o dentro de `$TMPDIR` si está definida): la de `ssh_upload_file` (lo que se sube se deja antes en su subcarpeta `send`) y `ssh_download_file` (lo bajado queda en `recv`), la del contenido grande de `ssh_write_file` (más de 320 KiB) y la de los archivos de `ssh_logs` con `guardarLocal`. |
| `NATIVE_SSH_MAX_BYTES_TRANSFERENCIA` | Tamaño máximo de un archivo transferido (por defecto `512M`; `K`, `M` o `G` opcionales). |
| `NATIVE_SSH_RESERVAR_BAJADAS` | `true` o `false` (por defecto): con `true`, cada bajada nueva reserva al empezar el tamaño entero del archivo en el disco de la bandeja, para no quedarse sin sitio a medias (al reanudar, no). En btrfs con compresión, lo reservado no se comprime; con la bandeja en tmpfs (`/tmp`), ocupa memoria. Si no se entiende, las bajadas fallan con ese error. |
| `NATIVE_SSH_NIVEL_LOG` | `Trace`, `Debug`, `Information` (por defecto), `Warning`, `Error`, `Critical` o `None`. El log va siempre por la salida de errores. Por debajo de `Information` solo escribe native_ssh: el SDK de MCP se queda en `Information` y el servidor HTTP (Kestrel), en `Warning`. |
| `NATIVE_SSH_PUERTO_HTTP`, `NATIVE_SSH_TOKEN_HTTP`, `NATIVE_SSH_TOKEN_HTTP_FICHERO` | Modo HTTP (ver arriba). |

Ninguna herramienta acepta la contraseña SSH, la passphrase ni el token HTTP: van solo en estas variables (la contraseña de `sudo`, si la pide, se responde con `ssh_input` y `secreto=true`).

### Modo solo lectura

`NATIVE_SSH_SOLO_LECTURA="prod.ejemplo.com, deploy@10.0.0.7:2222"` (o `*` para todos) rechaza en esos destinos `ssh_exec`, `ssh_input`, `ssh_write_file`, `ssh_replace_file_content` y `ssh_upload_file` antes de conectar o enviar nada; las lecturas (`ssh_read_file`, `ssh_search`, `ssh_find`, `ssh_list_dir`, `ssh_stat`), `ssh_download_file`, `ssh_logs` (salvo podman, o un docker que sea podman o del que no se pueda comprobar que no lo es), `ssh_set_cwd` y `ssh_status` siguen funcionando. Es configuración local: ninguna herramienta la cambia ni la quita (`ssh_set_readonly` solo añade destinos hasta que se reinicie native_ssh), y `NATIVE_SSH_SOLO_LECTURA_ACTIVO=false` la desactiva sin borrarla.

- **Qué cubre una entrada:** sin usuario, vale para todos los usuarios de ese servidor; sin puerto, para todos sus puertos. Con `deploy@10.0.0.7`, `root@10.0.0.7` sigue admitiendo escrituras: para proteger un servidor entero, pon solo su nombre o su IP; si se llega a él por más de una dirección (pública, privada, VPN…), ponlas todas.
- **Si una entrada está mal:** con un formato no válido (`@prod`, `prod:0`, `*.ejemplo.com`…), native_ssh no arranca. Un nombre que no se puede resolver, por ejemplo mal escrito, bloquea por seguridad `ssh_exec`, las escrituras y `ssh_set_cwd` en todos los destinos con su usuario y puerto hasta que se corrija (si dudas, pon la IP). Sin el cliente `ssh` de OpenSSH pasa lo mismo con cualquier entrada, aunque sea una IP, porque podría ser un alias: instálalo o, si no usas la configuración de ssh, define también `NATIVE_SSH_CONFIG_SSH=none`.
- **Comprueba que está puesta** cada vez que la cambies, registres de nuevo native_ssh o arranques el servidor HTTP: con el cliente ya reiniciado, llama a `ssh_status` y mira que la respuesta lleve `soloLectura` con tu lista. Si no la lleva, no está puesta: un nombre de variable mal escrito no avisa. Prueba también `ssh_exec` con `echo ok` en un destino que no esté en la lista: si se rechaza, alguna entrada no se puede resolver.

## Comprobar que funciona

1. `--version` da `native_ssh @VERSION@` (ver «Versión»).
2. El binario arranca y responde (debe salir un JSON con `"serverInfo":{"name":"native_ssh","version":"@VERSION@"}`; si no sale nada, quita `2>/dev/null` para ver el motivo):

   ```bash
   { printf '%s\n' '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"prueba","version":"1"}}}'; sleep 2; } | ~/.local/share/native_ssh/NativeSsh 2>/dev/null
   ```

3. El cliente lo ve: `/mcp` dentro de Claude Code muestra `native_ssh` conectado, con @HERRAMIENTAS@ herramientas. Si son menos, el servidor HTTP o esa sesión son de antes de actualizar: reinicia el servidor, con las mismas variables, y después el cliente. `claude mcp list` también dice si conecta, dada en una carpeta donde uses Claude Code: en otra, como la de descargas, puede decir `Not checked` o `No MCP servers configured` sin que haya ningún fallo. `agy mcp list` solo enseña lo registrado, conecte o no: con agy, lo confirma el paso 4.
4. Primera prueba real: pide al modelo que llame a `ssh_exec` con `destino` = `usuario@servidor` (o un alias de `~/.ssh/config`) y `comando` = `echo ok`. Si falla por `known_hosts`, ver «Credenciales y `known_hosts`».

## Instalar la skill

La carpeta `skill-native-ssh/` (con `SKILL.md`) enseña al modelo a combinar las herramientas. Cópiala a la carpeta de skills del cliente con el nombre `native-ssh`. Estas órdenes borran antes la de una versión anterior, si la hay: si no, `cp` metería la nueva dentro y el cliente seguiría leyendo la vieja. Si le habías cambiado algo, guárdalo antes. Después, reinicia el cliente o abre una sesión nueva.

- Claude Code: `ls ~/.local/share/native_ssh/skill-native-ssh/SKILL.md && rm -rf ~/.claude/skills/native-ssh && mkdir -p ~/.claude/skills && cp -r ~/.local/share/native_ssh/skill-native-ssh ~/.claude/skills/native-ssh` (o en `.claude/skills/native-ssh` de un proyecto).
- agy: `ls ~/.local/share/native_ssh/skill-native-ssh/SKILL.md && rm -rf ~/.gemini/config/skills/native-ssh && mkdir -p ~/.gemini/config/skills && cp -r ~/.local/share/native_ssh/skill-native-ssh ~/.gemini/config/skills/native-ssh`.
- Otros clientes con skills: la carpeta que use ese cliente. Sin soporte de skills, las descripciones de las herramientas bastan para usarlas una a una, y la herramienta `ssh_guide` devuelve los mismos temas que la skill (`skill-native-ssh/temas/`).

## Diferencias y límites (Linux)

- Solo **servidores Linux** como destino, con `bash` (4.2 o posterior), `tr`, y `env`, `stty` y `base64` en `/usr/bin` o en `/bin`; un servidor Windows (OpenSSH for Windows) se detecta y se rechaza sin ejecutar nada.
- Si el shell de login del usuario remoto es **zsh y no tiene ningún archivo de inicio** (`.zshenv`, `.zprofile`, `.zshrc`, `.zlogin`), zsh abre su asistente para usuarios nuevos; native_ssh le manda un salto de línea delante y el shell se inicializa (probado con zsh 5.9). Si aun así el asistente se queda esperando, la inicialización agota sus 15 s con un error que lo dice. Arreglo: crear un `~/.zshrc`, aunque sea vacío. Las lecturas no se ven afectadas.
- Sin `ProxyJump`/`ProxyCommand` (un destino que los usa se rechaza), sin certificados de host (`@cert-authority`) y sin `ssh-agent`.
- Como mucho 4 conexiones nuevas cada 30 s por servidor y puerto (para no disparar un `ufw limit`); las sesiones se mantienen abiertas hasta `ssh_disconnect` o el fin de native_ssh.
- Sin interfaces de terminal completa (`vim`, `top`, `less`).
- `NATIVE_SSH_PASSPHRASE_FICHERO` y `NATIVE_SSH_TOKEN_HTTP_FICHERO` solo existen en Linux.

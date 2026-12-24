# native_ssh @VERSION@ para Windows x64 (@VARIANTE@)

[English](README-windows_EN.md)

native_ssh es un servidor MCP que da a un cliente MCP @HERRAMIENTAS@ herramientas para trabajar en servidores Linux por SSH: un shell persistente por servidor (`ssh_exec`, con sus variables y el directorio de `ssh_set_cwd` entre comandos), lectura y búsqueda de archivos por canales aparte, sin pasar por el shell, escritura y edición de archivos, copia de archivos entre la máquina local y el servidor, logs de servicios y control de sesiones. Es un único ejecutable nativo, sin dependencias de .NET.

Este README explica cómo instalarlo y configurarlo en Windows. Está escrito para que lo siga paso a paso quien configure el cliente MCP, sea una persona o el propio modelo.

## Versión

Este paquete es la **versión @VERSION@**. Para comprobarla, cuando esté instalado (ver «Instalación»), en PowerShell:

```powershell
& "$env:LOCALAPPDATA\native_ssh\NativeSsh.exe" --version
```

Imprime `native_ssh @VERSION@` y termina con código 0, sin arrancar el servidor (es el mismo nombre y versión que da `serverInfo` al cliente MCP). No la mires en las propiedades del archivo: ahí pone 1.0.0 en todas las versiones.

## Contenido del paquete

| Ruta | Qué es |
|---|---|
| `NativeSsh.exe` | El servidor MCP (Windows x64, @NIVEL@). |
| `skill-native-ssh\` | Skill con las pautas para combinar las herramientas (salidas grandes, paralelismo, rechazos). Ver «Instalar la skill». |
| `README.md` | Este archivo (en inglés, `README_EN.md`). |
| `LICENSE`, `THIRD-PARTY-NOTICES.md` | Licencia de native_ssh (MIT) y avisos de las bibliotecas de terceros que lleva el binario. |

## Qué paquete elegir

Hay tres paquetes de Windows con el mismo programa; solo cambia el juego de instrucciones de la CPU para el que se compiló:

- **`native_ssh-@VERSION@-win-x64.zip`**: nivel por defecto (x86-64 base). Funciona en cualquier CPU x64 y en cualquier máquina virtual. Es el de reserva.
- **`native_ssh-@VERSION@-win-x64-v3.zip`**: compilado para x86-64-v3 (AVX2, BMI1, BMI2, FMA, LZCNT, MOVBE, F16C): Intel desde Haswell (2013), AMD desde Excavator y todos los Zen. No arranca en CPU más antiguas ni en máquinas virtuales con una CPU genérica.
- **`native_ssh-@VERSION@-win-x64-v4.zip`**: compilado para x86-64-v4 (lo de v3 más AVX-512 F, BW, CD, DQ y VL): AMD desde Zen 4 e Intel con AVX-512 (Xeon desde Skylake-SP, Ice Lake, Tiger Lake, Rocket Lake…; no los Core de 12.ª a 14.ª generación, que lo traen desactivado).

La ganancia de v3 y v4 es pequeña: native_ssh pasa casi todo el tiempo esperando a la red. Ante la duda, el de nivel por defecto. Para saber si un nivel vale en esta CPU, basta con ejecutar su `NativeSsh.exe --version` (ver «Versión»): si arranca, vale.

**Si el `-v3` o el `-v4` no arranca:** el proceso termina nada más empezar con el código `0xC0000602` (en PowerShell, `$LASTEXITCODE` = `-1073740286`) y escribe en su salida de errores:

```
The required instruction sets are not supported by the current CPU.
```

En el cliente MCP se ve solo que el servidor no conecta o se cierra al iniciar. Basta con cambiarlo por el `NativeSsh.exe` de un nivel inferior (el `-v3` o el del paquete `native_ssh-@VERSION@-win-x64.zip`), con la misma configuración. Para comprobarlo a mano, en PowerShell: `$null | & "$env:LOCALAPPDATA\native_ssh\NativeSsh.exe"; $LASTEXITCODE` (el de nivel por defecto termina con `0`).

### Compilar para tu CPU

Desde el código fuente ([docs/compilacion.md](https://github.com/jcarrillo-dev/native_ssh/blob/v@VERSION@/docs/compilacion.md) del repositorio; en Windows hacen falta además las herramientas de C++ de Visual Studio) se puede compilar para las instrucciones exactas de la CPU de la máquina que compila:

```powershell
dotnet publish native_ssh\native_ssh.csproj -c Release -r win-x64 -p:IlcInstructionSet=native -o artefactos
```

**Ese ejecutable solo sirve en esa CPU o en otra que tenga todas sus instrucciones**; en cualquier otra aborta al arrancar con «The required instruction sets are not supported by the current CPU.». No lo repartas a otras máquinas: para eso están los paquetes normal, `-v3` y `-v4`.

## Requisitos

- Windows 11 de 64 bits (x64). En Windows 10 este binario no se soporta: usa el paquete de Linux dentro de WSL2 ([cómo hacerlo](https://github.com/jcarrillo-dev/native_ssh/blob/v@VERSION@/docs/windows.md#wsl2-el-binario-de-linux-desde-windows-también-para-windows-10)).
- **Opcional, el cliente `ssh`:** el «Cliente OpenSSH» de Windows (`C:\Windows\System32\OpenSSH\ssh.exe`, de serie en Windows 10 1809 y posteriores) o el de Git for Windows. Si está en el `PATH`, native_ssh resuelve cada destino con `ssh -G`, así que se pueden usar los alias de `%USERPROFILE%\.ssh\config`. También es lo que guarda la clave de un servidor nuevo (ver «Credenciales y `known_hosts`»). Sin él, el destino se usa tal cual (`usuario@servidor[:puerto]`), y el modo solo lectura necesita `NATIVE_SSH_CONFIG_SSH=none` (ver «Modo solo lectura»). Se busca solo en el `PATH`, nunca en la carpeta actual ni junto a `NativeSsh.exe`.
- **En el servidor remoto:** Linux con `bash` (4.2 o posterior), `tr`, y `env`, `stty` y `base64` (estos tres, en `/usr/bin` o en `/bin`; ver «Diferencias y límites»).

## Instalación

**Si actualizas desde otra versión,** mira antes en el [registro de cambios](https://github.com/jcarrillo-dev/native_ssh/blob/v@VERSION@/CHANGELOG.md) qué puede dejar de funcionar, y cierra el cliente MCP: Windows no deja sustituir un `.exe` en uso.

En PowerShell, en la carpeta donde está el `.zip`, no dentro de la descomprimida. Si lo bajó el navegador, suele bastar antes con `Set-Location "$env:USERPROFILE\Downloads"`. La quinta orden borra la skill de una versión anterior, si la hay:

```powershell
$destino = "$env:LOCALAPPDATA\native_ssh"
$tmp = Join-Path $env:TEMP ("native_ssh_" + [guid]::NewGuid())
Expand-Archive -Path .\@ZIP@ -DestinationPath $tmp
New-Item -ItemType Directory -Force $destino | Out-Null
if ((Test-Path "$tmp\@CARPETA@") -and (Test-Path "$destino\skill-native-ssh")) { Remove-Item -Recurse -Force "$destino\skill-native-ssh" }
Copy-Item -Recurse -Force "$tmp\@CARPETA@\*" $destino
Remove-Item -Recurse -Force $tmp
Unblock-File "$destino\NativeSsh.exe"
& "$destino\NativeSsh.exe" --version
(Get-Item "$destino\NativeSsh.exe").FullName
```

Las dos últimas líneas imprimen la versión, que tiene que ser `native_ssh @VERSION@`, y la **ruta absoluta** del ejecutable (p. ej. `C:\Users\usuario\AppData\Local\native_ssh\NativeSsh.exe`), que es la que piden los clientes MCP. Si sale otra versión, o ninguna, mira el primer error: o el archivo está en uso, porque queda un cliente abierto (`Get-Process NativeSsh*` enseña los native_ssh en marcha), o esa no es la carpeta del `.zip`. Corrígelo y repite las órdenes. `Unblock-File` quita la marca de «descargado de Internet» para que Windows no lo bloquee.

**Si actualizas,** después de esas órdenes cambia también la skill que tenga el cliente (ver «Instalar la skill») y vuelve a abrir el cliente. No vuelvas a registrar native_ssh si la ruta es la misma: el registro sigue valiendo, y en agy perderías sus variables.

### Credenciales y `known_hosts`

- **Claves:** por defecto, `%USERPROFILE%\.ssh\id_ed25519`, `id_ecdsa` e `id_rsa`, o los `IdentityFile` de `%USERPROFILE%\.ssh\config`. No se usa `ssh-agent` ni Pageant. Una clave con passphrase necesita `NATIVE_SSH_PASSPHRASE` (ver «Variables de entorno»).
- **`known_hosts`:** la clave de cada servidor tiene que estar ya en `%USERPROFILE%\.ssh\known_hosts` (o `known_hosts2`). native_ssh **no acepta claves de host nuevas**: si el servidor no está, falla con un error que dice `… no está en ninguno de estos known_hosts …` y da la huella. Entonces el usuario debe comprobar esa huella y conectarse él una vez a mano desde PowerShell (`ssh usuario@servidor`), que la guarda en ese fichero. El modelo no debe añadirla nunca por su cuenta ni desactivar la comprobación.

## Registro en el cliente MCP (stdio)

En Windows native_ssh solo funciona por **stdio** (no hay modo HTTP). Registrarlo solo hace falta la primera vez o para cambiar el registro. En las órdenes, PowerShell cambia `$env:LOCALAPPDATA` por su ruta y el cliente guarda la ruta absoluta; en un JSON, escríbela entera. Después, reinicia el cliente o abre una sesión nueva: las que ya estaban abiertas siguen sin native_ssh o con las variables de antes.

### Claude Code

En PowerShell:

```powershell
claude mcp add --scope user native_ssh -- "$env:LOCALAPPDATA\native_ssh\NativeSsh.exe"
```

Si `native_ssh` ya está registrado, quítalo antes de cambiarlo (por ejemplo, para ponerle variables) con `claude mcp remove native_ssh`: si no, la orden falla con `already exists`. Sus variables se van con él: apúntalas antes (`claude mcp get native_ssh` las enseña: `NATIVE_SSH_PASSPHRASE`, en claro; `NATIVE_SSH_PASSWORD`, tapada) y repítelas todas. Un registro hecho sin `--scope user`, como los que daba el README de la 2.0.0, solo vale en el proyecto donde se hizo, y allí manda sobre el nuevo, sin avisar si la ruta es la misma: quítalo dando en ese proyecto `claude mcp remove --scope local native_ssh`.

Con variables de entorno, cada una con `-e`, entre el nombre y `--scope user`. En otro sitio puede fallar: delante del nombre, Claude Code toma el nombre por otra variable; detrás de `--scope user`, toma la ruta si lo instalaste con npm, porque PowerShell le quita el `--`. La del ejemplo pone un servidor en solo lectura: cambia `prod.ejemplo.com` por el tuyo, porque un nombre que no se resuelve bloquea `ssh_exec` y las escrituras en todos los destinos. Si en esta máquina no está el cliente `ssh`, pasa lo mismo aunque pongas una IP: añade también `-e NATIVE_SSH_CONFIG_SSH=none` (ver «Modo solo lectura»):

```powershell
claude mcp add native_ssh -e NATIVE_SSH_SOLO_LECTURA=prod.ejemplo.com --scope user -- "$env:LOCALAPPDATA\native_ssh\NativeSsh.exe"
```

### Claude Desktop

Abre el fichero de configuración desde la propia aplicación (Configuración → Desarrollador → Editar configuración; suele ser `%APPDATA%\Claude\claude_desktop_config.json`) y añade la entrada al bloque `mcpServers`. En JSON cada `\` de la ruta se escribe `\\`:

```json
{
  "mcpServers": {
    "native_ssh": {
      "command": "C:\\Users\\usuario\\AppData\\Local\\native_ssh\\NativeSsh.exe",
      "env": {
        "NATIVE_SSH_NIVEL_LOG": "Warning"
      }
    }
  }
}
```

Después, cierra Claude Desktop del todo (también desde el icono de la bandeja) y vuelve a abrirlo.

### Gemini CLI, agy y otros clientes con `mcpServers`

- agy (la CLI de Antigravity, de Google), en PowerShell: `agy mcp add native_ssh "$env:LOCALAPPDATA\native_ssh\NativeSsh.exe"`. Las variables de entorno, cada una con `-e CLAVE=valor`, van antes del nombre. Si `native_ssh` ya está registrado, esa orden sustituye la entrada entera sin avisar: las variables que no repitas se pierden, también `NATIVE_SSH_SOLO_LECTURA`.
- Gemini CLI: el bloque `mcpServers` de `%USERPROFILE%\.gemini\settings.json`, con el formato de Claude Desktop.
- Otros clientes: el mismo bloque `mcpServers` en su fichero de configuración. `env` es opcional.

## Variables de entorno

| Variable | Para qué |
|---|---|
| `NATIVE_SSH_DIRECTORIO_SSH` | Directorio de las claves, `known_hosts` y `config` (por defecto `%USERPROFILE%\.ssh`). |
| `NATIVE_SSH_IDENTIDADES` | Rutas de claves privadas separadas por **`;`**. Si está, manda sobre los `IdentityFile`. |
| `NATIVE_SSH_PASSPHRASE` | Passphrase de las claves cifradas (en Windows no existe la variante con fichero). Queda en claro en la configuración del cliente: protege ese archivo. |
| `NATIVE_SSH_PASSWORD` | Contraseña SSH, si el servidor no usa claves. |
| `NATIVE_SSH_CONFIG_SSH` | Fichero de configuración de ssh para resolver los destinos, o `none` para no usar ninguno. |
| `NATIVE_SSH_SOLO_LECTURA` | Destinos de solo lectura, separados por comas (ver abajo). |
| `NATIVE_SSH_SOLO_LECTURA_ACTIVO` | `true` (por defecto) o `false`: con `false` la lista anterior se conserva pero no se aplica; otro valor impide arrancar. |
| `NATIVE_SSH_BANDEJA` | Bandeja local, una ruta absoluta (por defecto `%TEMP%\native_ssh-<usuario>`): la de `ssh_upload_file` (lo que se sube se deja antes en su subcarpeta `send`) y `ssh_download_file` (lo bajado queda en `recv`), la del contenido grande de `ssh_write_file` (más de 320 KiB) y la de los archivos de `ssh_logs` con `guardarLocal`. |
| `NATIVE_SSH_MAX_BYTES_TRANSFERENCIA` | Tamaño máximo de un archivo transferido (por defecto `512M`; `K`, `M` o `G` opcionales). |
| `NATIVE_SSH_RESERVAR_BAJADAS` | `true` o `false` (por defecto): con `true`, cada bajada nueva reserva al empezar el tamaño entero del archivo en el disco de la bandeja, para no quedarse sin sitio a medias (al reanudar, no; y si la bajada se corta, NTFS suelta lo reservado). En una carpeta comprimida de NTFS se sigue comprimiendo. Si no se entiende, las bajadas fallan con ese error. |
| `NATIVE_SSH_NIVEL_LOG` | `Trace`, `Debug`, `Information` (por defecto), `Warning`, `Error`, `Critical` o `None`. El log va siempre por la salida de errores. Por debajo de `Information` solo escribe native_ssh: el SDK de MCP se queda en `Information`. |

Ninguna herramienta acepta la contraseña SSH ni la passphrase: van solo en estas variables (la contraseña de `sudo`, si la pide, se responde con `ssh_input` y `secreto=true`). Las variables del modo HTTP (`NATIVE_SSH_TOKEN_HTTP`…) no sirven en Windows: el modo HTTP no arranca (código 2), venga el token de donde venga.

### Modo solo lectura

`NATIVE_SSH_SOLO_LECTURA="prod.ejemplo.com, deploy@10.0.0.7:2222"` (o `*` para todos) rechaza en esos destinos `ssh_exec`, `ssh_input`, `ssh_write_file`, `ssh_replace_file_content` y `ssh_upload_file` antes de conectar o enviar nada; las lecturas (`ssh_read_file`, `ssh_search`, `ssh_find`, `ssh_list_dir`, `ssh_stat`), `ssh_download_file`, `ssh_logs` (salvo podman, o un docker que sea podman o del que no se pueda comprobar que no lo es), `ssh_set_cwd` y `ssh_status` siguen funcionando. Es configuración local: ninguna herramienta la cambia ni la quita (`ssh_set_readonly` solo añade destinos hasta que se reinicie native_ssh), y `NATIVE_SSH_SOLO_LECTURA_ACTIVO=false` la desactiva sin borrarla.

- **Qué cubre una entrada:** sin usuario, vale para todos los usuarios de ese servidor; sin puerto, para todos sus puertos. Con `deploy@10.0.0.7`, `root@10.0.0.7` sigue admitiendo escrituras: para proteger un servidor entero, pon solo su nombre o su IP; si se llega a él por más de una dirección (pública, privada, VPN…), ponlas todas.
- **Si una entrada está mal:** con un formato no válido (`@prod`, `prod:0`, `*.ejemplo.com`…), native_ssh no arranca. Un nombre que no se puede resolver, por ejemplo mal escrito, bloquea por seguridad `ssh_exec`, las escrituras y `ssh_set_cwd` en todos los destinos con su usuario y puerto hasta que se corrija (si dudas, pon la IP; para los nombres se mira también `C:\Windows\System32\drivers\etc\hosts`). Sin el cliente `ssh` pasa lo mismo con cualquier entrada, aunque sea una IP, porque podría ser un alias: instálalo o, si no usas la configuración de ssh, define también `NATIVE_SSH_CONFIG_SSH=none`.
- **Comprueba que está puesta** cada vez que la cambies o registres de nuevo native_ssh: con el cliente ya reiniciado, llama a `ssh_status` y mira que la respuesta lleve `soloLectura` con tu lista. Si no la lleva, no está puesta: un nombre de variable mal escrito no avisa. Prueba también `ssh_exec` con `echo ok` en un destino que no esté en la lista: si se rechaza, alguna entrada no se puede resolver.

## Comprobar que funciona

1. `--version` da `native_ssh @VERSION@` (ver «Versión»).
2. El ejecutable arranca y responde. En `cmd` (no en PowerShell), debe salir un JSON con `"serverInfo":{"name":"native_ssh","version":"@VERSION@"}` (si no sale nada, quita `2>nul` para ver el motivo):

   ```bat
   (echo {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"prueba","version":"1"}}}& ping -n 3 127.0.0.1 >nul) | "%LOCALAPPDATA%\native_ssh\NativeSsh.exe" 2>nul
   ```

3. El cliente lo ve: `/mcp` dentro de Claude Code muestra `native_ssh` conectado, con @HERRAMIENTAS@ herramientas (si son menos, esa sesión es de antes de actualizar: reinicia el cliente); en Claude Desktop, aparece en Configuración → Desarrollador sin error. `claude mcp list` también dice si conecta, dada en una carpeta donde uses Claude Code: en otra, como la de descargas, puede decir `Not checked` o `No MCP servers configured` sin que haya ningún fallo. `agy mcp list` solo enseña lo registrado, conecte o no: con agy, lo confirma el paso 4.
4. Primera prueba real: pide al modelo que llame a `ssh_exec` con `destino` = `usuario@servidor` y `comando` = `echo ok`. Si falla por `known_hosts`, ver «Credenciales y `known_hosts`».

## Instalar la skill

La carpeta `skill-native-ssh\` (con `SKILL.md`) enseña al modelo a combinar las herramientas. Estas órdenes borran antes la de una versión anterior, si la hay: si no, `Copy-Item` metería la nueva dentro y el cliente seguiría leyendo la vieja. Si le habías cambiado algo, guárdalo antes. Después, reinicia el cliente o abre una sesión nueva.

- Claude Code: en `%USERPROFILE%\.claude\skills\native-ssh`. En PowerShell:

  ```powershell
  $nueva = "$env:LOCALAPPDATA\native_ssh\skill-native-ssh"
  $skills = "$env:USERPROFILE\.claude\skills"
  New-Item -ItemType Directory -Force $skills | Out-Null
  if ((Test-Path $nueva) -and (Test-Path "$skills\native-ssh")) { Remove-Item -Recurse -Force "$skills\native-ssh" }
  Copy-Item -Recurse $nueva "$skills\native-ssh"
  ```

- agy: igual, con `$skills = "$env:USERPROFILE\.gemini\config\skills"` en la segunda línea.
- Claude Desktop y otros clientes con skills: comprime la carpeta en un `.zip` y súbela donde el cliente admita skills personalizadas (en Claude Desktop, en Configuración → Capacidades, si tu versión lo ofrece). Sin soporte de skills, las descripciones de las herramientas bastan para usarlas una a una, y la herramienta `ssh_guide` devuelve los mismos temas que la skill (`skill-native-ssh/temas/`).

## Diferencias y límites (Windows)

- **Solo stdio:** el modo HTTP (`--http`, `--http-unsecure`) no existe en Windows; tampoco `NATIVE_SSH_PASSPHRASE_FICHERO` ni `NATIVE_SSH_TOKEN_HTTP_FICHERO`.
- **Directorio personal:** `~\.ssh` y `~` en los `IdentityFile` salen de `USERPROFILE`. El ssh de Git for Windows usa `HOME`: si `HOME` apunta a otro sitio, los dos pueden leer configuraciones distintas.
- `NATIVE_SSH_IDENTIDADES` se separa con `;`. Un `IdentityFile /c/…` se entiende como `C:\…` solo si el ssh que leyó la configuración es el de Git for Windows.
- `ssh -G` escribe sus mensajes en un fichero temporal de `%TEMP%`: si `TEMP` no existe o no admite escritura, el destino da el error de ssh `Couldn't open logfile …` (corrige `TEMP` o usa `NATIVE_SSH_CONFIG_SSH=none`).
- Solo **servidores Linux** como destino, con `bash` (4.2 o posterior), `tr`, y `env`, `stty` y `base64` en `/usr/bin` o en `/bin`; un servidor Windows (OpenSSH for Windows) se detecta y se rechaza sin ejecutar nada.
- Si el shell de login del usuario remoto es **zsh y no tiene ningún archivo de inicio** (`.zshenv`, `.zprofile`, `.zshrc`, `.zlogin`), zsh abre su asistente para usuarios nuevos; native_ssh le manda un salto de línea delante y el shell se inicializa (probado con zsh 5.9). Si aun así el asistente se queda esperando, la inicialización agota sus 15 s con un error que lo dice. Arreglo: crear un `~/.zshrc` en el servidor, aunque sea vacío.
- Sin `ProxyJump`/`ProxyCommand` (un destino que los usa se rechaza), sin certificados de host (`@cert-authority`) y sin `ssh-agent`/Pageant.
- Como mucho 4 conexiones nuevas cada 30 s por servidor y puerto; las sesiones se mantienen abiertas hasta `ssh_disconnect` o el fin de native_ssh.
- Sin interfaces de terminal completa (`vim`, `top`, `less`).

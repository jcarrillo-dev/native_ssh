# Windows

[English](windows_EN.md)

## 7. native_ssh en Windows

native_ssh se compila y se prueba también para Windows (x64). Diferencias con Linux:

- **Directorio personal:** `~/.ssh` (el directorio por defecto de las claves y de `known_hosts`) y la expansión de `~` y `%d` en los `IdentityFile` salen de `USERPROFILE`. El ssh de Git for Windows usa `HOME` y el de System32 no: si `HOME` apunta a otro sitio, el ssh de Git y native_ssh pueden leer configuraciones distintas.
- **Programa `ssh`:** se busca solo en las entradas absolutas de `PATH` (con `.exe` si el nombre no lleva extensión) y se lanza por su ruta completa: un `ssh.exe` en el directorio actual o junto a `NativeSsh.exe` ya no se ejecuta. Sin `ssh` en el `PATH`, los destinos se usan tal cual (con entradas de solo lectura se rechazan las escrituras: ver [Modo solo lectura](solo-lectura.md)), y un alias da un error de host que no se resuelve con la pista `No se encontró la dirección de '<alias>'. Si es un alias de la configuración de ssh, native_ssh no la pudo leer con 'ssh -G' (p. ej. el programa ssh no está en su PATH; su log lo dice) y lo usó tal cual como nombre.`
- **`ssh -G` en Windows:** el `ssh.exe` de OpenSSH para Windows se bloquea al escribir varias veces en su salida de errores si es una tubería, así que se lanza con `-T` y con `-E <fichero>`: sus mensajes van a un fichero propio de cada ejecución en `%TEMP%`, que se lee como su salida de errores y se borra. Si `%TEMP%` no existe o no admite escritura, el destino da el error de ssh (`Couldn't open logfile …`): corrige `TEMP` o usa `NATIVE_SSH_CONFIG_SSH=none`.
- **`IdentityFile /c/…`:** se lee como `C:\…` solo si el ssh que leyó la configuración es de MSYS (el de Git for Windows, que lleva `msys-2.0.dll` en su carpeta); con el de System32, tal cual (como lo leería ese ssh).
- **Sin `ssh-agent`:** no se admite `ssh-agent` ni Pageant; `IdentityAgent` de la configuración se ignora (igual que en Linux).
- **`Match exec`:** el comando lo ejecuta el propio ssh con su intérprete, no native_ssh. Con el ssh de Git y `SHELL=cmd.exe` en el entorno, todo `Match exec` da verdadero sin ejecutarse (comportamiento de ese ssh); un `bash` en el comando puede resolver al `bash.exe` de WSL de System32 según el `PATH`.
- **Job object:** `ssh -G` entra al arrancar en un job object propio, y al agotarse su plazo (5 s) se termina el job entero: así muere también lo que lanzó un `Match exec` aunque su padre ya no exista (el `sh` de MSYS sale en cuanto arranca el programa). Sin `JOB_OBJECT_LIMIT_BREAKAWAY_OK`: un programa de `Match exec` que pida salir del job (`CREATE_BREAKAWAY_FROM_JOB`) falla con acceso denegado y ese `Match` da falso (permitirlo dejaba escapar lo que lanza el ssh de Git, que lo pide por su cuenta). Sin `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`: si `ssh -G` termina bien, lo que dejó en segundo plano sin retener su salida sigue vivo (como en Linux), y si native_ssh muere a mitad de un `ssh -G`, ssh y lo que lanzó sobreviven. Si el job no se puede crear o asignar, se mata el árbol de procesos y queda en el log (EventId 68). Un `Match exec` en segundo plano ya no bloquea la resolución.
- **`%TEMP%` es disco:** la bandeja local por defecto (`%TEMP%\native_ssh-<usuario>`) está en el disco, no en memoria como el `tmpfs` de muchos Linux. Además de lo que se sube y se baja, ahí va el contenido grande de `ssh_write_file` (más de 320 KiB) mientras dura la llamada: el archivo se abre con `DeleteOnClose` y sin compartir, en un directorio solo del usuario, y se borra al cerrarlo (también si native_ssh muere), pero sus bytes pasan por el disco. Si eso importa, `NATIVE_SSH_BANDEJA` puede apuntar a otro directorio (p. ej. un disco en RAM).
- **El directorio que contiene la bandeja no se comprueba:** en Linux y otros Unix, el padre de la bandeja por defecto debe cumplir unas condiciones (ver «Transferencia de archivos»); en Windows no, porque `%TEMP%` ya es del perfil del usuario. Por eso, un `TMP` que apunte a un directorio escribible por todos se acepta (medido en Windows 11 con Everyone). Lo que sí se comprueba es la propia bandeja: se crea con una ACL protegida y, si ya existe, se miran su dueño y sus entradas. Qué puede hacer otro usuario con ese directorio padre no se ha probado; si es tu caso, define `NATIVE_SSH_BANDEJA` con una ruta propia.
- **`NATIVE_SSH_IDENTIDADES`** se separa con `;` (el separador del `PATH` del sistema), no con `:`.
- **Sin modo HTTP** (ver «Modos de arranque»), y sin `NATIVE_SSH_TOKEN_HTTP_FICHERO` ni `NATIVE_SSH_PASSPHRASE_FICHERO` (solo Linux).
- **Salida de errores:** si es una tubería o un fichero, se escribe en UTF-8 sin BOM (como en Linux), sea cual sea la página de códigos de la consola.
- **Modo solo lectura:** el fichero hosts es `%SystemRoot%\System32\drivers\etc\hosts`, y la resolución por familia usa `DnsQuery_W` (ver «Modo solo lectura por destino»).
- **Compilación:** el código propio de cada sistema va en ficheros `*.Windows.cs`, `*.Linux.cs` y `*.Unix.cs`, elegidos al compilar con `-p:NativeSshSistema=windows|unix|linux` (así fijado, la salida va a `bin/<sistema>/` y `obj/<sistema>/`).

### WSL2: el binario de Linux desde Windows (también para Windows 10)

Otra forma de usar native_ssh en Windows es ejecutar el paquete de Linux dentro de WSL2 y registrarlo en el cliente MCP de Windows a través de `wsl.exe`. Es el camino para quien siga en Windows 10, que no se soporta con el binario de Windows. **WSL1 no se prueba ni se recomienda,** porque no tiene un núcleo Linux real.

**Probado** el 2026-10-20 en Windows 11 Pro (build 26300) con **WSL 2.7.13.0** (núcleo 6.18.33.2-2, WSLg 1.0.73.2) y **Debian 13** (13.5, glibc 2.41), con el paquete `native_ssh-2.0.0-linux-x64.tar.gz` de la Release y con un binario de desarrollo de la 2.5 compilado en un contenedor Debian 12 como el del workflow (ver [«Compilación reproducible»](compilacion.md#compilación-reproducible)). Es la versión mínima probada: con una versión anterior de WSL no se ha comprobado. En Windows 10 debería funcionar igual, pero no se ha probado allí.

**Instalación (recomendada, con winget):** el mismo gestor sirve para instalar y para actualizar.

```
winget install -e --id Microsoft.WSL
winget upgrade -e --id Microsoft.WSL
wsl --install -d Debian
```

Alternativas: `wsl --install` a secas (WSL con la distribución por defecto) o la Microsoft Store. Dentro de la distribución, el paquete se instala como en cualquier Linux: elige uno en [«Descargas»](../README.md#descargas) y sigue «Instalación» en el README que lleva dentro.

**Registro en el cliente MCP:** el programa es `wsl.exe` y el binario va tras `-e`. Las variables de native_ssh pasan de Windows a WSL con `WSLENV`, que lista sus nombres separados por `:`. El bloque `env` es opcional: el del ejemplo pone en solo lectura un servidor llamado `produccion`. Cámbialo por el tuyo o quita el bloque, porque un nombre que no se resuelve bloquea `ssh_exec` y las escrituras en todos los destinos:

```json
{
  "mcpServers": {
    "native_ssh": {
      "command": "wsl.exe",
      "args": ["-e", "/home/<usuario>/.local/share/native_ssh/NativeSsh"],
      "env": {
        "NATIVE_SSH_SOLO_LECTURA": "produccion",
        "WSLENV": "NATIVE_SSH_SOLO_LECTURA"
      }
    }
  }
}
```

El stdio pasa por `wsl.exe` sin cambios (probado con un cliente MCP guionizado: lecturas, escritura, edición, búsqueda, `guardarSalida` y las dos transferencias, con texto UTF-8). Con `wsl -d <distribución> -e …` se elige la distribución si hay varias.

**Claves.** Por defecto native_ssh usa el `~/.ssh` de dentro de WSL, que es lo recomendado: claves 0600 en el disco de Linux, como en cualquier Linux. Para usar las de Windows (`C:\Users\<usuario>\.ssh`):

1. **`metadata` en `/etc/wsl.conf`.** Sin ella, todo lo de `/mnt/c` se ve como 0777 del usuario de WSL y `chmod` no cambia nada. ssh rechaza esas claves (`bad permissions`), y native_ssh rechaza el fichero de la passphrase y la bandeja de transferencias por estar abiertos. Con esta configuración y `wsl --shutdown`, los archivos y los directorios se ven como 0700 (el archivo de la passphrase, el del token y la bandeja no se aceptan en `/mnt/c` ni así: ponlos en el disco de Linux):
   ```ini
   [automount]
   options = "metadata,umask=077,fmask=077"
   ```
   Solo con `metadata`, sin `umask` ni `fmask`, los archivos siguen en 0777 hasta que se les hace `chmod` desde WSL.
2. **`NATIVE_SSH_DIRECTORIO_SSH=/mnt/c/Users/<usuario>/.ssh`** (claves por defecto y `known_hosts`).
3. **La `config` de ssh de Windows no sirve tal cual:** sus `IdentityFile C:\…` no son rutas de Linux, y native_ssh da el error «El IdentityFile 'C:\…' de la configuración de ssh de '<alias>' es una ruta relativa…». Usa `NATIVE_SSH_CONFIG_SSH` con una config propia de WSL, o `none`, y `NATIVE_SSH_IDENTIDADES` con las rutas `/mnt/c/…`. Un `IdentityFile ~/.ssh/…` se expande con el `~` de WSL, no con el de Windows.

**Los permisos que ve WSL no son los de Windows.** Con `metadata`, el modo de Linux se guarda aparte y solo lo aplica WSL: una clave que en Windows puede leer el grupo Usuarios se ve como 0700 (o 0600 tras un `chmod`), y el `chmod` no cambia su ACL. Quien protege la clave frente a otros usuarios de Windows es su ACL. Además, el dueño que ve WSL es el del montaje (`uid=1000`, el primer usuario de la distribución), no el de Windows. Si la ACL de la clave da acceso a alguien más que a tu usuario, SYSTEM y Administradores, native_ssh no la usa (tampoco si no puede leer esa ACL): quítaselo desde Windows (`icacls`, con SID: el nombre de los grupos cambia con el idioma).

**WSL2 no esconde native_ssh de Windows.** Cualquier programa de tu usuario de Windows puede entrar en la distribución como root, sin contraseña (`wsl -u root`), y leer lo que hay dentro: los archivos, el entorno y la memoria de native_ssh. El bloqueo de la memoria que native_ssh activa en Linux vale ahí solo frente a los demás programas de tu usuario de Linux.

### Windows como destino: no soportado

Un servidor Windows no se usa como destino, tenga el shell que tenga (cmd, PowerShell, Git Bash o el bash de WSL), ni con un sshd de Cygwin o MSYS2. Con bash, native_ssh podría parecer que funciona, pero sus herramientas suponen la semántica de Linux (permisos, `stat`, renombrado atómico, `sha256sum`, rutas, el modo solo lectura) y nada de eso está probado en Windows. native_ssh lo detecta en tres capas, antes de ejecutar la orden pedida o nada del usuario:

- por la versión que anuncia el servidor (OpenSSH for Windows): no abre ningún canal, ni el del shell persistente (no corre ni el perfil de login), ni `exec` ni `sftp`;
- en el programa de cada canal `exec` (aquí y en la capa siguiente ya han corrido el shell del servidor que lanza el canal y la comprobación de native_ssh, que hay que hacer en un bash del servidor; qué archivos de perfil lee ese shell en Git Bash no se ha medido: en una simulación en Linux, el canal `exec` leyó `~/.bashrc` y no `~/.bash_profile`), por `OSTYPE` (`cygwin` en Git Bash, medido; `msys` en MSYS2) o por `uname -s` (`MINGW*`, `MSYS*`, `CYGWIN*`; `OSTYPE` puede venir del entorno): sale antes de ejecutar su script;
- lo mismo en la primera línea del shell persistente tras la inicialización, antes de ningún comando.

No se miran rutas como `/mnt/c` o `/c/Windows`: el bash de WSL en una distribución Linux es un Linux.

Los mensajes contienen siempre `Windows como destino no está soportado`. Empiezan por:

- `El servidor <destino> es Windows (OpenSSH for Windows) y …, tampoco con bash (Git Bash, MSYS2, Cygwin o el de WSL) … No se ejecutó nada.` (por la versión, con cualquier herramienta);
- `El servidor <destino> es Windows: su bash es de Git Bash, MSYS2 o Cygwin (OSTYPE cygwin o msys, o uname -s MINGW, MSYS o CYGWIN) … No se ejecutó la orden pedida ni nada del usuario: solo el shell del servidor que la lanza (con la parte de su perfil que ese shell lea) y la comprobación de native_ssh, que hay que hacer en el bash del servidor para saberlo.` (un sshd sin la versión de OpenSSH for Windows).

Aparte de native_ssh: en OpenSSH for Windows, un `DefaultShell` del registro que no existe deja fuera a todos los usuarios de ese servidor, también para ssh.

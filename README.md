# native_ssh

[English](README_EN.md)

Servidor MCP (*Model Context Protocol*) en .NET 10 compilado con Native AOT para trabajar en servidores Linux por SSH: un shell bash persistente por destino para los comandos y las escrituras, y canales `exec` aparte para las lecturas. Transporte stdio o HTTP (Streamable HTTP). El cliente SSH es la biblioteca SSH.NET, compilada desde el submódulo `externo/SSH.NET`, un fork propio publicado en [jcarrillo-dev/SSH.NET](https://github.com/jcarrillo-dev/SSH.NET) (ver [«Por qué un fork de SSH.NET»](docs/compilacion.md#por-qué-un-fork-de-sshnet)); no hace falta el cliente `ssh` de OpenSSH, aunque si está instalado se usa para leer su configuración (y sin él, el [modo solo lectura](docs/solo-lectura.md) pide además `NATIVE_SSH_CONFIG_SSH=none`).

native_ssh corre en Linux y en Windows (ver [«native_ssh en Windows»](docs/windows.md#7-native_ssh-en-windows)); el modo HTTP, solo en Linux y macOS. Los destinos son servidores Linux con bash: un servidor Windows como destino no está soportado y se rechaza con un mensaje que lo dice (ver [«Requisitos del servidor remoto»](docs/configuracion.md#2-requisitos-del-servidor-remoto)).

**Uso previsto:** administrar, diagnosticar y desplegar en servidores propios o en los que tengas autorización para hacerlo. native_ssh no da acceso a nada que tu cuenta SSH no tenga ya: usa tus credenciales y tus claves, no se conecta a un servidor que no esté en tu `known_hosts` y nunca añade claves por su cuenta.

## Cómo se ha hecho este proyecto

La primera versión (v1) la escribió a mano el autor: la estructura de carpetas y el código base. A partir de ahí, el código de native_ssh se ha escrito con IA, mejorándolo por iteraciones sobre esa base. La arquitectura, las decisiones de diseño y de seguridad y la revisión son humanas: cada cambio se decide, se revisa y se prueba (la suite pasa de 21 000 pruebas en Linux, contando las de contenedores, y se completa con máquinas virtuales) antes de entrar.

Es distinto de las bibliotecas [JCarrillo.AOT.*](https://github.com/jcarrillo-dev/JCarrillo.AOT.Core), donde el código lo escribe el autor. native_ssh es una herramienta: existe para facilitar el mantenimiento y el despliegue diarios de servidores asistidos por IA, y se publica por si le sirve a alguien más.

Los cambios de cada versión están en [CHANGELOG.md](CHANGELOG.md).

## Plataformas probadas

native_ssh está pensado para servidores Linux con bash.

**native_ssh como cliente** (la máquina donde corre el MCP):
- **Linux:** Arch (CachyOS) y contenedores Debian 13 y Ubuntu 26.04.
- **Windows:** Windows 11, con el cliente OpenSSH del sistema y también con Git for Windows (bash y su ssh) instalado, en los dos órdenes del `PATH`. Tiene sus particularidades: ver [«native_ssh en Windows»](docs/windows.md#7-native_ssh-en-windows).
- **macOS:** nunca se ha ejecutado, porque no hay hardware para probarlo, y nunca se ha generado un binario: solo se ha comprobado a mano, sin automatizar, que compila sin AOT (`osx-arm64`). Puede tener fallos y no hay paquete.

**Servidores destino.** En la suite, en contenedores: Debian 13, Alpine 3.24 (busybox; también uno sin bash), CentOS Stream 10 y UBI 9, y CentOS 7, Rocky 8 y Ubuntu 20.04 para las versiones antiguas de bash (4.2, 4.4 y 5.0). De uso puntual: un servidor Debian 13, Ubuntu 24.04 (uso real en solo lectura, sin suite) y Arch (el sshd local de la máquina del autor). Aparte de la suite, antes de publicar la 2.5: Ubuntu 26.04, con `sudo` y casi todas las utilidades básicas en Rust; y, en máquinas virtuales con su propio núcleo, Debian 11, AlmaLinux 8 y 9, Ubuntu 20.04 y 22.04 y CentOS 7 (todas las herramientas una vez, y las cancelaciones).

**Servidores Windows como destino:** aún no están soportados, tengan el shell que tengan (cmd, PowerShell o Git Bash): native_ssh los detecta y falla rápido sin ejecutar nada (comprobado contra Windows Server 2025 y Windows 11 con OpenSSH; ver [«Windows como destino: no soportado»](docs/windows.md#windows-como-destino-no-soportado)). Está previsto para una versión futura (ver [«Hoja de ruta»](docs/hoja-de-ruta.md#14-hoja-de-ruta)).

**Por qué estas.** En Linux se prueban a propósito tres familias, que son tres maneras distintas de distribuir el software: Arch, de actualización continua; Debian, estable y conservadora, con Ubuntu como derivada; y la de Red Hat, con CentOS Stream y UBI. Las tres se mantienen y corrigen sus propios fallos, así que native_ssh no tiene que rodearlos. Alpine, con busybox, es el extremo mínimo, y las versiones antiguas están por su bash.

**Por qué Windows 10 no.** Su soporte general terminó en octubre de 2025: desde entonces, en sus ediciones corrientes, Microsoft solo corrige fallos de seguridad, y solo a quien se apunta a su programa ampliado. No tiene sentido sacar actualizaciones de native_ssh para rodear fallos que el sistema ya no va a arreglar. Quien siga en él puede usar el paquete de Linux dentro de WSL2, que sí se mantiene: ver [«WSL2»](docs/windows.md#wsl2-el-binario-de-linux-desde-windows-también-para-windows-10).

## Descargas

Cada versión se publica en [Releases](https://github.com/jcarrillo-dev/native_ssh/releases) con seis paquetes, compilados por el workflow `.github/workflows/release.yml` al crear la etiqueta:

| Sistema | Normal (x86-64 base) | x86-64-v3 | x86-64-v4 |
|---|---|---|---|
| Linux x64 (glibc 2.34 o posterior) | `native_ssh-X.Y.Z-linux-x64.tar.gz` | `…-linux-x64-v3.tar.gz` | `…-linux-x64-v4.tar.gz` |
| Windows x64 | `native_ssh-X.Y.Z-win-x64.zip` | `…-win-x64-v3.zip` | `…-win-x64-v4.zip` |

Cada paquete lleva el binario, la skill (`skill-native-ssh/`), un `README.md` (en inglés, `README_EN.md`) con la instalación y el registro en el cliente MCP paso a paso, `LICENSE` y `THIRD-PARTY-NOTICES.md`.

**Cómo elegir.** Las tres variantes son el mismo programa; solo cambia el juego de instrucciones de la CPU para el que se compiló:
- **normal:** cualquier CPU x64 y cualquier máquina virtual. Es el de reserva y, ante la duda, el que conviene.
- **`-v3`:** AVX2, BMI1, BMI2, FMA, LZCNT, MOVBE y F16C: Intel desde Haswell (2013), AMD desde Excavator y todos los Zen.
- **`-v4`:** lo de v3 más AVX-512 (F, BW, CD, DQ y VL): AMD desde Zen 4 e Intel con AVX-512 (Xeon desde Skylake-SP, Ice Lake, Tiger Lake, Rocket Lake…; no los Core de 12.ª a 14.ª generación, que lo traen desactivado).

La ganancia de v3 y v4 es pequeña, porque native_ssh pasa casi todo el tiempo esperando a la red. En Linux, `/lib64/ld-linux-x86-64.so.2 --help | grep -E 'x86-64-v[34]'` dice qué niveles admite la CPU (`supported`). En cualquier sistema, basta con probar `NativeSsh --version`: si arranca, vale.

**Si la CPU no tiene las instrucciones**, el binario termina nada más arrancar (en Linux con SIGABRT, código 134; en Windows con `0xC0000602`) y escribe:

```
The required instruction sets are not supported by the current CPU.
```

En el cliente MCP solo se ve que el servidor no conecta. Se arregla cambiándolo por el de un nivel inferior, con la misma configuración. Las notas de cada Release dicen qué variantes se ejecutaron en el humo del runner y cuáles solo se compilaron, porque la CPU del runner no tenía sus instrucciones.

**Verificar la descarga.** Cada Release trae `SHA256SUMS` y una atestación de procedencia de GitHub (qué workflow y qué commit produjeron cada paquete). En la carpeta de la descarga:

```bash
sha256sum -c SHA256SUMS --ignore-missing
gh attestation verify native_ssh-X.Y.Z-linux-x64.tar.gz --repo jcarrillo-dev/native_ssh
```

En Windows, `Get-FileHash -Algorithm SHA256 .\native_ssh-X.Y.Z-win-x64.zip` da el hash que hay que comparar con su línea de `SHA256SUMS`; `gh attestation verify` funciona igual. En los dos sistemas, `gh` pide haber iniciado sesión (`gh auth login`).

La Release lleva además `SHA256SUMS.sig`, la firma de `SHA256SUMS` con la clave SSH del autor. La pública está en [`allowed_signers`](allowed_signers), que no va en la Release: descarga el archivo, no su página, a la misma carpeta. La misma clave está en <https://github.com/jcarrillo-dev.keys>. Con los tres archivos juntos:

```bash
ssh-keygen -Y verify -f allowed_signers -I native_ssh -n native_ssh -s SHA256SUMS.sig < SHA256SUMS
```

En PowerShell, `cmd /c "ssh-keygen -Y verify -f allowed_signers -I native_ssh -n native_ssh -s SHA256SUMS.sig < SHA256SUMS"`: no admite `<`, y una tubería (`|`) cambia los saltos de línea y la firma no casa.

La atestación dice de qué commit sale cada paquete; la firma, que el autor dio por buenas las sumas de `SHA256SUMS`: no mira el paquete, así que comprueba también su suma. Si alguien entra en su cuenta de GitHub, la atestación no protege, porque puede publicar con el mismo flujo; la firma sí, salvo que cambie también la clave: compárala con la que ya tuvieras.

**Instalar.** Descomprime el paquete para leer el README que lleva dentro: explica la instalación y el registro en el cliente, paso a paso. Sus órdenes usan el archivo comprimido: dalas en la carpeta donde lo has bajado, no en la descomprimida.

## Instalar la skill

La carpeta [`skill/native-ssh/`](skill/native-ssh/SKILL.md) es una skill que enseña al modelo a combinar las herramientas: qué lanzar en paralelo, cómo tratar salidas grandes, cómo esperar y qué hacer ante los rechazos. No sustituye a las descripciones de las herramientas, que siguen siendo su contrato. Sus temas (`temas/`) son los mismos textos que devuelve la herramienta `ssh_guide`, así que un cliente sin la skill también los tiene. Los paquetes de las Releases la llevan como `skill-native-ssh/`.

Estas órdenes son para un clon del repositorio, dadas en su carpeta raíz; si usas un paquete, su README las da con sus rutas. Las de copiar borran antes la de una versión anterior, si la hay: si no, `cp` metería la nueva dentro y el cliente seguiría leyendo la vieja. Si le habías cambiado algo, guárdalo antes.

- **Claude Code:** `ls skill/native-ssh/SKILL.md && rm -rf ~/.claude/skills/native-ssh && mkdir -p ~/.claude/skills && cp -r skill/native-ssh ~/.claude/skills/native-ssh`, para todos los proyectos. Para uno solo, en `.claude/skills/native-ssh` de ese proyecto.
- **Gemini CLI:** `gemini skills install ./skill/native-ssh` (con `--scope workspace`, solo para el proyecto actual), o directamente desde el repositorio: `gemini skills install https://github.com/jcarrillo-dev/native_ssh.git --path skill/native-ssh`.
- **agy (la CLI de Antigravity, de Google):** `ls skill/native-ssh/SKILL.md && rm -rf ~/.gemini/config/skills/native-ssh && mkdir -p ~/.gemini/config/skills && cp -r skill/native-ssh ~/.gemini/config/skills/native-ssh`.

Después, reinicia el cliente o abre una sesión nueva para que la descubra.

## Registro en un cliente MCP

En todos los ejemplos, pon la ruta absoluta de tu binario en lugar de `/ruta/NativeSsh`. Después, reinicia el cliente o abre una sesión nueva: las que ya estaban abiertas siguen sin native_ssh o con las variables de antes. Por stdio, con la CLI `claude` como ejemplo (con `--scope user`, para todos los proyectos; sin él, solo para el proyecto en que se ejecuta):

```bash
claude mcp add --scope user native_ssh -- /ruta/NativeSsh
```

Por HTTP, con un token en un fichero propio. La primera orden lo crea, si aún no lo hay. La segunda es el servidor y no termina: da la tercera en otro terminal, con él en marcha. Las variables de entorno, como `NATIVE_SSH_SOLO_LECTURA`, se le dan al servidor, no al registro. Si ya lo habías registrado, quítalo antes con `claude mcp remove native_ssh` (si fue sin `--scope user`, en el proyecto donde lo hiciste): si no, la tercera falla con `already exists` o, en ese proyecto, sigue valiendo el registro de antes.

```bash
(umask 077; mkdir -p ~/.config; [ -s ~/.config/native_ssh_token ] || head -c 32 /dev/urandom | base64 > ~/.config/native_ssh_token)
NATIVE_SSH_TOKEN_HTTP_FICHERO=~/.config/native_ssh_token /ruta/NativeSsh --http
claude mcp add --scope user --transport http native_ssh http://localhost:8722/mcp --header "Authorization: Bearer $(cat ~/.config/native_ssh_token)"
```

Con este registro el token queda en claro en la configuración que guarda el cliente y, mientras dura la orden, en su línea de órdenes (visible para cualquier usuario local mientras `/proc` no se monte con `hidepid`): protege ese fichero de configuración como el propio token.

Otros clientes MCP se configuran con un JSON `mcpServers` como este (p. ej. un `.mcp.json` de proyecto); el formato de una entrada HTTP varía de un cliente a otro:

```json
{
  "mcpServers": {
    "native_ssh": {
      "command": "/ruta/NativeSsh",
      "env": {
        "NATIVE_SSH_NIVEL_LOG": "Warning"
      }
    }
  }
}
```

## Responsabilidad

native_ssh es una herramienta: ejecuta lo que se le pide y responde solo de su funcionamiento y de sus garantías documentadas. Sus autores no se hacen responsables del uso que se le dé. Qué se ejecuta, en qué servidores y con qué permisos lo deciden quien la usa y el modelo al que se la da, y la responsabilidad de ese uso es suya, igual que con `ssh`, `bash` o cualquier otra herramienta. Se distribuye tal cual, sin garantías, con la licencia MIT. Los detalles de lo que protege y lo que no están en [Seguridad](docs/seguridad.md).

## Documentación

- [Herramientas](docs/herramientas.md): las 21 herramientas, sus parámetros y límites, la arquitectura de ejecución, la respuesta en dos bloques, `guardarSalida`, la entrada por terminal, el directorio de trabajo, la transferencia de archivos y los avisos de antipatrón.
- [Requisitos, credenciales y configuración](docs/configuracion.md): requisitos del servidor remoto, `~/.ssh/config`, credenciales y passphrase, variables de entorno, conexiones y límites.
- [Seguridad](docs/seguridad.md): qué promete native_ssh y qué no, verificación de identidad (`known_hosts`), seguridad y logs.
- [¿Por qué no…?](docs/por-que-no.md): por qué native_ssh no tiene listas de órdenes prohibidas, no vigila el shell del modelo ni guarda claves de host nuevas, por qué los textos que lee el modelo están en español y otras preguntas parecidas.
- [Avisar de una vulnerabilidad](SECURITY.md): cómo hacerlo en privado y qué versiones reciben arreglos.
- [Modo solo lectura](docs/solo-lectura.md): `NATIVE_SSH_SOLO_LECTURA` y `ssh_set_readonly`.
- [Modos de arranque y HTTP](docs/http.md): stdio, `--http` y `--http-unsecure`.
- [Windows](docs/windows.md): native_ssh en Windows y Windows como destino.
- [Compilación](docs/compilacion.md): compilar y publicar, compilar para tu CPU, compilación reproducible y por qué un fork de SSH.NET.
- [Pruebas](docs/pruebas.md): la suite, las pruebas de humo del binario y los microbenchmarks.
- [Estándar de código](docs/desarrollo.md): configuración compartida y directrices de desarrollo.
- [Limitaciones conocidas](docs/limitaciones.md).
- [Hoja de ruta](docs/hoja-de-ruta.md): líneas de optimización pendientes y planes.
- [CHANGELOG.md](CHANGELOG.md), [LICENSE](LICENSE) y [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

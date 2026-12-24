# Compilación

[English](compilacion_EN.md)

## 10. Compilación y pruebas

### Compilar y publicar

Requisitos: SDK de .NET 10 y el submódulo `externo/SSH.NET` inicializado. Para Native AOT en Linux, `clang` y las bibliotecas de desarrollo que pide .NET (`zlib`).

**El submódulo es un fork propio de SSH.NET**, publicado en [jcarrillo-dev/SSH.NET](https://github.com/jcarrillo-dev/SSH.NET) (rama `native-ssh-sec`; ver [«Por qué un fork de SSH.NET»](#por-qué-un-fork-de-sshnet)). `.gitmodules` apunta a él, así que basta con clonar con `--recurse-submodules` o inicializar el submódulo después. Necesita la historia completa del submódulo (no un clon superficial), porque SSH.NET calcula su versión con Nerdbank.GitVersioning a partir de ella. El SDK está fijado en `global.json`: 10.0.405 o un parche posterior de la banda 10.0.4xx. El 10.0.405 trae el runtime 10.0.16, el primero sin GHSA-jhxf-6qff-p2jg, y la banda 10.0.4xx es la que usa el workflow de Releases.

```bash
git clone --recurse-submodules https://github.com/jcarrillo-dev/native_ssh.git
cd native_ssh
# o, en un clon ya hecho: git submodule update --init
dotnet build native_ssh.slnx
dotnet publish native_ssh/native_ssh.csproj -c Release -r linux-x64 -o artefactos
```

`artefactos/NativeSsh` es el binario (unos 25 MB). Para Windows, `-r win-x64` (en una máquina Windows: Native AOT no compila de un sistema a otro). El build trata las advertencias como errores, comprueba el estilo del `.editorconfig` y falla si el ensamblado de un proyecto que no es de pruebas usa `System.Linq` (ver «Estándar de código»).

**Ficheros de bloqueo de NuGet.** Cada proyecto (`native_ssh`, `native_ssh.Test` y `native_ssh.Benchmarks`) versiona su `packages.lock.json`, con la versión exacta y el hash del contenido de cada paquete, también de los transitivos. El workflow de Releases restaura con `dotnet restore native_ssh/native_ssh.csproj --locked-mode` y compila con `--no-restore`: si un paquete no tiene la versión o el hash del bloqueo, la restauración falla (`NU1403` si cambia el hash, `NU1004` si cambian las dependencias). La restauración bloqueada va sin `-r`: el bloqueo de `native_ssh` tiene las secciones de los dos RID de las Releases (`RuntimeIdentifiers` = `linux-x64;win-x64` en el csproj), y con `-r` solo vería uno y fallaría.

Al cambiar la versión de un paquete (o el SDK, si cambia la versión del ILCompiler o de los runtime packs), los bloqueos se regeneran y se versionan junto con el cambio:

```bash
dotnet restore native_ssh.slnx --force-evaluate
git diff -- '*packages.lock.json'   # revisar qué paquetes y hashes cambian antes de hacer commit
```

Una compilación normal (`dotnet build`, `dotnet publish -r …`) no reescribe los bloqueos mientras las dependencias no cambien. Fuera de los bloqueos quedan los analizadores y herramientas de compilación privados del SSH.NET del submódulo (StyleCop, Meziantou, Nerdbank.GitVersioning y PolySharp), que el fork restaura con sus propias versiones fijas (`Directory.Packages.props`) pero sin `packages.lock.json`.

### Compilar para tu CPU

Desde el código fuente (ver [«Compilar y publicar»](#compilar-y-publicar)) se puede compilar para las instrucciones exactas de la CPU de la máquina que compila:

```bash
dotnet publish native_ssh/native_ssh.csproj -c Release -r linux-x64 -p:IlcInstructionSet=native -o artefactos
```

(en Windows, `-r win-x64`). **Ese binario solo sirve en esa CPU o en otra que tenga todas sus instrucciones**; en cualquier otra aborta al arrancar con «The required instruction sets are not supported by the current CPU.». No lo repartas a otras máquinas: para eso están los paquetes normal, `-v3` y `-v4`.

### Compilación reproducible

El mismo commit da el mismo binario de Linux, byte a byte, con estas condiciones: el mismo entorno de compilación que el workflow (contenedor Debian 12 por digest, SDK por sha512, paquetes de NuGet por `packages.lock.json`), un clon de GitHub (la URL del submódulo en `.git/config` entra en el binario por el SourceLink del PDB) y `ContinuousIntegrationBuild`, que el workflow activa por `GITHUB_ACTIONS` y en local se pide con `-p:NativeSshCompilacionReproducible=true` (o la variable de entorno `NativeSshCompilacionReproducible=true`). Con eso no importa la carpeta del clon ni la de la caché de NuGet. Hay que partir sin los `obj/` ni los `bin/` de otra compilación (los de `native_ssh` y los de `externo/SSH.NET/src/Renci.SshNet`): `dotnet publish` no recompila al cambiar de modo, y con los de una compilación normal, pedir el modo reproducible da otra vez el binario normal. `empaquetado/reproducir-linux.sh` lo hace todo en un contenedor y compara con los paquetes de una Release (las notas de cada Release traen el comando).

Sin `ContinuousIntegrationBuild`, la carpeta del clon entra en el PDB y, a través de él, en el binario AOT: además de `NativeSsh.dbg`, de su suma en `.gnu_debuglink` y del build-id, cambia buena parte de `.rodata`. Lo que queda fuera:
- **Paquetes de Debian:** el workflow los instala con `apt-get update`; si Debian 12 publica otra versión de clang, binutils o libc6-dev, el binario puede cambiar. `publicar-linux.sh` escribe las versiones usadas en el registro.
- **Windows:** se compila con la misma configuración, pero no se ha comprobado que una recompilación salga idéntica.
- **Analizadores del submódulo:** ver «Ficheros de bloqueo de NuGet».

### Por qué un fork de SSH.NET

El fork no busca quitarle mérito a [SSH.NET](https://github.com/sshnet/SSH.NET): es la base que hizo posible native_ssh, que gracias a ella no tuvo que escribir un cliente SSH desde cero.

Existe porque native_ssh usa la biblioteca de una forma poco habitual, que lleva a casos límite que un uso típico (conectar, ejecutar y desconectar) casi nunca toca: sesiones persistentes durante horas, muchos canales abiertos y cerrados en paralelo, cancelaciones frecuentes a mitad de operación, renegociación de claves bajo carga y servidores mínimos.

Lo que corrige o añade el fork sobre `develop` de SSH.NET (`b0d6c596`, `2026.0.2-prerelease`; rama `native-ssh-sec`; cada cambio con su prueba, salvo el `exec` con pseudoterminal, `SftpClient.WriteFile`, el `Dispose` concurrente del canal de un subsistema, la visibilidad entre hilos de las marcas de liberado de `ShellStream` y de `BaseClient` y de la marca de cancelación de `ConnectAsync`):
- **Renegociación de claves:** las dos correcciones que el fork introdujo sobre 2026.0.0 —aplicar la regla estricta de *strict-kex* solo en el intercambio inicial, como dice la especificación de OpenSSH (OpenSSH manda `SSH_MSG_IGNORE` al renegociar y 2026.0.0 cortaba la conexión), y no enviar mensajes ajenos al intercambio de claves una vez empezada una renegociación— ya las incorpora upstream desde #1823 (en `develop` y en la versión publicada 2026.0.1); el fork mantiene su implementación de `SendMessage` (una comprobación equivalente bajo el candado de escritura, con la espera fuera de él, y el mismo envío que upstream, separado en `SendMessageUnderWriteLock`) y las pruebas de ambos casos, que upstream no trae.
- **Cierre de canales:** nada después de `SSH_MSG_CHANNEL_CLOSE` (ni mensajes ni datos); dejar de esperar la ventana remota cuando el canal está cerrado; cerrar un canal cuya apertura se confirma después de que `Open` dejara de esperar; conservar el cupo de canales de la sesión hasta que el servidor cierra el canal.
- **Cierres que no se bloquean:** `Session.Dispose` no se queda esperando un envío que el servidor no acepta, el mensaje de desconexión se envía con un plazo, el canal se cierra fuera del cerrojo de `ShellStream` en `Dispose`, y `ShellStream` se cierra cuando se pierde la sesión; un cliente que dos hilos liberan a la vez se libera una sola vez, y ninguna de las dos llamadas falla (antes, la segunda podía fallar con `ObjectDisposedException`); la segunda no espera a que termine la primera, y hasta entonces el cliente no cuenta como liberado.
- **Secretos en memoria:** `ShellStream` pone a cero en su búfer de escritura los bytes ya enviados, para que lo escrito por el terminal (una contraseña de sudo con `ssh_input` y `secreto=true`) no se quede en memoria después de enviarlo, sin cruzarse con un `Dispose` desde otro hilo. El fork pone a cero también lo leído de los búferes de `ShellStream` y `PipeStream`, los datos de archivo de los búferes de SFTP (también en `DownloadFile` y en la copia de un `SftpFileStream`), cada paquete recibido en cuanto se procesa, lo que queda en el búfer de recepción de la sesión al reiniciarse y al liberarse, y la salida que nadie leyó al liberar un comando o, con `DisposeAndClear`, un shell, y guarda esos búferes en arrays fijados que el recolector no mueve (`PinnedArrayPool`). Con las credenciales, igual: `PasswordAuthenticationMethod` guarda la contraseña en un array fijado suyo y lo pone a cero al liberarse; `PrivateKeyFile`, sus lectores (OpenSSH, PKCS#1, PKCS#8, SSH.COM y PuTTY) y bcrypt ponen a cero lo que leen y derivan de la clave; las claves Ed25519 y ECDSA guardan su parte privada fijada y la ponen a cero al liberarse; y `PrivateKeyFile.FromFile` y `FromStream` aceptan la passphrase en UTF-8, para que no tenga que pasar por un string.
- **Cancelación y rechazos:** `ConnectAsync` atiende su cancelación durante el *handshake*, y lo que falla con el token ya cancelado sale como cancelación (`OperationCanceledException`, con el fallo dentro): `Socket.ConnectAsync` cancelado justo al terminar el connect lanza `SocketException` (`OperationAborted`) en Linux, y quien cuenta las conexiones fallidas contaba su propia cancelación como un fallo del servidor; salvo un fallo que el servidor ya decidió (la clave del host, unos algoritmos sin ninguno en común, la autenticación rechazada, su `SSH_MSG_DISCONNECT`), que sale tal cual aunque el token se cancele a la vez; una petición `exec` rechazada falla al momento (antes se esperaba indefinidamente), con excepciones propias para el `exec` rechazado y para un canal que no se pudo abrir.
- **`exec` con pseudoterminal.**
- **SFTP sobre la sesión ya abierta** (para `ssh_upload_file` y `ssh_download_file`): un canal sftp sobre la sesión de un cliente ya conectado, sin conexión ni autenticación nuevas (`SftpClient.OpenOnSessionOf`; liberarlo cierra solo su canal); escritura sftp en un desplazamiento de un archivo existente con peticiones en tubería (`SftpClient.WriteFile`); la lectura sftp de un tramo de un archivo, con sus lecturas en vuelo desde el principio (hasta 100) y ninguna más allá de su final (`SftpClient.ReadFile`; una respuesta con más datos de los pedidos hace fallar la lectura); una excepción propia cuando el servidor no arranca el subsistema (`SshSubsystemRequestRejectedException`); y desconectar el canal de un subsistema despierta las operaciones que esperaban al servidor, también con un `Dispose` concurrente (antes, una lectura sftp cortada a mitad podía esperar para siempre).
- **Texto del servidor en los errores:** los nombres y textos del servidor que citan sus errores van escapados y recortados: los algoritmos que ofrece cuando ninguno coincide con los del cliente, su versión, la descripción con que cierra la conexión, el tipo y los nombres de una clave o de un certificado, los nombres de extensiones y atributos de sftp, un tipo de canal, un nombre de servicio y los métodos de autenticación que admite. Antes de comprobar la clave del host, cualquiera en medio podía partir esos mensajes en líneas, mandar secuencias del terminal o escribir frases suyas dentro de ellos. Lo mismo el texto de un error de sftp o de scp y la pregunta de una autenticación keyboard-interactive que la aplicación dejó sin contestar, que el servidor manda ya comprobada su clave. El texto de un error de sftp y la descripción con que el servidor cierra la conexión van además en la excepción tal como llegaron (`SftpException.ServerErrorMessage` y `SshConnectionException.DisconnectDescription`): native_ssh los cita desde ahí, tapados, acotados y escapados por él, porque el escape y el corte de la biblioteca, anteriores al tapado, dejaban irreconocible un secreto de `ssh_input`. Por lo mismo, el nombre de la señal de `exit-signal` llega sin escapar y con todos sus bytes: decodificado como UTF-8, y cada byte que no lo es como el carácter de su valor (antes, decodificado como ASCII, cada byte que no lo era salía «?»).
- **Certificados de host:** el certificado de una clave de host solo se acepta como pide PROTOCOL.certkeys: un certificado de host, sin opciones críticas, antes de su hora «valid before» (que ya no cuenta como válida) y firmado por una CA cuya clave no es a su vez un certificado. native_ssh no negocia certificados de host.
- **Claves cifradas sin passphrase:** una clave PKCS#8 cifrada que se abre sin passphrase falla con `SshPassPhraseNullOrEmptyException`, como los demás formatos (antes, con el error de descifrado de BouncyCastle, «pad block corrupted»).

Además, el fork no usa el analizador SonarAnalyzer.CSharp de upstream, por su licencia (SONAR Source-Available License v1.0, que no es de código abierto); StyleCop.Analyzers, Meziantou.Analyzer y los analizadores de .NET siguen activos.

Las demás correcciones se propondrán a SSH.NET, para que entren en el paquete oficial y el fork deje de ser necesario mientras native_ssh use SSH.NET (ver [«Hoja de ruta»](hoja-de-ruta.md#14-hoja-de-ruta)).

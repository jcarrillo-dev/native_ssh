using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using NativeSsh.Configuracion;
using NativeSsh.Seguridad;
using NativeSsh.Seguridad.Permisos;
using NativeSsh.Sistema;
using Renci.SshNet;
using Renci.SshNet.Common;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using NativeSsh.Buffers;
using NativeSsh.Transporte;
using Renci.SshNet.Messages.Transport;
// El SDK Web importa Microsoft.AspNetCore.Http (usings implícitos), que también define ConnectionInfo.
using ConnectionInfo = Renci.SshNet.ConnectionInfo;

namespace NativeSsh.Ssh
{
    // Claves privadas (CI3): las de destino.Identidades (IdentityFile de la configuración de ssh) o, si no las hay, las de
    // NATIVE_SSH_IDENTIDADES. Una clave cifrada se abre con la passphrase de NATIVE_SSH_PASSPHRASE o del fichero de
    // NATIVE_SSH_PASSPHRASE_FICHERO (con las mismas comprobaciones que el del token HTTP: FicheroSecreto), nunca con algo que
    // venga del cliente. Ninguna aparece en un mensaje ni en el log. La de la variable se lee al arrancar y queda en la
    // configuración; la del fichero solo se lee cuando hace falta (una clave sin cifrar no la necesita), no se guarda ni
    // pasa por un string: va en UTF-8 a SSH.NET (FicheroSecreto, SecretoLeido), en arrays fijados que se ponen a cero, y
    // SSH.NET pone a cero lo que deriva de ella y lo que lee de la clave. Los métodos de autenticación se liberan al terminar de conectar: el de la contraseña pone a cero su
    // copia. Cada clave abierta se guarda por su ruta y se reutiliza. La que no se pudo abrir se reintenta cuando
    // cambia su fichero o el de la passphrase (fecha, tamaño o permisos): arreglarla no exige reiniciar native_ssh, y
    // mientras nada cambie su motivo se repite sin volver a abrirla (bcrypt cuesta casi un segundo) ni a avisar en el
    // log. Las claves se abren fuera del candado: una lenta no retiene las conexiones a otros destinos.
    // Una clave que otros usuarios de la máquina pueden leer no se usa (PermisosArchivo, SEC): se mira en cada conexión,
    // antes que nada, también si ya estaba abierta; su motivo va al error de autenticación y, la primera vez, al log.
    // permisos: la comprobación de los permisos locales (por defecto la del sistema; las pruebas ponen la suya).
    public sealed class FabricaConexionSsh(OpcionesNativeSsh opciones, VerificadorHostConocido verificador, ILogger<FabricaConexionSsh> logger, PermisosArchivo? permisos = null) : IFabricaConexion, IDisposable
    {
        private readonly PermisosArchivo _permisos = permisos ?? new PermisosArchivo();

        // Para las pruebas: se llama justo antes de abrir una clave que no estaba abierta (ya comprobados sus permisos).
        internal Action<string>? AntesDeAbrirParaPruebas { get; init; }

        // Para las pruebas: en lugar de conectar con SSH.NET (SshClient.ConnectAsync), lo que se le pida con el cliente ya
        // preparado (con su HostKeyReceived suscrito) y el token de la conexión: el fallo que daría la biblioteca.
        internal Func<SshClient, CancellationToken, Task>? ConectarParaPruebas { get; init; }
        public const string VariablePassphrase = VariablesSecretas.Passphrase;
        public const string VariableFicheroPassphrase = "NATIVE_SSH_PASSPHRASE_FICHERO";

        private static readonly DescripcionSecreto DescripcionPassphrase = new("de la passphrase de las claves", "la passphrase", "una passphrase", VariableFicheroPassphrase, VariablePassphrase);

        private readonly Lock _candado = new();
        private readonly Dictionary<string, PrivateKeyFile> _claves = new(StringComparer.Ordinal);
        private readonly Dictionary<string, FalloClave> _fallos = new(StringComparer.Ordinal);

        // Claves rechazadas por sus permisos de las que ya se avisó en el log (se vuelve a avisar si se arreglan y se abren).
        private readonly HashSet<string> _abiertasAvisadas = new(StringComparer.Ordinal);

        // Lo que identifica una versión de un fichero sin leerlo: si cambia, se vuelve a intentar.
        private readonly record struct FirmaFichero(DateTime Modificacion, long Longitud, int Permisos);

        private sealed record FalloClave(FirmaFichero Clave, FirmaFichero? Passphrase, string Motivo);

        // Lo que se corta porque quien conecta canceló es una cancelación, venga como venga: Socket.ConnectAsync de .NET cancelado
        // justo cuando termina el connect lanza SocketException (OperationAborted) y no OperationCanceledException (en el fork,
        // la conexión ya lo da como cancelación; aquí, también lo de fuera de SSH.NET: la resolución del nombre, las claves). Quien
        // conecta cuenta los fallos para esperar antes de volver a intentarlo (LimitadorConexiones), y contaba su propia
        // cancelación como un fallo del servidor: la llamada siguiente salía «retenida localmente». Lo que dice native_ssh
        // (NativeSshException: la clave del host, la autenticación) y lo que el servidor ya decidió (el texto con que cerró, unos
        // algoritmos sin ninguno en común: IsRechazoDecidido) son un resultado y se conservan. La excepción que la cortó va dentro.
        public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) => ConectarAsync(destino, secretos: null, cancellationToken);

        // secretos: los de la sesión que conecta (una reconexión puede tenerlos), para taparlos en lo que cite del servidor antes
        // de escaparlo (el tipo de su clave, los algoritmos que anuncia); sin ellos, solo los de la llamada (ContextoTapado).
        public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, SecretosSesion? secretos, CancellationToken cancellationToken)
        {
            try
            {
                return await ConectarSinCancelarAsync(destino, secretos, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OperationCanceledException && !IsRechazoDecidido(ex))
            {
                DepuracionInterna.Escribir($"conexión a {destino.Clave} cortada por la cancelación: {ex.GetType().Name}: {ex.Message}");
                throw new OperationCanceledException($"Se canceló la conexión con {destino.Clave}.", ex, cancellationToken);
            }
        }

        private async Task<IConexionSsh> ConectarSinCancelarAsync(DestinoSsh destino, SecretosSesion? secretos, CancellationToken cancellationToken)
        {
            DepuracionInterna.Escribir($"destino={destino.Clave} identidades={(destino.Identidades is null ? "(NATIVE_SSH_IDENTIDADES)" : string.Join(", ", destino.Identidades))} conContrasena={opciones.Contrasena is { Length: > 0 }}");
            AuthenticationMethod[] metodos = CrearMetodos(destino, cancellationToken, out string origen, out string detalle);
            try
            {
                // El servidor se resuelve aquí y SSH.NET recibe la dirección ya resuelta (un literal, que no vuelve a preguntar
                // al DNS): la dirección de cada intento es exactamente el extremo remoto del socket (IConexionSsh.DireccionRemota,
                // que el modo solo lectura compara con sus entradas aunque el nombre pase después a apuntar a otra máquina). Se
                // prueban en el orden del resolutor, como hacía SSH.NET con el nombre (DnsEndPoint): si una no acepta la conexión
                // TCP (SocketException), la siguiente; cualquier otro fallo (clave del host, autenticación, plazo) termina ahí.
                // El known_hosts se sigue comprobando por el nombre del destino.
                IPAddress[] direcciones = await ResolverServidorAsync(destino.Servidor, cancellationToken).ConfigureAwait(false);
                DepuracionInterna.Escribir($"{destino.Servidor} resuelto a {string.Join(", ", (object[])direcciones)}");
                for (int i = 0; ; i++)
                {
                    bool isUltima = i == direcciones.Length - 1;
                    try
                    {
                        return await ConectarADireccionAsync(destino, direcciones[i], metodos, origen, detalle, secretos, cancellationToken).ConfigureAwait(false);
                    }
                    // Con el token ya cancelado, el intento siguiente sale en el acto como cancelación (SshClient.ConnectAsync lo mira
                    // antes de nada), sin tocar la red.
                    catch (SocketException ex) when (!isUltima)
                    {
                        // Flujo normal: esa dirección no acepta la conexión: la siguiente.
                        DepuracionInterna.Escribir($"{direcciones[i]} no acepta la conexión, se prueba la siguiente: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
            finally
            {
                // SSH.NET los usa solo al autenticar, y aquí ya terminó (bien o mal) con todas las direcciones: el de la
                // contraseña pone a cero su copia (sigue en OpcionesNativeSsh para la conexión siguiente). Liberar el de las
                // claves no libera las claves, que siguen guardadas en _claves.
                foreach (AuthenticationMethod metodo in metodos)
                    metodo.Dispose();
            }
        }

        // Un literal se usa tal cual (IPv6 con zona incluida); un nombre, con el resolutor del sistema (DNS o /etc/hosts), como
        // lo resolvía SSH.NET: si no se resuelve, la SocketException de siempre.
        private static async Task<IPAddress[]> ResolverServidorAsync(string servidor, CancellationToken cancellationToken)
        {
            if (IPAddress.TryParse(servidor, out IPAddress? literal))
                return [literal];

            IPAddress[] direcciones = await Dns.GetHostAddressesAsync(servidor, cancellationToken).ConfigureAwait(false);
            return direcciones.Length > 0 ? direcciones : throw new SocketException((int)SocketError.HostNotFound);
        }

        private async Task<IConexionSsh> ConectarADireccionAsync(DestinoSsh destino, IPAddress direccion, AuthenticationMethod[] metodos, string origen, string detalle, SecretosSesion? secretos, CancellationToken cancellationToken)
        {
            // Sin plazo propio de SSH.NET para el handshake: lo cumple quien conecta (SesionShell.ConectarAsync, TimeoutConexion), y
            // su token, al vencer, corta cada paso (cierra el socket). Con el mismo plazo aquí, los dos temporizadores arrancaban casi
            // a la vez y, cuando ganaba el de SSH.NET, el error era «Connection has timed out.» en lugar de «Tiempo agotado
            // conectando a … (N s).» (3 de 300 por el AOT contra un servidor que no contesta). Tras conectar, ConexionSshNet lo deja
            // también infinito.
            ConnectionInfo info = new(direccion.ToString(), destino.Puerto, destino.Usuario, metodos)
            {
                Timeout = Timeout.InfiniteTimeSpan,
                RetryAttempts = 1
            };
            // Un known_hosts que otros pueden modificar no se rechaza: se avisa (log la primera vez y ssh_status).
            _permisos.RevisarKnownHosts(verificador.Rutas, logger, cancellationToken);
            HashSet<string> tiposConocidos = verificador.ObtenerTiposClave(destino.Servidor, destino.Puerto);
            FiltrarAlgoritmosDebiles(info);
            FiltrarAlgoritmosHost(info, tiposConocidos);
            SshClient cliente = new(info) { KeepAliveInterval = opciones.IntervaloKeepAlive };

            string? rechazoHost = null;
            string? huellaAceptada = null;
            cliente.HostKeyReceived += (_, e) =>
            {
                string tipo = VerificadorHostConocido.LeerTipo(e.HostKey) ?? e.HostKeyName;
                ResultadoHostEnum resultado = verificador.Verificar(destino.Servidor, destino.Puerto, tipo, e.HostKey);
                e.CanTrust = resultado == ResultadoHostEnum.Conocido;
                if (e.CanTrust)
                    huellaAceptada = $"{tipo} SHA256:{e.FingerPrintSHA256}";
                if (!e.CanTrust)
                    rechazoHost = DescribirRechazo(destino, resultado, tipo, e.FingerPrintSHA256, verificador.Rutas, secretos);
            };

            try
            {
                await (ConectarParaPruebas is { } conectar ? conectar(cliente, cancellationToken) : cliente.ConnectAsync(cancellationToken)).ConfigureAwait(false);
                logger.Conectado(destino.Clave);
                return new ConexionSshNet(cliente, direccion, huellaAceptada);
            }
            catch (Exception ex)
            {
                DepuracionInterna.Escribir($"conexión a {direccion} fallida (rechazoHost={rechazoHost ?? "-"}): {ex.GetType().Name}: {ex.Message}");
                cliente.Dispose();
                // Un rechazo ya decidido que SSH.NET da dentro de una cancelación (o de su plazo) es ese rechazo: se decide con él,
                // no con la cancelación de fuera, y la excepción de la biblioteca no sale dentro de otra (CausaDecidida).
                Exception causa = CausaDecidida(ex);
                // La descripción con que el servidor cerró la conexión sale tal como llegó (TextoServidorSshNet), también dentro.
                Exception? traducida = TextoServidorSshNet.Traducida(causa);
                if (rechazoHost is not null)
                    throw new NativeSshException(rechazoHost, traducida ?? causa);
                // La fase de la clave del host que falla antes de compararla (ningún tipo guardado que ofrezca el servidor, una
                // firma que no casa): también con el texto de siempre, no con el crudo de SSH.NET.
                if (DescribirFalloClaveHost(destino, causa, tiposConocidos, verificador.Rutas, secretos) is { } fallo)
                    throw new NativeSshException(fallo, causa);
                if (causa is SshAuthenticationException)
                    throw new NativeSshException($"Autenticación rechazada en {destino.Clave} ({causa.Message}). Revisa {origen} o NATIVE_SSH_PASSWORD.{detalle}", causa);
                if (traducida is not null)
                    throw traducida;
                if (!ReferenceEquals(causa, ex))
                    ExceptionDispatchInfo.Throw(causa);
                throw;
            }
        }

        public void Dispose()
        {
            lock (_candado)
            {
                foreach (PrivateKeyFile clave in _claves.Values)
                    clave.Dispose();
                _claves.Clear();
                _fallos.Clear();
            }
        }

        // Los métodos de autenticación del destino (clave y contraseña), con el origen de las claves y los motivos de las que
        // no se pudieron cargar (detalle) para los mensajes de error; lanza si no hay ninguno. Síncrono, antes del primer
        // await de ConectarAsync: las claves y los motivos van en listas rentadas (con try/finally, porque se pasan por ref).
        private AuthenticationMethod[] CrearMetodos(DestinoSsh destino, CancellationToken token, out string origen, out string detalle)
        {
            bool isDeConfiguracion = destino.Identidades is not null;
            string[] rutas = destino.Identidades ?? opciones.RutasIdentidad;
            origen = isDeConfiguracion ? "IdentityFile de la configuración de ssh" : "NATIVE_SSH_IDENTIDADES";
            using PooledListRef<AuthenticationMethod> metodos = new();
            PooledListRef<PrivateKeyFile> claves = new();
            PooledListRef<string> motivos = new();
            try
            {
                CargarClaves(rutas, ref claves, ref motivos, token);
                if (claves.Tamaño > 0)
                    metodos.Add(new PrivateKeyAuthenticationMethod(destino.Usuario, [.. claves.Span]));
                detalle = motivos.Tamaño == 0 ? "" : $" {string.Join(" ", motivos.Span)}";
            }
            finally
            {
                motivos.Dispose();
                claves.Dispose();
            }

            if (opciones.Contrasena is { Length: > 0 } contrasena)
                metodos.Add(new PasswordAuthenticationMethod(destino.Usuario, contrasena));
            // Sin credenciales no se toca la red: el fallo no cuenta en el limitador de conexiones (IsAntesDeLaRed).
            return metodos.Tamaño == 0
                ? throw new NativeSshException($"No hay credenciales para {destino.Clave}: ninguna clave de {origen} ({string.Join(", ", rutas)}) se pudo cargar y NATIVE_SSH_PASSWORD no está definida.{detalle}") { IsAntesDeLaRed = true }
                : metodos.Span.ToArray();
        }

        // Ruta fría (una vez por conexión). Una ruta que no existe se salta en silencio, como hace ssh con las claves por
        // defecto; una que existe y no se pudo abrir deja su motivo (una frase con la ruta) en motivos y un aviso en el log.
        // Las cargadas se añaden a 'claves', en el orden de 'rutas'.
        internal void CargarClaves(scoped ReadOnlySpan<string> rutas, scoped ref PooledListRef<PrivateKeyFile> claves, scoped ref PooledListRef<string> motivos, CancellationToken token = default)
        {
            foreach (string ruta in rutas)
            {
                // La firma, antes de comprobar los permisos: si al abrirla ya no es la misma, lo comprobado no es lo abierto.
                FirmaFichero firmaClave = Firmar(ruta);
                if (_permisos.DescribirClaveAbierta(ruta, token) is { } abierta)
                {
                    string fraseAbierta = $"La clave {ruta} no se pudo cargar: {abierta}";
                    bool isPrimeraVez;
                    lock (_candado)
                        isPrimeraVez = _abiertasAvisadas.Add(ruta);
                    if (isPrimeraVez)
                        logger.ClaveNoCargada(ruta, abierta);
                    motivos.Add(fraseAbierta);
                    continue;
                }

                FalloClave? fallo;
                lock (_candado)
                {
                    _ = _abiertasAvisadas.Remove(ruta);
                    if (_claves.TryGetValue(ruta, out PrivateKeyFile? guardada))
                    {
                        claves.Add(guardada);
                        continue;
                    }

                    _ = _fallos.TryGetValue(ruta, out fallo);
                }

                if (!File.Exists(ruta))
                {
                    // Flujo normal, como ssh con las claves por defecto: una ruta que no existe se salta.
                    DepuracionInterna.Escribir($"la clave {ruta} no existe: se salta");
                    continue;
                }

                // Firmas tomadas antes de abrir: si el fichero cambia mientras tanto, la siguiente conexión lo reintenta.
                FirmaFichero? firmaPassphrase = opciones.FicheroPassphrase is { Length: > 0 } fichero ? Firmar(fichero) : null;
                if (fallo is not null && fallo.Clave == firmaClave && fallo.Passphrase == firmaPassphrase)
                {
                    motivos.Add(fallo.Motivo);
                    continue;
                }

                AntesDeAbrirParaPruebas?.Invoke(ruta);
                if (TryAbrirClave(ruta, out PrivateKeyFile? clave, out string? motivo))
                {
                    // SSH.NET la abre por su ruta después de comprobarla: si entre medias cambió (fecha, tamaño o permisos), no
                    // se usa ahora (ni se guarda el fallo) y la siguiente conexión la vuelve a comprobar. Abrirla una sola vez
                    // por su descriptor queda para el cliente propio de la v3.
                    if (Firmar(ruta) == firmaClave)
                    {
                        claves.Add(Guardar(ruta, clave));
                        continue;
                    }

                    clave.Dispose();
                    motivos.Add($"La clave {ruta} no se pudo cargar: cambió mientras se comprobaban sus permisos y se abría (su fecha, su tamaño o sus permisos), así que no se usa en esta conexión; la siguiente la vuelve a comprobar.");
                    continue;
                }

                string frase = $"La clave {ruta} no se pudo cargar: {motivo}";
                lock (_candado)
                    _fallos[ruta] = new FalloClave(firmaClave, firmaPassphrase, frase);
                logger.ClaveNoCargada(ruta, motivo);
                motivos.Add(frase);
            }
        }

        // Otra conexión pudo abrir la misma clave a la vez: se queda la primera guardada.
        private PrivateKeyFile Guardar(string ruta, PrivateKeyFile clave)
        {
            lock (_candado)
            {
                _ = _fallos.Remove(ruta);
                if (_claves.TryAdd(ruta, clave))
                    return clave;

                clave.Dispose();
                return _claves[ruta];
            }
        }

        // Fecha de modificación, tamaño y permisos; si no se puede leer, una firma vacía (el fallo se repite hasta que se
        // pueda y cambie).
        private static FirmaFichero Firmar(string ruta)
        {
            try
            {
                FileInfo info = new(ruta);
                return info.Exists ? new FirmaFichero(info.LastWriteTimeUtc, info.Length, OperatingSystem.IsWindows() ? 0 : (int)info.UnixFileMode) : default;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Flujo normal: sin poder leerla, una firma vacía; el fallo de abrir la clave dirá la causa.
                DepuracionInterna.Escribir($"no se pudo firmar {ruta}: {ex.GetType().Name}: {ex.Message}");
                return default;
            }
        }

        // Primero sin passphrase: si la clave no está cifrada, la passphrase ni se lee. Cifrada se reconoce por la excepción
        // de SSH.NET (OpenSSH, PEM, PKCS#8, PuTTY, SSH.COM) o, si SSH.NET falla por otra causa, por la cabecera del fichero.
        // Por la cabecera no se distingue una clave cifrada de una dañada que la lleve: el motivo lleva entonces el error de
        // SSH.NET al abrirla sin passphrase, que es la causa si está dañada.
        private bool TryAbrirClave(string ruta, [NotNullWhen(true)] out PrivateKeyFile? clave, [NotNullWhen(false)] out string? motivo)
        {
            DepuracionInterna.Escribir($"ruta={ruta}");
            clave = null;
            string? sinPassphrase;
            try
            {
                clave = new PrivateKeyFile(ruta);
                motivo = null;
                return true;
            }
            catch (Exception ex) when (ex is not SshPassPhraseNullOrEmptyException && !IsCabeceraCifrada(ruta))
            {
                DepuracionInterna.Escribir($"no se pudo abrir y no está cifrada: {ex.GetType().Name}: {ex.Message}");
                motivo = ex.Message;
                return false;
            }
            catch (SshPassPhraseNullOrEmptyException ex)
            {
                // Flujo normal: cifrada (SSH.NET lo dice): se abre con la passphrase configurada.
                DepuracionInterna.Escribir($"cifrada, según SSH.NET: {ex.GetType().Name}: {ex.Message}");
                sinPassphrase = null;
            }
            catch (Exception ex)
            {
                // Cifrada según su cabecera, sin que SSH.NET lo diga, o dañada con una cabecera de cifrada: se intenta con la
                // passphrase y el motivo, si no abre, lleva este error.
                DepuracionInterna.Escribir($"cifrada según su cabecera, o dañada: {ex.GetType().Name}: {ex.Message}");
                sinPassphrase = ex.Message;
            }

            string danada = sinPassphrase is null ? string.Empty : $" (o está dañada: sin passphrase, SSH.NET dijo «{sinPassphrase}»)";
            if (!TryObtenerPassphrase(out SecretoLeido? passphrase, out string? origen, out string? error))
            {
                motivo = $"está cifrada con passphrase{danada} y {error}";
                return false;
            }

            using SecretoLeido passphraseUsada = passphrase;
            try
            {
                clave = PrivateKeyFile.FromFile(ruta, passphraseUsada.Bytes);
                motivo = null;
                return true;
            }
            catch (Exception ex)
            {
                DepuracionInterna.Escribir($"la passphrase de {origen} no la abre: {ex.GetType().Name}: {ex.Message}");
                motivo = $"está cifrada y la passphrase de {origen} no la abre: es incorrecta o el cifrado de la clave no está admitido ({ex.Message}){danada}.";
                return false;
            }
        }

        private static bool IsCabeceraCifrada(string ruta)
        {
            try
            {
                using StreamReader lector = new(ruta);
                for (int i = 0; i < 3 && lector.ReadLine() is { } linea; i++)
                    if (linea.Contains("ENCRYPTED", StringComparison.Ordinal))
                        return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Flujo normal: sin poder leer la cabecera no se toma por cifrada; el motivo es el error de SSH.NET.
                DepuracionInterna.Escribir($"no se pudo leer la cabecera de {ruta}: {ex.GetType().Name}: {ex.Message}");
                return false;
            }

            return false;
        }

        // error: el resto de la frase «La clave X no se pudo cargar: está cifrada con passphrase y …». La passphrase, en UTF-8
        // y en arrays fijados que quien la usa pone a cero al liberarla.
        private bool TryObtenerPassphrase([NotNullWhen(true)] out SecretoLeido? passphrase, [NotNullWhen(true)] out string? origen, [NotNullWhen(false)] out string? error)
        {
            passphrase = null;
            origen = null;
            bool hasValor = opciones.Passphrase is { Length: > 0 };
            bool hasFichero = opciones.FicheroPassphrase is { Length: > 0 };
            if (hasValor && hasFichero)
            {
                error = $"hay dos configuradas: define solo una de {VariablePassphrase} o {VariableFicheroPassphrase}.";
                return false;
            }

            if (!hasValor && !hasFichero)
            {
                error = $"no hay ninguna configurada: define {VariableFicheroPassphrase} (solo en Linux) con la ruta de un fichero que la contenga y que solo pueda leer su dueño (chmod 600), o {VariablePassphrase}. native_ssh no la pide ni la acepta en las herramientas.";
                return false;
            }

            if (hasValor)
            {
                // La de la variable ya es un string (en OpcionesNativeSsh): su UTF-8, como el del fichero.
                passphrase = SecretoLeido.Desde(opciones.Passphrase!);
                origen = VariablePassphrase;
                error = null;
                return true;
            }

            SecretoLeido? leida = null;
            string? errorFichero = $"{VariableFicheroPassphrase} solo se admite en Linux: en este sistema usa {VariablePassphrase}.";
            bool isLeida = !OperatingSystem.IsWindows() && FicheroSecreto.TryLeer(opciones.FicheroPassphrase!, OperatingSystem.IsLinux() ? InteropLinux.UsuarioEfectivo() : 0, DescripcionPassphrase, out leida, out errorFichero);
            if (!isLeida || leida is null)
            {
                error = $"no se pudo leer: {errorFichero}";
                return false;
            }

            // Ya sin los saltos finales: un salto en medio son varias líneas, no una passphrase (ssh-keygen la pide en una).
            if (leida.Caracteres.ContainsAny('\n', '\r'))
            {
                leida.Dispose();
                error = $"no se pudo leer: El fichero {DescripcionPassphrase.Del} ({opciones.FicheroPassphrase}) tiene varias líneas: debe contener solo la passphrase, en una línea.";
                return false;
            }

            passphrase = leida;
            origen = $"{VariableFicheroPassphrase} ({opciones.FicheroPassphrase})";
            error = null;
            return true;
        }

        // La clave del host la guarda o la actualiza siempre el usuario, nunca el cliente: aunque diga que comprobó la huella, el
        // cliente no puede saber si la comprobó contra la buena. Con varios known_hosts, la que falta no está en ninguno y basta
        // con guardarla en uno.
        // secretos: los de la sesión que conecta, tapados antes de escapar lo que cita del servidor (EscaparDelServidor).
        internal static string DescribirRechazo(DestinoSsh destino, ResultadoHostEnum resultado, string tipo, string huella, string[] rutas, SecretosSesion? secretos = null)
        {
            // El tipo de la clave: el nombre que lee VerificadorHostConocido.LeerTipo de la clave que da HostKeyReceived, que el fork
            // recodifica con el nombre negociado (KeyHostAlgorithm), no con el que traía el blob del servidor; en el fallo de la
            // fase de la clave, los tipos guardados en known_hosts. Hoy no lleva texto libre del servidor: va tapado y escapado como
            // el demás texto del servidor en los errores por si la biblioteca cambiara cómo lo da (antes iba tal cual).
            tipo = EscaparDelServidor(tipo, secretos);
            string archivos = string.Join(", ", rutas);
            bool isVarios = rutas.Length > 1;
            string puerto = destino.Puerto == DestinoSsh.PuertoPorDefecto ? "" : $"-p {destino.Puerto} ";
            return resultado switch
            {
                ResultadoHostEnum.ClaveDistinta => $"La clave {tipo} de {destino.Servidor} (SHA256:{huella}) NO coincide con la guardada en {archivos}. Posible suplantación: no se ha conectado. Díselo al usuario: si el cambio es legítimo, es él quien debe comprobar la huella nueva y actualizar known_hosts (no lo actualices tú); no desactives la comprobación de la clave del host.",
                ResultadoHostEnum.Revocado => $"La clave {tipo} de {destino.Servidor} (SHA256:{huella}) está marcada como @revoked en {archivos}. No se ha conectado.",
                ResultadoHostEnum.Desconocido => $"{destino.ServidorEscrito}:{destino.Puerto} no está en {(isVarios ? $"ninguno de estos known_hosts: {archivos}" : archivos)} (clave {tipo} SHA256:{huella}): no se ha conectado, porque native_ssh no acepta claves de host nuevas (ni certificados de host: una línea @cert-authority no cuenta). Pide al usuario que compruebe esa huella y la guarde él en {(isVarios ? "uno de ellos" : archivos)} (p. ej. conectándose una vez a mano con 'ssh {puerto}{destino.Usuario}@{destino.Servidor}', que la guarda en el known_hosts de su usuario: si no es {(isVarios ? "ninguno de ellos" : "ese fichero")}, hay que copiarla). No la añadas tú, ni aunque el usuario diga que ya la comprobó: la guarda el usuario; y no desactives la comprobación de la clave del host.",
                ResultadoHostEnum.TipoNoGuardado => $"{destino.ServidorEscrito}:{destino.Puerto} no ofrece ninguna clave de host de los tipos guardados para él en {archivos} ({tipo}): no se ha conectado (SSH.NET: {huella}). Puede que el servidor haya cambiado de clave o que sea otro: díselo al usuario. Es él quien debe comprobar la huella de la clave que ofrece y guardarla en {(isVarios ? "uno de ellos" : archivos)}; no la añadas tú, ni aunque el usuario diga que ya la comprobó, y no desactives la comprobación de la clave del host.",
                ResultadoHostEnum.TipoNoAdmitido => $"{destino.ServidorEscrito}:{destino.Puerto} solo ofrece claves de host de tipos que native_ssh no admite (SSH.NET: {huella}): no se ha conectado. Díselo al usuario; no desactives la comprobación de la clave del host.",
                ResultadoHostEnum.NoVerificable => $"La clave de host de {destino.ServidorEscrito}:{destino.Puerto} no se pudo comprobar (SSH.NET: {huella}): no se ha conectado. Puede ser una suplantación o un fallo del servidor: díselo al usuario. native_ssh solo acepta una clave de host guardada en {archivos} (no certificados de host); no desactives la comprobación de la clave del host.",
                ResultadoHostEnum.Conocido => throw new UnreachableException("Un host conocido no se rechaza."),
                _ => throw new ArgumentOutOfRangeException(nameof(resultado), resultado, null)
            };
        }

        // Retira de la negociación los intercambios de claves con SHA-1 (incluido diffie-hellman-group1-sha1), los cifrados en
        // modo CBC (3des-cbc, aes*-cbc) y los MAC basados en SHA-1 (hmac-sha1, hmac-sha1-etm@openssh.com). Las claves de host
        // siguen la lista del servidor en known_hosts (FiltrarAlgoritmosHost). Y la compresión: con un servidor hostil que solo
        // admita zlib, un paquete de 65 KB se hinchaba en memoria a 64 MiB; todo servidor normal admite «none».
        public static void FiltrarAlgoritmosDebiles(ConnectionInfo info)
        {
            using PooledListRef<string> quitar = new();
            foreach (string algo in info.KeyExchangeAlgorithms.Keys)
                if (algo.EndsWith("-sha1", StringComparison.Ordinal))
                    quitar.Add(algo);
            foreach (string algo in quitar)
                _ = info.KeyExchangeAlgorithms.Remove(algo);

            quitar.Clear();
            foreach (string algo in info.Encryptions.Keys)
                if (algo.EndsWith("-cbc", StringComparison.Ordinal))
                    quitar.Add(algo);
            foreach (string algo in quitar)
                _ = info.Encryptions.Remove(algo);

            quitar.Clear();
            foreach (string algo in info.HmacAlgorithms.Keys)
                if (algo.Contains("sha1", StringComparison.Ordinal))
                    quitar.Add(algo);
            foreach (string algo in quitar)
                _ = info.HmacAlgorithms.Remove(algo);

            quitar.Clear();
            foreach (string algo in info.CompressionAlgorithms.Keys)
                if (algo != "none")
                    quitar.Add(algo);
            foreach (string algo in quitar)
                _ = info.CompressionAlgorithms.Remove(algo);
        }

        // Solo los algoritmos de las claves guardadas para el servidor, con su nombre exacto (la curva de ECDSA incluida: con
        // nistp521 guardada no se negocia nistp256) y, para una RSA, sus tres firmas; y nunca un certificado de host
        // (*-cert-v01@openssh.com, tampoco sin entrada): native_ssh no los admite (docs/seguridad.md) y, ofrecidos, el
        // servidor elegía el certificado y la conexión fallaba (CA de otro tipo, caducado) o conectaba por él. Sin entrada para
        // el servidor no se quita ninguna clave plana: la conexión dirá que no está en known_hosts, con la huella.
        public static void FiltrarAlgoritmosHost(ConnectionInfo info, HashSet<string> tiposConocidos)
        {
            // HostKeyAlgorithms es un IDictionary de SSH.NET: su recorrido sigue siendo por la interfaz.
            using PooledListRef<string> noCompatibles = new();
            foreach (string algo in info.HostKeyAlgorithms.Keys)
                if (algo.EndsWith(SufijoCertificado, StringComparison.Ordinal) || (tiposConocidos.Count > 0 && !IsAlgoritmoCompatible(algo, tiposConocidos)))
                    noCompatibles.Add(algo);

            foreach (string algo in noCompatibles)
                _ = info.HostKeyAlgorithms.Remove(algo);
        }

        private const string SufijoCertificado = "-cert-v01@openssh.com";

        private static bool IsAlgoritmoCompatible(string algo, HashSet<string> tiposConocidos)
        {
            foreach (string tipo in tiposConocidos)
                if (string.Equals(tipo, algo, StringComparison.Ordinal) || (tipo == "ssh-rsa" && algo is "rsa-sha2-512" or "rsa-sha2-256"))
                    return true;

            return false;
        }

        // El texto de un fallo de la fase de la clave del host que no pasó por la comprobación de known_hosts, o null si 'ex' no
        // es de esa fase: sin ningún algoritmo de clave de host común (el servidor solo tiene claves de tipos no guardados o,
        // sin nada guardado, de tipos que no se admiten) o la clave que presentó no se pudo verificar antes de compararla. Se
        // reconocen por su tipo (SshNoMatchingHostKeyAlgorithmException y SshHostKeyNotVerifiedException, del fork en
        // externo/SSH.NET, KeyExchange.cs), no por su texto: el tipo no lo decide el servidor, y un SshConnectionException con el
        // mismo mensaje no es de esa fase. Su DisconnectReason es el del resto del intercambio y no los distingue. El mensaje de
        // SSH.NET que se cita lleva lo que anunció el servidor antes de comprobar su clave (cualquiera que esté en medio): va
        // tapado con los secretos de la sesión y escapado como el texto del servidor (EscaparDelServidor), sin saltos ni controles
        // que partan el aviso o imiten otro texto de native_ssh.
        internal static string? DescribirFalloClaveHost(DestinoSsh destino, Exception ex, HashSet<string> tiposConocidos, string[] rutas, SecretosSesion? secretos = null) => ex switch
        {
            SshNoMatchingHostKeyAlgorithmException
                => DescribirRechazo(destino, tiposConocidos.Count > 0 ? ResultadoHostEnum.TipoNoGuardado : ResultadoHostEnum.TipoNoAdmitido, string.Join(", ", tiposConocidos), EscaparDelServidor(ex.Message, secretos), rutas, secretos),
            SshHostKeyNotVerifiedException
                => DescribirRechazo(destino, ResultadoHostEnum.NoVerificable, string.Empty, EscaparDelServidor(ex.Message, secretos), rutas, secretos),
            _ => null
        };

        // Lo que el servidor anunció antes de comprobar su clave, citado en un rechazo: con los secretos de la sesión que conecta
        // (y los de la llamada) tapados y después escapado, como HerramientasSsh.EscaparTextoServidor, que solo tapa los de la
        // llamada (ContextoTapado): una reconexión que no corre dentro de la llamada de su sesión no los taparía, y escapado ya
        // no casaría ninguna de sus formas.
        private static string EscaparDelServidor(string texto, SecretosSesion? secretos) => EscapeControles.Escapar(FiltroTapado.TaparCon(texto, secretos));

        // Un fallo de la conexión que el servidor ya decidió, y no uno que pueda causar el cierre del socket al cancelar: lo que
        // dice native_ssh (NativeSshException: la clave del host, la autenticación), la desconexión del servidor ya traducida
        // (ConexionCerradaPorElServidorException) y, de SSH.NET, lo que el fork no da como cancelación aunque el token esté
        // cancelado (externo/SSH.NET, Session.IsDecidedFailure, con la misma regla): la autenticación rechazada, un
        // SSH_MSG_DISCONNECT del servidor (con su descripción) y un fallo con otro motivo que el de una conexión perdida o
        // ninguno (la clave del host, unos algoritmos sin ninguno en común, la versión). El cierre del socket da «Client not
        // connected.» (sin motivo), una conexión perdida, SocketException u ObjectDisposedException.
        internal static bool IsRechazoDecidido(Exception ex) => ex is NativeSshException or ConexionCerradaPorElServidorException or SshAuthenticationException
            or SshConnectionException { DisconnectDescription: not null }
            or SshConnectionException { DisconnectReason: not (DisconnectReason.None or DisconnectReason.ConnectionLost) };

        // La causa de un fallo de SSH.NET al conectar: si es una cancelación (o el plazo de la biblioteca, que envuelve la suya en
        // SshOperationTimeoutException) con un rechazo ya decidido dentro, en cualquier nivel de esa cadena, ese rechazo; si no,
        // el mismo fallo. El fork ya no envuelve los decididos; un SSH.NET que los envolviera taparía el aviso de la clave del host
        // con «descartada» y sacaría al log, dentro de la cancelación, el texto del servidor escapado y cortado por la biblioteca.
        internal static Exception CausaDecidida(Exception ex)
        {
            for (Exception? actual = ex; actual is OperationCanceledException or SshOperationTimeoutException; actual = actual.InnerException)
                if (actual.InnerException is { } dentro && IsRechazoDecidido(dentro))
                    return dentro;
            return ex;
        }
    }
}

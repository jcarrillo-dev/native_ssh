using System.Net;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Sesion.Shell;
using Renci.SshNet;
using Renci.SshNet.Common;
using NativeSsh.Comun;
using NativeSsh.Sesion;

namespace NativeSsh.Ssh
{
    public sealed class ConexionSshNet : IConexionSsh
    {
        // Modos PTY: sin eco desde el primer byte y sin conversión LF→CRLF.
        private static readonly Dictionary<TerminalModes, uint> ModosTerminal = new()
        {
            [TerminalModes.ECHO] = 0,
            [TerminalModes.ONLCR] = 0
        };

        private readonly SshClient _cliente;
        private volatile bool _isPerdida;

        // Tras la caída del TCP, SshClient.IsConnected puede seguir siendo true un instante (hasta que SSH.NET cierra el
        // socket): la conexión se da por perdida en cuanto llega ErrorOccurred, antes de que SSH.NET cierre el canal del
        // shell (el ShellStream atiende el mismo aviso después, porque se suscribe más tarde), para que quien vea el canal
        // cerrado vea también la conexión perdida, sin depender de que SSH.NET haya cerrado ya el socket.
        //
        // Con la conexión ya establecida, SSH.NET no abandona ninguna espera mientras la conexión viva: ConnectionInfo.Timeout
        // (TimeoutConexion, que sigue acotando el handshake) pasa a infinito, y el límite para quien espera es local (el
        // plazo de cada lectura y el timeout de cada comando, que no esperan a SSH.NET). Session.WaitOnHandle lo lee en
        // cada espera. Una apertura de canal cuya confirmación llega después del plazo ya no deja el canal abierto en el
        // servidor (externo/SSH.NET, "Close a session channel whose open is confirmed after Open stopped waiting"), pero el
        // plazo sigue siendo infinito: con uno finito (medido con el de TimeoutConexion), un servidor congelado durante una
        // renegociación más que ese plazo hace fallar los envíos que esperan a que termine, la conexión se pierde y con ella
        // el shell y sus variables, y una apertura que vence libera su plaza del
        // cupo mientras el servidor aún puede abrir el canal (ServidorCongeladoTests, el cupo coherente). Esperas
        // afectadas tras conectar:
        // - apertura de canal y peticiones pty-req, shell y exec (ChannelSession): SesionShell las hace fuera del bucle de
        //   comandos y sin candados, y un canal cuya apertura termina tarde se cierra o se reutiliza;
        // - escribir en el canal del shell con la ventana del servidor agotada (Channel.SendData) y cualquier envío durante
        //   una renegociación de claves (Session.SendMessage): esperan a que el servidor responda, a que cierre el canal
        //   (externo/SSH.NET, "Stop waiting for the remote window when the channel is closed": la escritura falla al
        //   momento) o a que caiga la conexión.
        //   No es la única escritura que puede no volver: si el servidor deja de leer, el envío TCP se llena y Socket.Send
        //   se bloquea sin plazo (eso no depende de Timeout). Liberar la conexión (ssh_disconnect) las desbloquea todas
        //   gracias al parche de externo/SSH.NET (rama native-ssh-sec, "Do not block Session.Dispose on a send that the
        //   server does not accept"): Session.Dispose no espera más de 1 s al candado de escritura que retiene el envío
        //   bloqueado (sin él no envía SSH_MSG_DISCONNECT) y cierra el socket, lo que hace fallar ese Send; sin el parche
        //   Dispose se quedaba esperando ese candado para siempre. Con el búfer TCP lleno y ningún envío en curso, el
        //   propio SSH_MSG_DISCONNECT tiene un plazo de 1 s ("Bound the send of the disconnect message");
        // - keepalive: solo durante una renegociación sin respuesta, y los siguientes se saltan mientras tanto.
        // No cambia la desconexión: DisconnectMessage se admite durante una renegociación y la espera del hilo de mensajes
        // no tiene plazo. El hilo de mensajes de SSH.NET no puede quedarse esperando una renegociación: entre KEXINIT y
        // NEWKEYS el servidor solo puede enviar mensajes genéricos de transporte (IGNORE, DEBUG...) y los de la propia
        // renegociación (RFC 4253, 7.1), y ninguno le hace contestar con un mensaje que tenga que esperarla. SSH.NET
        // 2026.0.0 aplicaba strict-kex también a las renegociaciones y cortaba la conexión ante el SSH_MSG_IGNORE que
        // OpenSSH 10.5 envía en ese intervalo; corregido en externo/SSH.NET (rama native-ssh-sec, "Apply the strict key
        // exchange termination rule only to the initial key exchange") y, desde 2026.0.1, en SSH.NET (#1823): la regla
        // estricta solo en el intercambio inicial, como dice la especificación de OpenSSH (RenegociacionStrictKexTests).
        //
        // Cerrar un canal tampoco tiene plazo (ChannelCloseTimeout, 1 s por defecto, pasa a infinito): Channel.Close envía
        // nuestro CLOSE y espera el del servidor, que OpenSSH no manda hasta que termina el proceso de la sesión (un proceso
        // que no escribe vive hasta su plazo remoto). Así, cerrar un canal exec abortado termina cuando el servidor libera
        // de verdad su sesión (o cae la conexión), y su cupo se libera entonces: con 1 s se daba por cerrado mientras el
        // servidor seguía contándolo en su MaxSessions. externo/SSH.NET ("Keep the session semaphore until the server
        // closes the channel") ya retiene su propio semáforo de MaxSessions hasta ese CLOSE cuando la espera vence, pero no
        // lo expone por canal (SshCommand no dice cuándo cierra el servidor), y el cupo de SesionShell lo necesita para no
        // provocar rechazos del MaxSessions real del servidor: con el plazo de 1 s fallan pruebas como
        // CupoCanalesExecTests (el cupo se liberaba antes que la sesión del servidor). Por eso sigue infinito.
        // Quien cierra el canal del shell no lo espera más de un segundo (SesionShell.CerrarCanal): un bash remoto que no
        // muere al perder el terminal no puede bloquear la cola.
        public ConexionSshNet(SshClient cliente, IPAddress direccionRemota, string? huellaHost = null)
        {
            _cliente = cliente;
            DireccionRemota = direccionRemota;
            HuellaHost = huellaHost;
            cliente.ConnectionInfo.Timeout = Timeout.InfiniteTimeSpan;
            cliente.ConnectionInfo.ChannelCloseTimeout = Timeout.InfiniteTimeSpan;
            cliente.ErrorOccurred += OnErrorConexionEvent;
        }

        public bool IsConectada => !_isPerdida && IsClienteConectado();

        // La dirección a la que FabricaConexionSsh conectó el socket (SSH.NET la recibe ya resuelta y no vuelve a resolver).
        public IPAddress DireccionRemota { get; }

        public bool IsServidorWindows => RespuestaWindows.IsVersionWindows(_cliente.ConnectionInfo.ServerVersion);

        public string? HuellaHost { get; }

        public string? DescripcionSsh
        {
            get
            {
                Renci.SshNet.ConnectionInfo info = _cliente.ConnectionInfo;
                return $"{info.ServerVersion}; intercambio de claves {info.CurrentKeyExchangeAlgorithm}; clave de host {info.CurrentHostKeyAlgorithm}; cifrado {info.CurrentServerEncryption}; MAC {info.CurrentServerHmacAlgorithm}";
            }
        }

        public ICanalShell AbrirShell(bool isSinPerfil) => AbrirShell(isSinPerfil, CancellationToken.None);

        // cancelacion: la que atienden los reintentos de la apertura (AperturaCanal).
        public ICanalShell AbrirShell(bool isSinPerfil, CancellationToken cancelacion)
        {
            DepuracionInterna.Escribir($"isSinPerfil={isSinPerfil} direccion={DireccionRemota} servidor={_cliente.ConnectionInfo.ServerVersion}");
            ShellStream flujo;
            try
            {
                // Sin perfil: el mismo pseudoterminal con una petición 'exec' (externo/SSH.NET, "Run a command on a
                // pseudo-terminal with an exec request"): el servidor lo ejecuta con el shell del usuario y '-c', sin login.
                // Una apertura rechazada se reintenta unas pocas veces (AperturaCanal).
                flujo = AperturaCanal.Abrir(() => isSinPerfil
                    ? _cliente.CreateShellStream("dumb", 200, 50, 0, 0, SesionShell.TamanoBloqueLectura, ModosTerminal, SesionShell.ComandoSinPerfil)
                    : _cliente.CreateShellStream("dumb", 200, 50, 0, 0, SesionShell.TamanoBloqueLectura, ModosTerminal), cancelacion);
            }
            catch (SshChannelOpenRejectedException ex) when (IsConectada)
            {
                // SesionShell dice qué ocupa las sesiones del servidor (lecturas, shells abandonados...): aquí no se sabe.
                DepuracionInterna.Escribir($"el servidor rechazó abrir el canal del shell (con la conexión viva): {ex.GetType().Name}: {ex.Message}");
                throw new CanalRechazadoException("El servidor rechazó abrir el canal del shell.", ex);
            }
            catch (Exception ex) when (IsCaidaDeConexion(ex))
            {
                // La conexión cayó mientras se abría el shell: se da por perdida antes de que SesionShell lo vea, para que
                // lo diga así (y no con el texto de SSH.NET) y el siguiente comando reconecte. Si la cerró el servidor con una
                // descripción, sale con ella tal como llegó (TextoServidorSshNet).
                DepuracionInterna.Escribir($"la conexión cayó mientras se abría el shell: {ex.GetType().Name}: {ex.Message}");
                MarcarPerdida();
                if (TextoServidorSshNet.Traducida(ex) is { } traducida)
                    throw traducida;
                throw;
            }

            // Si la conexión cae después, el propio ShellStream se libera (se suscribió al error de la sesión antes de abrir el
            // canal); si cayó antes, la apertura habría fallado.
            return new CanalShellSshNet(flujo);
        }

        public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
            CanalExecSshNet.EjecutarAsync(_cliente, comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);

        public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
            CanalExecSshNet.EjecutarConFlujoAsync(_cliente, comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

        public ICanalSftp AbrirSftp() => AbrirSftp(CancellationToken.None);

        // cancelacion: la que atienden los reintentos de la apertura (AperturaCanal).
        public ICanalSftp AbrirSftp(CancellationToken cancelacion)
        {
            try
            {
                return CanalSftpSshNet.Abrir(_cliente, () => IsConectada, cancelacion);
            }
            catch (Exception ex) when (IsCaidaDeConexion(ex))
            {
                // La conexión cayó mientras se abría el canal sftp: se da por perdida para que el siguiente comando reconecte.
                DepuracionInterna.Escribir($"la conexión cayó mientras se abría el canal sftp: {ex.GetType().Name}: {ex.Message}");
                MarcarPerdida();
                throw;
            }
        }

        public void Dispose()
        {
            _cliente.ErrorOccurred -= OnErrorConexionEvent;
            _cliente.Dispose();
        }

        // Lo que lanza SSH.NET al abrir un canal cuando la conexión cae a mitad: su error de conexión ("Client not
        // connected.", "The connection was closed by the server..."), el cliente ya liberado o, si la caída llega mientras
        // se construye el ShellStream (Session_Disconnected lo libera), el canal liberado (externo/SSH.NET: la espera de
        // un canal liberado falla con ObjectDisposedException, no con el ArgumentNullException de un handle ya nulo).
        internal static bool IsCaidaDeConexion(Exception ex) =>
            ex is SshConnectionException or ObjectDisposedException;

        private void MarcarPerdida() => _isPerdida = true;

        private void OnErrorConexionEvent(object? sender, ExceptionEventArgs e)
        {
            DepuracionInterna.Escribir($"error de la conexión, se da por perdida: {e.Exception.GetType().Name}: {e.Exception.Message}");
            MarcarPerdida();
        }

        private bool IsClienteConectado()
        {
            try
            {
                return _cliente.IsConnected;
            }
            catch (ObjectDisposedException ex)
            {
                // Flujo normal: el cliente ya se liberó (la sesión se cerró): no está conectado.
                DepuracionInterna.Escribir($"cliente liberado: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }
    }
}

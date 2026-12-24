using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Seguridad;

namespace NativeSsh.Sesion.Shell
{
    public sealed partial class SesionShell
    {
        // El aviso de un shell recién abierto, o el rechazo de solo lectura que impidió abrirlo. Antes de cada apertura (la
        // primera, la que sigue a ssh_reset_shell y la de una conexión rehecha), si la petición es de una escritura (o de
        // ssh_set_cwd), se comprueba la dirección de la conexión en la que se va a abrir: en un destino de solo lectura no se
        // abre el login (con su perfil y su terminal). El reset pedido se cumple igual: el shell anterior queda cerrado.
        private async Task<(string? Aviso, RechazoSoloLectura? Rechazo)> AsegurarShellAsync(Peticion peticion, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            // Bajo el candado con que ssh_reset_shell lo marca y toma la petición en curso (SolicitarResetConLimpieza).
            bool isReset;
            Task resets;
            lock (_candadoProceso)
            {
                isReset = _isResetSolicitado;
                _isResetSolicitado = false;
                resets = _resetsEnCurso;
            }

            if (isReset)
            {
                CerrarCanalActual();
                _isShellInicializadoAlgunaVez = false;
            }

            IConexionSsh? conexion = _conexion;
            if (conexion is { IsConectada: true } && IsShellDe(conexion))
                return (null, null);

            // El borrado de un temporal no vuelve a conectar ni abre otro shell (Peticion.IsSinReabrir).
            if (peticion.IsSinReabrir)
                throw new NativeSshException(SinReabrirParaBorrar);

            // El shell que se cierra ya no recibirá su aviso de apertura pendiente (el de una petición que solo lo abría,
            // Peticion.IsSoloApertura): antes lo recibía el shell siguiente, y uno con perfil tras un reset normal decía
            // «Shell SIN PERFIL» del anterior.
            _avisoShellPendiente = null;
            CerrarCanalActual();
            // El shell nuevo, cuando terminan los ssh_reset_shell en curso (_resetsEnCurso, en SesionShell.CIERRE.cs): también el
            // de la petición siguiente a una que se cortó mientras los esperaba, que ya había borrado la marca del reset.
            await resets.WaitAsync(token).ConfigureAwait(false);
            IConexionSsh vigente = await ObtenerConexionAsync(token).ConfigureAwait(false);
            if (peticion.HerramientaEscritura is { } escritura && _opciones.HasSoloLectura
                && await DestinosSoloLectura.RechazoAsync(_opciones, peticion.Destino, new ExtremoConectado(vigente.DireccionRemota), escritura, ComprobacionEnum.AntesDelShell, token).ConfigureAwait(false) is { } rechazo)
                return (null, rechazo);

            return (await AbrirShellAsync(vigente, token).ConfigureAwait(false), null);
        }

        private bool IsShellDe(IConexionSsh conexion)
        {
            lock (_candadoProceso)
                return _canal is not null && ReferenceEquals(_conexionDelCanal, conexion);
        }

        // Única vía para crear o sustituir _conexion (ver el comentario de la clase). Interno para las pruebas del cierre en
        // medio de una apertura.
        internal async Task<IConexionSsh> ObtenerConexionAsync(CancellationToken token)
        {
            IConexionSsh? actual = _conexion;
            if (actual is { IsConectada: true })
                return actual;

            IConexionSsh? caida = null;
            await _candadoConexion.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (IsCerrando)
                    throw new NativeSshException(MensajeCerrada);

                actual = _conexion;
                if (actual is { IsConectada: true })
                    return actual;

                caida = actual;
                _conexion = null;
                IConexionSsh nueva;
                try
                {
                    nueva = await ConectarAsync(token).ConfigureAwait(false);
                }
                catch (NativeSshException ex)
                {
                    // El intento de esta llamada falló (también el plazo, que no lleva causa dentro): lo marca quien lo hizo, con lo
                    // que pasó en él (NativeSshException.IsFalloAlConectar). La cancelación (el cierre, quien la pidió) sale como
                    // OperationCanceledException y no lleva marca.
                    ex.IsFalloAlConectar = true;
                    throw;
                }

                _conexion = nueva;
                _hasConectado = true;
                return nueva;
            }
            finally
            {
                _ = _candadoConexion.Release();
                // Fuera del candado: liberar una conexión muerta (y su canal) puede tardar.
                if (caida is not null)
                    DescartarConexion(caida);
            }
        }

        // Una conexión sustituida se lleva su canal de shell: si siguiera en _canal, el siguiente comando se escribiría
        // en un canal muerto (ShellPerdido sin ejecutarse) en lugar de abrir un shell nuevo sobre la conexión vigente.
        // Mientras tanto (ya fuera del candado) _conexion es la nueva y _canal puede ser aún el de la caída:
        // AsegurarShellAsync no lo da por bueno porque no es de la conexión vigente (IsShellDe).
        private void DescartarConexion(IConexionSsh conexion)
        {
            _logger.ConexionDescartada(Destino.Clave);
            ShellAbierto? canal;
            lock (_candadoProceso)
                canal = ReferenceEquals(_conexionDelCanal, conexion) ? _canal : null;

            if (canal is not null)
                CerrarCanal(canal);

            try
            {
                conexion.Dispose();
            }
            catch (Exception ex)
            {
                // Se registra en el log y se sigue: la conexión ya estaba descartada.
                DepuracionInterna.Escribir($"error al liberar la conexión descartada: {ex.GetType().Name}: {ex.Message}");
                _logger.ErrorLiberandoConexion(ex, Destino.Clave);
            }
        }

        private async Task<IConexionSsh> ConectarAsync(CancellationToken token)
        {
            DepuracionInterna.Escribir($"destino={Destino.Clave} conexionesAbiertas={_conexionesAbiertas} timeout={_opciones.TimeoutConexion}");
            // Retenida: no se ha tocado la red (IsAntesDeLaRed), como sin credenciales: un fallo propio, no del cierre de la sesión
            // (SesionShell.IsFalloRealDeLaConexion).
            if (!_limitador.TryReservar(Destino.ClaveServidor, out TimeSpan espera))
                throw new NativeSshException($"Conexión a {Destino.Clave} retenida localmente (máximo {_opciones.MaxConexionesPorVentana} cada {_opciones.VentanaConexiones.TotalSeconds:0} s, con espera creciente tras fallos) para no disparar el 'ufw limit' del servidor. Reintenta en {Math.Ceiling(espera.TotalSeconds):0} s.") { IsAntesDeLaRed = true };

            // El plazo de conexión y la cancelación de quien la pidió, cada uno en su fuente, y cuál llegó antes (1 = TimeoutConexion,
            // 2 = el token de fuera), anotado de forma atómica: si vence el plazo y después se cancela el token de fuera (aunque sea
            // antes de que el catch lo mire), es el plazo de conexión, un fallo de la conexión, y no una cancelación. Las acciones
            // de un CancellationTokenSource corren de la última registrada a la primera: registradas después de enlazar 'limite',
            // cada una anota su llegada antes de que se cancele el token de la conexión, y quien lo ve cancelado ya ve el ganador.
            // Registradas antes, la cancelación de fuera podía llegar entre la de 'limite' y la anotación del plazo (dentro del
            // mismo disparo) y ganar.
            StrongBox<int> ganador = new(0);
            using CancellationTokenSource plazo = new(_opciones.TimeoutConexion, _opciones.RelojPlazoConexionPrueba);
            using CancellationTokenSource limite = CancellationTokenSource.CreateLinkedTokenSource(token, plazo.Token);
            using CancellationTokenRegistration porFuera = token.UnsafeRegister(static estado => _ = Interlocked.CompareExchange(ref ((StrongBox<int>)estado!).Value, 2, 0), ganador);
            using CancellationTokenRegistration porPlazo = plazo.Token.UnsafeRegister(static estado => _ = Interlocked.CompareExchange(ref ((StrongBox<int>)estado!).Value, 1, 0), ganador);
            try
            {
                IConexionSsh conexion = await _fabrica.ConectarAsync(Destino, Secretos, limite.Token).ConfigureAwait(false);
                _limitador.RegistrarExito(Destino.ClaveServidor);
                _ = Interlocked.Increment(ref _conexionesAbiertas);
                return conexion;
            }
            catch (OperationCanceledException ex) when (token.IsCancellationRequested && ganador.Value != 1)
            {
                // Quien la pidió canceló: no es un fallo del servidor (ni espera en el limitador ni EventId 15). El adaptador da
                // como cancelación lo que la corta con otra excepción (FabricaConexionSsh), y se registra con lo que la cortó.
                DepuracionInterna.Escribir($"conexión cancelada: {TiposDe(ex)}");
                _logger.ConexionCancelada(Destino.Clave, new TiposExcepcion(ex));
                throw;
            }
            catch (OperationCanceledException ex)
            {
                DepuracionInterna.Escribir($"plazo de conexión agotado: {ex.GetType().Name}: {ex.Message}");
                RegistrarConexionFallida(ex);
                _limitador.RegistrarFallo(Destino.ClaveServidor);
                throw new NativeSshException($"Tiempo agotado conectando a {Destino.Clave} ({_opciones.TimeoutConexion.TotalSeconds:0} s).");
            }
            catch (NativeSshException ex) when (ex.IsAntesDeLaRed)
            {
                // Rechazo local (sin credenciales utilizables): el servidor no ha visto nada; ni intento ni espera.
                DepuracionInterna.Escribir($"rechazo antes de la red: {ex.GetType().Name}: {ex.Message}");
                _limitador.DeshacerReserva(Destino.ClaveServidor);
                throw;
            }
            catch (NativeSshException ex)
            {
                DepuracionInterna.Escribir($"conexión fallida: {ex.GetType().Name}: {ex.Message}");
                RegistrarConexionFallida(ex);
                _limitador.RegistrarFallo(Destino.ClaveServidor);
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // El mensaje de SSH.NET puede llevar lo que mandó el servidor antes de comprobar su clave (cualquiera que esté en
                // medio: la descripción de un SSH_MSG_DISCONNECT, su versión, los algoritmos que anuncia): escapado como el texto
                // del servidor, sin saltos ni controles que partan el error o imiten otro texto de native_ssh, y con los secretos
                // de la sesión tapados antes de acotarlo (EscaparMensajeExcepcion).
                DepuracionInterna.Escribir($"conexión fallida: {ex.GetType().Name}: {ex.Message}");
                RegistrarConexionFallida(ex);
                _limitador.RegistrarFallo(Destino.ClaveServidor);
                string causa = NativeSsh.Herramientas.HerramientasSsh.EscaparMensajeExcepcion(ex, Secretos);
                string pista = PistaNombreNoResuelto(ex);
                throw new NativeSshException($"No se pudo conectar a {Destino.Clave}: {(pista.Length == 0 ? causa : NativeSsh.Herramientas.HerramientasSsh.ConPunto(causa))}{pista}", ex);
            }
        }

        // El intento de conexión fallido, al log de Debug (EventId 15), con solo sus tipos: TiposExcepcion los compone (TiposDe) al
        // escribir la línea, así que no cuesta nada si ese nivel no está activo.
        private void RegistrarConexionFallida(Exception ex) => _logger.ConexionFallida(Destino.Clave, new TiposExcepcion(ex));

        internal readonly record struct TiposExcepcion(Exception Excepcion)
        {
            public override string ToString() => TiposDe(Excepcion);
        }

        // Los tipos de una excepción y de su cadena de InnerException ('SshConnectionException ← SocketException'), sin ningún
        // mensaje: es lo que el log puede decir de un fallo de conexión sin llevar texto del servidor. Con el código de un fallo de
        // socket ('SocketException(ConnectionRefused)') o el motivo de una desconexión de SSH.NET, que son enumeraciones, no texto
        // del servidor: sin él no se distinguía un rechazo, un reinicio o una cancelación del propio native_ssh.
        internal static string TiposDe(Exception ex)
        {
            StringBuilder tipos = new();
            for (Exception? actual = ex; actual is not null; actual = actual.InnerException)
            {
                if (tipos.Length > 0)
                    _ = tipos.Append(" ← ");
                _ = tipos.Append(actual.GetType().Name);
                if (actual is SocketException socket)
                    _ = tipos.Append('(').Append(socket.SocketErrorCode).Append(')');
                else if (actual is Renci.SshNet.Common.SshConnectionException conexion)
                    _ = tipos.Append('(').Append(conexion.DisconnectReason).Append(')');
            }

            return tipos.ToString();
        }

        // Un nombre que no se resuelve y que la configuración de ssh no leyó: si es un alias, esta no se pudo leer (p. ej. sin el
        // programa ssh en el PATH de native_ssh, que solo lo dice en su log) y se usó tal cual. Si ssh -G sí lo leyó (también con
        // un HostName igual al nombre, que no deja Alias), la pista sería falsa. Sin configuración de ssh
        // (NATIVE_SSH_CONFIG_SSH=none) los alias no existen: nada que añadir.
        private string PistaNombreNoResuelto(Exception ex) =>
            ex is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } && !Destino.IsLeidoConConfiguracion && _opciones.ConfiguracionSsh is not null && !IPAddress.TryParse(Destino.Servidor, out _)
                ? $" No se encontró la dirección de '{Destino.Servidor}'. Si es un alias de la configuración de ssh, native_ssh no la pudo leer con 'ssh -G' (p. ej. el programa ssh no está en su PATH; su log lo dice) y lo usó tal cual como nombre."
                : string.Empty;

        // La cabecera de la identidad de un bash de Git Bash, MSYS2 o Cygwin (ConstructorComando.MarcaIdentidadWindows), en bytes.
        private static readonly byte[] MarcaIdentidadWindowsAscii = Encoding.ASCII.GetBytes(ConstructorComando.MarcaIdentidadWindows);

        private async Task<string?> AbrirShellAsync(IConexionSsh conexion, CancellationToken token)
        {
            long inicioApertura = Stopwatch.GetTimestamp();
            ShellAbierto canal;
            bool isSinPerfil = _isSinPerfil;
            DepuracionInterna.Escribir($"destino={Destino.Clave} isSinPerfil={isSinPerfil} isConectada={conexion.IsConectada} isWindows={conexion.IsServidorWindows}");
            // Un servidor que anunció OpenSSH for Windows se rechaza por esa versión antes de abrir el canal del shell, como
            // los canales exec y sftp (ExigirServidorNoWindows): no corre ni el perfil de login, tenga el shell que tenga.
            ExigirServidorNoWindows(conexion);
            try
            {
                canal = new ShellAbierto(await ObtenerCanalShellAsync(conexion, isSinPerfil, token).ConfigureAwait(false)) { IsSinPerfil = isSinPerfil, Conexion = conexion };
            }
            catch (CanalRechazadoException ex)
            {
                DepuracionInterna.Escribir($"el servidor rechazó el canal del shell: {ex.GetType().Name}: {ex.Message}");
                AnotarCanalRechazado();
                throw new NativeSshException(DescribirShellRechazado(), ex);
            }
            catch (Exception ex) when (ex is not (NativeSshException or OperationCanceledException))
            {
                // Con la conexión caída, el texto de SSH.NET ("Client not connected.", un handle nulo...) no dice nada útil. Con
                // ella viva, el mensaje (de SSH.NET o de .NET, imprevisto) puede traer texto del servidor: escapado como en «No se
                // pudo conectar» (EscaparMensajeExcepcion).
                DepuracionInterna.Escribir($"no se pudo abrir el shell (isConectada={conexion.IsConectada}): {ex.GetType().Name}: {ex.Message}");
                throw new NativeSshException(conexion.IsConectada
                    ? $"No se pudo abrir un shell en {Destino.Clave}: {NativeSsh.Herramientas.HerramientasSsh.EscaparMensajeExcepcion(ex, Secretos)}"
                    : $"Se perdió la conexión SSH con {Destino.Clave} mientras se abría el shell: el comando no llegó a enviarse. El siguiente comando reconectará y abrirá un shell nuevo.", ex);
            }

            Guid id = Guid.NewGuid();
            TaskCompletionSource<int> espera = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_candadoProceso)
            {
                _canal = canal;
                _conexionDelCanal = conexion;
                _escaner.Reiniciar(id);
                _salidaActual = null;
                _esperaMarcador = espera;
            }

            IniciarBomba(canal);

            // Un solo plazo, TimeoutInicializacionShell, para toda la inicialización desde que el canal está abierto: la
            // espera de la respuesta, el reenvío a los ReenvioInicializacion, la sincronización que le sigue y la captura de
            // identidad y PATH. La sincronización no tiene plazo propio: dispone de lo que quede de este (con un login que
            // tarde casi todo el plazo, muy poco), y si se agota, la inicialización falla con el error de abajo.
            using CancellationTokenSource limite = CancellationTokenSource.CreateLinkedTokenSource(token);
            limite.CancelAfter(_opciones.TimeoutInicializacionShell);
            int codigo;
            try
            {
                if (!TryEscribir(canal, EscrituraEnum.Inicializacion, id))
                    codigo = await EsperarCierreTrasEscrituraFallidaAsync(espera, conexion, limite.Token).ConfigureAwait(false);
                else
                    try
                    {
                        codigo = await espera.Task.WaitAsync(ReenvioInicializacion, limite.Token).ConfigureAwait(false);
                    }
                    catch (TimeoutException ex)
                    {
                        DepuracionInterna.Escribir($"sin respuesta a la inicialización en {ReenvioInicializacion}, se reenvía: {ex.GetType().Name}: {ex.Message}");
                        // Si el shell de login consumió la línea antes del exec, se reenvía una vez. Si no la consumió,
                        // pueden ejecutarse las dos: la sincronización posterior deja el shell en un estado conocido.
                        _ = TryEscribir(canal, EscrituraEnum.ReenvioInicializacion, id);
                        codigo = await espera.Task.WaitAsync(limite.Token).ConfigureAwait(false);
                        if (codigo != CodigoCanalCerrado)
                            codigo = await SincronizarAsync(canal, id, limite.Token).ConfigureAwait(false);
                    }

                if (codigo != CodigoCanalCerrado)
                    codigo = await CapturarIdentidadYPathAsync(canal, limite.Token).ConfigureAwait(false);
                if (codigo == 0)
                    codigo = await CapturarRutasAsync(canal, limite.Token).ConfigureAwait(false);
                if (codigo == 0)
                    codigo = await FijarRedAsync(canal, limite.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
            {
                // Lo que escribió el shell mientras tanto (un perfil que pregunta algo, el asistente de zsh) dice por qué.
                string salida = TerminarInicializacion(canal);
                DepuracionInterna.Escribir($"plazo de inicialización agotado ({_opciones.TimeoutInicializacionShell}, sinPerfil={isSinPerfil}); lo que escribió el shell: {salida}; {ex.GetType().Name}: {ex.Message}");
                CerrarCanal(canal);
                throw new NativeSshException(DescribirInicializacionAgotada(isSinPerfil, salida));
            }
            catch (Exception ex)
            {
                // Se cierra el canal a medio inicializar y se relanza: quien llama da el error. Lo que escribió no se cita: su cola,
                // a cero.
                DepuracionInterna.Escribir($"inicialización fallida: {ex.GetType().Name}: {ex.Message}");
                SoltarColaInicializacion(canal);
                CerrarCanal(canal);
                throw;
            }

            DepuracionInterna.Escribir($"inicialización terminada con código {codigo}");

            if (codigo == CodigoCanalCerrado)
            {
                string salida = TerminarInicializacion(canal);
                throw new NativeSshException(DescribirCierreEnLaInicializacion(salida, isSinPerfil));
            }

            DescartarInicializacion(canal);
            AnotarInicializacion(inicioApertura);

            bool isRecreado = _isShellInicializadoAlgunaVez;
            _isShellInicializadoAlgunaVez = true;
            string? recreado = isRecreado ? "Shell remoto recreado: las variables exportadas en comandos anteriores se han perdido." : null;
            return isSinPerfil ? Unir(recreado, AvisoShellSinPerfil) : recreado;
        }

        // Lo que lleva la respuesta del primer comando de cada shell sin perfil (RC1).
        internal const string AvisoShellSinPerfil = "Shell SIN PERFIL (ssh_reset_shell con sinPerfil=true): su bash no carga ~/.profile, ~/.bash_profile ni ~/.bashrc, pero el shell del usuario que lo arranca sí ejecuta ~/.bashrc (entero en la familia Red Hat; en Debian, lo que va antes de su comprobación de interactivo), y lo que eso exporte (variables, funciones, cambios de PATH) llega a este shell; los alias y lo no exportado, no. Sirve para reparar un perfil roto; ssh_reset_shell sin sinPerfil vuelve al shell de login.";

        // Lo que vale para los dos fallos de la inicialización (plazo agotado o shell cerrado) (RC2, RC2b): qué herramientas
        // dependen de ese shell, cuándo siguen funcionando las de lectura y, si el perfil puede estar roto, cómo abrir uno sin
        // él y cuándo eso no basta. bash lee ~/.bashrc también en los comandos que lanza sshd (medido en Debian 13, CentOS
        // Stream 10 y UBI 9), incluidos el del shell sin perfil y los canales exec: en la familia Red Hat, cuyo ~/.bashrc de
        // serie no comprueba si el shell es interactivo, entero; en Debian, lo que esté antes de esa comprobación.
        private static string DescribirConsecuenciasInicializacion(bool isSinPerfil) => isSinPerfil
            ? "Este shell ya era SIN PERFIL (ssh_reset_shell con sinPerfil=true), así que no es cosa de ~/.profile, pero sí puede serlo de ~/.bashrc: sshd pasa la petición sin perfil al shell del usuario con '-c', y bash lee ~/.bashrc también ahí (entero en la familia Red Hat —RHEL, CentOS—, cuyo ~/.bashrc de serie no comprueba si el shell es interactivo; en Debian, lo que esté antes de esa comprobación), así que un 'sleep', un 'read' o un 'exit' en él lo impide también sin perfil. Otra causa es un ForceCommand del servidor, que sustituye la petición sin perfil por el shell de siempre. Ese shell lo usan ssh_exec, ssh_write_file, ssh_replace_file_content, ssh_set_cwd y la colocación de ssh_upload_file; las herramientas de lectura (ssh_read_file, ssh_search, ssh_find, ssh_list_dir, ssh_stat y ssh_download_file) van por un canal aparte y siguen funcionando salvo que ese ~/.bashrc termine también sus comandos (un 'exit') o les cierre o mezcle las salidas: entonces responden con un error que lo dice y hay que reparar el archivo por otra vía (otro usuario con permisos o la consola del servidor)."
            : "Ese shell lo usan ssh_exec, ssh_write_file, ssh_replace_file_content, ssh_set_cwd y la colocación de ssh_upload_file: ninguna funciona hasta que el login termine, y ni ssh_cancel ni ssh_input pueden interrumpirlo (mientras se abre, lo único que se hace es cerrar el canal). Las herramientas de lectura (ssh_read_file, ssh_search, ssh_find, ssh_list_dir, ssh_stat y ssh_download_file) van por un canal aparte y siguen funcionando salvo que el perfil termine también sus comandos o les cierre o mezcle las salidas (un 'exit', un 'exec >/dev/null' o un 'exec 2>&1' en ~/.bashrc, que bash lee también en los comandos de sshd: entero en la familia Red Hat —RHEL, CentOS—, cuyo ~/.bashrc de serie no comprueba si el shell es interactivo; en Debian, lo que esté antes de esa comprobación): entonces responden con un error que lo dice. Si funcionan, úsalas para revisar el perfil (~/.profile, ~/.bash_profile, ~/.bashrc). Si el perfil está roto (un 'sleep', un 'read', un 'exit' o algo lento en él), ssh_reset_shell con sinPerfil=true abre un shell sin .profile ni .bashrc para repararlo con ssh_exec, ssh_write_file o ssh_replace_file_content (sin los alias ni lo que exporten ~/.profile y ~/.bash_profile; lo que exporte esa parte de ~/.bashrc sí llega); después, ssh_reset_shell sin sinPerfil vuelve al login. No basta si lo roto está en esa parte de ~/.bashrc que bash lee en los comandos de sshd, que también se lee al abrir el shell sin perfil: entonces repara el archivo por otra vía (otro usuario con permisos o la consola del servidor).";

        // salida: lo que escribió el shell mientras se inicializaba (TerminarInicializacion). zsh sin ningún archivo de
        // arranque abre en un terminal su asistente para usuarios nuevos, que espera una tecla y se come la primera letra de
        // lo que le llega (medido con zsh 5.9 en Debian 13: el 'exec bash' no se ejecuta); el shell sin perfil pasa por
        // 'zsh -c', que no lo abre (medido), y con un ~/.zshrc, aunque sea vacío, deja de abrirse.
        private string DescribirInicializacionAgotada(bool isSinPerfil, string salida)
        {
            string plazo = $"El shell de {Destino.Clave} no completó la inicialización en {_opciones.TimeoutInicializacionShell.TotalSeconds:0} s";
            if (!isSinPerfil && salida.Contains(MarcaAsistenteZsh, StringComparison.Ordinal))
                return $"{plazo}: su shell de login es zsh y, como el usuario no tiene ningún archivo de arranque de zsh (~/.zshenv, ~/.zprofile, ~/.zshrc ni ~/.zlogin), zsh abrió su asistente de configuración para usuarios nuevos ({MarcaAsistenteZsh}), que espera una tecla y se come lo que native_ssh le escribe. Se arregla creando ~/.zshrc (basta con un comentario): ssh_exec, ssh_write_file, ssh_replace_file_content, ssh_set_cwd y la colocación de ssh_upload_file no funcionan con ese shell, pero ssh_reset_shell con sinPerfil=true abre uno que no pasa por el asistente, y con él ssh_write_file puede crear ~/.zshrc; después, ssh_reset_shell sin sinPerfil vuelve al shell de login.";

            // La línea de inicialización entra en modo POSIX con una asignación a POSIXLY_CORRECT (para quitar las funciones del
            // perfil, ConstructorComando.EscribirLineaInicializacion); si es de solo lectura, bash abandona la línea entera y no
            // da su marcador. Solo pasa si el 'exec bash' no se hizo (el atributo no viaja por el entorno): bash lo dice
            // nombrando la variable, en el idioma que sea.
            if (IsLineaDelShell(salida, "POSIXLY_CORRECT"))
                return $"{plazo}: el shell de login deja POSIXLY_CORRECT de solo lectura ('readonly POSIXLY_CORRECT' en el perfil: ~/.bashrc, ~/.bash_profile, /etc/profile, /etc/bash.bashrc) y el 'exec bash' de la apertura no se pudo hacer (p. ej. un PATH sin bash), así que native_ssh no puede entrar en modo POSIX para quitar las funciones del perfil con el nombre de las órdenes que usa. ssh_reset_shell con sinPerfil=true abre un shell sin ese perfil. {DescribirConsecuenciasInicializacion(isSinPerfil)}";

            string escrito = UltimasLineas(salida) is { } ultimas ? $"; lo último que escribió: «{ultimas}»" : "";
            return $"{plazo}{escrito}. Causas posibles: {(isSinPerfil ? "el servidor no respondió" : "el login tardó más que ese plazo o espera algo (p. ej. algo lento, un 'read' o un 'sleep' en el perfil), el servidor no respondió")} o al shell le falta bash, env, stty o base64. {DescribirConsecuenciasInicializacion(isSinPerfil)}";
        }

        // La primera escritura de la inicialización falló: si es porque el shell de login ya salió (p. ej. sin bash: escribe su
        // error y cierra antes de recibir nada), la bomba ve el canal cerrado y se sigue como un cierre en la inicialización,
        // con lo que escribió (DescribirCierreEnLaInicializacion). Si el canal se cerró porque cayó la conexión, se dice eso, no
        // que el shell salió. Si el canal no se cierra enseguida, el error de escritura.
        // Antes se daba siempre ese error, sin lo que escribió el shell: bajo carga, el de un servidor sin bash.
        private async Task<int> EsperarCierreTrasEscrituraFallidaAsync(TaskCompletionSource<int> espera, IConexionSsh conexion, CancellationToken token)
        {
            DepuracionInterna.Escribir($"no se pudo escribir la inicialización en {Destino.Clave}; se mira si el shell ya salió");
            try
            {
                int codigo = await espera.Task.WaitAsync(EsperaCierreTrasEscrituraFallida, token).ConfigureAwait(false);
                if (codigo == CodigoCanalCerrado && !conexion.IsConectada)
                    throw new NativeSshException($"Se perdió la conexión SSH con {Destino.Clave} mientras se inicializaba el shell: el comando no llegó a enviarse. El siguiente comando reconectará y abrirá un shell nuevo.");
                if (codigo == CodigoCanalCerrado)
                    return codigo;

                DepuracionInterna.Escribir($"la escritura falló y la inicialización respondió {codigo}");
            }
            catch (TimeoutException ex)
            {
                DepuracionInterna.Escribir($"la escritura falló y el canal sigue abierto (isConectada={conexion.IsConectada}): {ex.GetType().Name}: {ex.Message}");
            }

            throw new NativeSshException(conexion.IsConectada
                ? $"No se pudo escribir en el shell de {Destino.Clave}."
                : $"Se perdió la conexión SSH con {Destino.Clave} mientras se inicializaba el shell: el comando no llegó a enviarse. El siguiente comando reconectará y abrirá un shell nuevo.");
        }

        private static readonly TimeSpan EsperaCierreTrasEscrituraFallida = TimeSpan.FromSeconds(2);

        // Lo que escribe zsh al abrir su asistente para usuarios nuevos (el nombre de la función, en cualquier idioma).
        private const string MarcaAsistenteZsh = "zsh-newuser-install";

        // Con el candado de la bomba, que es quien anota.
        private string TerminarInicializacion(ShellAbierto canal)
        {
            lock (_candadoProceso)
                return canal.TerminarInicializacion(Secretos);
        }

        private void DescartarInicializacion(ShellAbierto canal)
        {
            lock (_candadoProceso)
                canal.DescartarInicializacion();
        }

        private void SoltarColaInicializacion(ShellAbierto canal)
        {
            lock (_candadoProceso)
                canal.SoltarColaInicializacion();
        }

        // Lo que escribió el shell al cerrarse durante la inicialización dice por qué: sin bash, la respuesta del shell de
        // login al 'exec bash' o, sin perfil, la del shell del usuario con -c (RespuestaSinBash); si no, sus últimas líneas, sin las del propio protocolo (el eco del
        // terminal de lo que se le envió).
        private string DescribirCierreEnLaInicializacion(string salida, bool isSinPerfil)
        {
            if (RespuestaSinBash.BuscarLinea(salida, Secretos) is { } faltaBash)
                return RespuestaSinBash.Describir(Destino.Clave, faltaBash, isLogin: !isSinPerfil);

            string causa = isSinPerfil ? "" : " (p. ej. un 'exit' en el perfil)";
            return UltimasLineas(salida) is { } ultimas
                ? $"El shell de {Destino.Clave} se cerró durante la inicialización{causa}; lo último que escribió: «{ultimas}». {DescribirConsecuenciasInicializacion(isSinPerfil)}"
                : $"El shell de {Destino.Clave} se cerró durante la inicialización{causa} sin escribir nada. {DescribirConsecuenciasInicializacion(isSinPerfil)}";
        }

        // Si alguna línea de lo que escribió el shell (sin las del protocolo: el eco del terminal de lo que se le envió) lleva
        // ese texto.
        private static bool IsLineaDelShell(string salida, string texto)
        {
            foreach (string linea in salida.Split('\n'))
            {
                string limpia = RespuestaSinBash.Limpiar(linea);
                if (!IsDelProtocolo(limpia) && limpia.Contains(texto, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        private static bool IsDelProtocolo(string limpia) => limpia.Contains("__ns_", StringComparison.Ordinal) || limpia.Contains("bash --noediting --norc --noprofile", StringComparison.Ordinal) || limpia.Contains("unset HISTFILE savehist", StringComparison.Ordinal) || limpia.StartsWith("PS1=", StringComparison.Ordinal);

        // Las tres últimas líneas no vacías de lo que escribió el shell al inicializarse (ya tapado: ShellAbierto.TerminarInicializacion),
        // sin las del propio protocolo (el eco del terminal de lo que se le envió) y unidas con " / "; null si no queda ninguna. Cada
        // línea se limpia tapando otra vez con los secretos de la sesión (un secreto partido por un control se recompone al
        // quitarlo), sin depender del contexto de una llamada.
        private string? UltimasLineas(string salida)
        {
            using PooledListRef<string> lineas = new();
            foreach (string linea in salida.Split('\n'))
            {
                string limpia = RespuestaSinBash.Limpiar(linea, Secretos);
                if (limpia.Length > 0 && !IsDelProtocolo(limpia))
                    lineas.Add(limpia);
            }

            return lineas.Tamaño == 0 ? null : string.Join(" / ", lineas.Span[^Math.Min(lineas.Tamaño, 3)..]);
        }

        // La apertura de SSH.NET es síncrona, no atiende ningún token y, sin ConnectionInfo.Timeout, espera a que el servidor
        // responda o a que caiga la conexión: se hace fuera del bucle y el comando la espera hasta su propio límite. Si vence
        // antes, la apertura sigue en curso y el siguiente comando la espera (sobre la misma conexión) en lugar de abrir otro
        // canal, que dejaría en el servidor uno sin usar; si ya no es de la conexión vigente, su canal se cierra al abrirse.
        // Una apertura pendiente de otro modo (con o sin perfil) no se reutiliza. Bajo _candadoProceso, con el que
        // ssh_reset_shell la descarta (TomarAperturaBajoCandado): si la descarta mientras este comando la espera, su canal lo
        // cierra el reset y el comando no lo usa (era el comando que el reset da por cancelado).
        private async Task<ICanalShell> ObtenerCanalShellAsync(IConexionSsh conexion, bool isSinPerfil, CancellationToken token)
        {
            Task<ICanalShell> apertura;
            Task<ICanalShell>? descartada = null;
            lock (_candadoProceso)
            {
                Task<ICanalShell>? actual = _aperturaShell;
                if (actual is null || actual.IsFaulted || actual.IsCanceled || !ReferenceEquals(_conexionAperturaShell, conexion) || _isAperturaSinPerfil != isSinPerfil)
                {
                    descartada = actual;
                    // Sus reintentos (AperturaCanal) atienden el cierre de la sesión, no al comando: el siguiente puede recogerla.
                    CancellationToken cierre = _cierre.Token;
                    actual = Task.Factory.StartNew(() => conexion.AbrirShell(isSinPerfil, cierre), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    _aperturaShell = actual;
                    _conexionAperturaShell = conexion;
                    _isAperturaSinPerfil = isSinPerfil;
                }

                apertura = actual;
            }

            if (descartada is not null)
                _ = CerrarAperturaDescartadaAsync(descartada);

            ICanalShell canal;
            try
            {
                canal = await apertura.WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                // Falló la propia apertura (no venció el comando): no se reutiliza.
                DepuracionInterna.Escribir($"falló la apertura del shell: {ex.GetType().Name}: {ex.Message}");
                lock (_candadoProceso)
                    _ = TomarAperturaSiEsBajoCandado(apertura);
                if (_opciones.TrasFallarAperturaShellPrueba is { } trasFallar)
                    await trasFallar().ConfigureAwait(false);
                throw;
            }

            bool isPropia;
            lock (_candadoProceso)
                isPropia = TomarAperturaSiEsBajoCandado(apertura);
            if (!isPropia)
            {
                DepuracionInterna.Escribir("la apertura del shell la descartó ssh_reset_shell mientras se esperaba: su canal lo cierra el reset");
                throw new OperationCanceledException("ssh_reset_shell descartó la apertura del shell.", token);
            }

            return canal;
        }

        // Con _candadoProceso tomado: si 'apertura' sigue siendo la pendiente, la saca (true).
        private bool TomarAperturaSiEsBajoCandado(Task<ICanalShell> apertura)
        {
            if (!ReferenceEquals(_aperturaShell, apertura))
                return false;

            _aperturaShell = null;
            _conexionAperturaShell = null;
            return true;
        }

        // Con _candadoProceso tomado: la apertura pendiente, que deja de serlo (null si no hay ninguna).
        private Task<ICanalShell>? TomarAperturaBajoCandado()
        {
            Task<ICanalShell>? apertura = _aperturaShell;
            _aperturaShell = null;
            _conexionAperturaShell = null;
            return apertura;
        }

        // El cierre de la sesión, con el bucle ya terminado.
        private void DescartarAperturaShell()
        {
            Task<ICanalShell>? apertura;
            lock (_candadoProceso)
                apertura = TomarAperturaBajoCandado();
            if (apertura is not null)
                _ = CerrarAperturaDescartadaAsync(apertura);
        }

        // Aperturas del shell descartadas (por ssh_reset_shell, el cierre o una apertura de otro modo) cuya respuesta del servidor
        // aún no ha llegado: al llegar, su canal se cierra y pasa a contar en _shellsCerrandose. Lo cuenta DescribirSesionesOcupadas.
        private int _aperturasDescartadas;

        // La apertura pendiente sigue sin respuesta del servidor.
        private bool IsAperturaPendiente
        {
            get
            {
                lock (_candadoProceso)
                    return _aperturaShell is { IsCompleted: false };
            }
        }

        // Las aperturas del shell que ocupan, o pueden ocupar en cuanto el servidor responda, una sesión sin ser el shell vigente:
        // la pendiente (en curso, o ya abierta sin que ningún comando la recogiera: la de uno que se cortó mientras se abría) y
        // las descartadas que aún no se han cerrado.
        private int AperturasSinShell
        {
            get
            {
                int pendiente;
                lock (_candadoProceso)
                    pendiente = _aperturaShell is { IsFaulted: false, IsCanceled: false } ? 1 : 0;
                return pendiente + Volatile.Read(ref _aperturasDescartadas);
            }
        }

        // Termina cuando el canal de la apertura está cerrado (o la apertura falló), con su confirmación sin plazo: quien la
        // espera la acota.
        private async Task CerrarAperturaDescartadaAsync(Task<ICanalShell> apertura)
        {
            ICanalShell canal;
            _ = Interlocked.Increment(ref _aperturasDescartadas);
            try
            {
                canal = await apertura.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Flujo normal: la apertura descartada falló; no hay canal que cerrar (queda en el log).
                _ = Interlocked.Decrement(ref _aperturasDescartadas);
                DepuracionInterna.Escribir($"la apertura descartada falló: {ex.GetType().Name}: {ex.Message}");
                _logger.AperturaShellAbandonada(ex, Destino.Clave);
                return;
            }

            // Pasa a contar entre los que se cierran antes de dejar de contar como apertura (LiberarCanalDescartado lo descuenta al
            // terminar): antes dejaba de contar aquí y contaba de nuevo desde el hilo que lo cierra, y un canal rechazado entre
            // medias decía que no había ningún shell en curso.
            _ = Interlocked.Increment(ref _shellsCerrandose);
            _ = Interlocked.Decrement(ref _aperturasDescartadas);
            _logger.AperturaShellAbandonada(null, Destino.Clave);
            await Task.Factory.StartNew(LiberarCanalDescartado, canal, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        }

        // Un login lento con readline (bash -l) lee la línea del exec en modo crudo; al volver a modo canónico el
        // núcleo junta en una sola "línea" lo pendiente (la inicialización y su reenvío) y el bash nuevo lo lee de
        // una vez. La copia queda en su búfer, fuera del alcance del 'read', y se ejecutaría con el primer comando
        // (repite el marcador viejo y su 'read' se come la primera línea del comando). La línea de sincronización,
        // con un id nuevo, consume esa copia; su salida y los marcadores repetidos de la inicialización se descartan.
        private async Task<int> SincronizarAsync(ShellAbierto canal, Guid idInicializacion, CancellationToken token)
        {
            Guid id = Guid.NewGuid();
            TaskCompletionSource<int> espera = new(TaskCreationOptions.RunContinuationsAsynchronously);
            canal.CandadoEscritura.Enter();
            try
            {
                lock (_candadoProceso)
                {
                    if (!ReferenceEquals(_canal, canal))
                        return CodigoCanalCerrado;

                    _escaner.Reiniciar(id, idInicializacion);
                    _salidaActual = null;
                    _esperaMarcador = espera;
                }

                Componer(canal, EscrituraEnum.Sincronizacion, id, null);
                if (!TryEnviarBajoCandado(canal))
                    throw new NativeSshException($"No se pudo escribir en el shell de {Destino.Clave}.");
            }
            finally
            {
                SoltarCandadoEscritura(canal);
            }

            return await espera.Task.WaitAsync(token).ConfigureAwait(false);
        }

        // Con el shell ya en un estado conocido. Si la captura no da un PATH válido (LectorCapturaPath) se descarta: los
        // canales exec vuelven al PATH por defecto de sshd y se registra el motivo. La identidad del bash (IdentidadShell), en
        // cambio, es obligatoria: sin ella no se podría saber si un Ctrl+C deja los comandos siguientes en otro shell, así que
        // si falta (o el bash no guardó el testigo del canal) la inicialización falla (no pasa con bash).
        private async Task<int> CapturarIdentidadYPathAsync(ShellAbierto canal, CancellationToken token)
        {
            Guid id = Guid.NewGuid();
            BufferSalida captura = new(MaxBytesCapturaPath, TimeProvider.System);
            TaskCompletionSource<int> espera = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                canal.CandadoEscritura.Enter();
                try
                {
                    lock (_candadoProceso)
                    {
                        if (!ReferenceEquals(_canal, canal))
                            return CodigoCanalCerrado;

                        _escaner.Reiniciar(id);
                        _salidaActual = captura;
                        _esperaMarcador = espera;
                    }

                    Componer(canal, EscrituraEnum.CapturaPath, id, null);
                    if (!TryEnviarBajoCandado(canal))
                        throw new NativeSshException($"No se pudo escribir en el shell de {Destino.Clave}.");
                }
                finally
                {
                    SoltarCandadoEscritura(canal);
                }

                int codigo = await espera.Task.WaitAsync(token).ConfigureAwait(false);
                if (codigo != 0)
                    return codigo;

                byte[] bytes = new byte[(int)Math.Min(captura.Longitud, MaxBytesCapturaPath)];
                LecturaSalida lectura = captura.Leer(0, bytes);
                bool isCompleta = !lectura.HasDatosDescartados && lectura.Fin <= bytes.Length;
                ReadOnlySpan<byte> salida = bytes.AsSpan(0, lectura.Copiados);
                // El bash de la sesión es de Git Bash, MSYS2 o Cygwin (sin la versión de OpenSSH for Windows): la captura lo
                // delata en la cabecera de la identidad, antes de ningún comando.
                if (salida.IndexOf(MarcaIdentidadWindowsAscii) >= 0)
                    throw new NativeSshException(RespuestaWindows.DescribirBash(Destino.Clave));

                if (!isCompleta || !IdentidadShell.TryLeer(salida, id, canal.Testigo, out IdentidadShell identidad))
                    throw new NativeSshException($"El shell de {Destino.Clave} no devolvió su identificador de proceso ni confirmó el testigo de su canal al inicializarse (los necesita ssh_exec para detectar shells anidados o sustituidos con exec): puede que el shell no sea bash o que otro proceso escriba en el terminal. Vuelve a intentarlo; si se repite, ssh_reset_shell abre otro.");

                canal.Identidad = identidad;
                // El directorio de partida de la conexión (HomeDeLaConexion), también en un shell sin perfil: la medida de un
                // shell nuevo tiene que coincidir con la de la conexión y nunca restaura una que no lo tiene
                // (FijarHomeDeLaConexion); el shell usa siempre el de la conexión, no una copia (HomeDelShell).
                if (canal.Conexion is { } conexion)
                    _ = FijarHomeDeLaConexion(LectorCapturaHome.Leer(salida, id, MaxBytesDirectorioTrabajo), conexion);
                canal.IsHomeMedido = true;
                // El PATH de un shell sin perfil no es el del login: los canales exec siguen con el que tenían (RC1).
                if (canal.IsSinPerfil)
                    return codigo;

                if (!TryLeerPath(isCompleta, salida, id, out string? path, out string? motivo))
                    _logger.PathLoginDescartado(Destino.Clave, motivo);
                _pathLogin = path;
                return codigo;
            }
            finally
            {
                captura.Liberar();
            }
        }

        // Tras la captura, en su propia línea: las rutas de los procesos limpios y el estado del terminal (RutasShell). Sin
        // ellas el shell no abre (DescribirSinRutas).
        private async Task<int> CapturarRutasAsync(ShellAbierto canal, CancellationToken token)
        {
            Guid id = Guid.NewGuid();
            BufferSalida captura = new(MaxBytesCapturaPath, TimeProvider.System);
            TaskCompletionSource<int> espera = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                canal.CandadoEscritura.Enter();
                try
                {
                    lock (_candadoProceso)
                    {
                        if (!ReferenceEquals(_canal, canal))
                            return CodigoCanalCerrado;

                        _escaner.Reiniciar(id);
                        _salidaActual = captura;
                        _esperaMarcador = espera;
                    }

                    Componer(canal, EscrituraEnum.Rutas, id, null);
                    if (!TryEnviarBajoCandado(canal))
                        throw new NativeSshException($"No se pudo escribir en el shell de {Destino.Clave}.");
                }
                finally
                {
                    SoltarCandadoEscritura(canal);
                }

                int codigo = await espera.Task.WaitAsync(token).ConfigureAwait(false);
                if (codigo != 0)
                    return codigo;

                byte[] bytes = new byte[(int)Math.Min(captura.Longitud, MaxBytesCapturaPath)];
                LecturaSalida lectura = captura.Leer(0, bytes);
                if (lectura.HasDatosDescartados)
                    throw new NativeSshException(DescribirSinRutas("la salida de la medida no cupo"));
                if (!RutasShell.TryLeer(bytes.AsSpan(0, lectura.Copiados), id, CandidatasSudo, out RutasShell? rutas, out string motivo, Secretos))
                    throw new NativeSshException(DescribirSinRutas(motivo));
                // Solo en las pruebas: sus grabadores en lugar de las rutas medidas de env y bash (ProgramasPrueba), para ver
                // lo que el protocolo lanza por ellas. La longitud de línea se comprueba primero con las rutas reales medidas
                // (un grabador corto no puede tapar un bash real demasiado largo) y también con las efectivas.
                RutasShell rutasMedidas = rutas!;
                if (Programas?.GrabadorEnv is { } grabadorEnv)
                    rutas = rutas! with { Env = grabadorEnv };
                if (Programas?.GrabadorBash is { } grabadorBash)
                    rutas = rutas! with { Bash = grabadorBash };
                if (ComprobacionRutasPrueba?.Invoke(_opciones, rutas!) is { } rechazo)
                    throw new NativeSshException(rechazo);
                // Las líneas que el shell lee enteras llevan las rutas medidas: con un bash en una ruta muy larga, alguna pasaría
                // de lo que admite una línea del terminal, el terminal la cortaría y cada comando agotaría su plazo sin
                // ejecutarse. Se mide la más larga con estas rutas antes de enviar nada más.
                int lineaMedida = ConstructorComando.LineaMasLarga(rutasMedidas, canal.Identidad!.Value);
                if (lineaMedida > ConstructorComando.MaxBytesLineaTerminal)
                    throw new NativeSshException(DescribirRutaBashLarga(rutasMedidas.Bash, lineaMedida));
                int linea = ConstructorComando.LineaMasLarga(rutas!, canal.Identidad!.Value);
                if (linea > ConstructorComando.MaxBytesLineaTerminal)
                    throw new NativeSshException(DescribirRutaBashLarga(rutas!.Bash, linea));

                canal.Rutas = rutas;
                return codigo;
            }
            finally
            {
                captura.Liberar();
            }
        }

        // Tras las rutas: la red del prompt (ConstructorComando.EscribirRed). Su marcador lleva 0 si PROMPT_COMMAND quedó de
        // solo lectura con el valor enviado y lo comprobó un hijo del shell de la sesión; con otro código el shell no abre
        // (DescribirSinRed). Requiere la identidad y las rutas del canal.
        private async Task<int> FijarRedAsync(ShellAbierto canal, CancellationToken token)
        {
            Guid id = Guid.NewGuid();
            TaskCompletionSource<int> espera = new(TaskCreationOptions.RunContinuationsAsynchronously);
            canal.CandadoEscritura.Enter();
            try
            {
                lock (_candadoProceso)
                {
                    if (!ReferenceEquals(_canal, canal))
                        return CodigoCanalCerrado;

                    _escaner.Reiniciar(id);
                    _salidaActual = null;
                    _esperaMarcador = espera;
                }

                Componer(canal, EscrituraEnum.Red, id, null);
                if (!TryEnviarBajoCandado(canal))
                    throw new NativeSshException($"No se pudo escribir en el shell de {Destino.Clave}.");
            }
            finally
            {
                SoltarCandadoEscritura(canal);
            }

            int codigo = await espera.Task.WaitAsync(token).ConfigureAwait(false);
            return codigo is 0 or CodigoCanalCerrado ? codigo : throw new NativeSshException(DescribirSinRed(codigo));
        }

        private string DescribirRutaBashLarga(string bash, int linea) =>
            $"El shell de {Destino.Clave} no se ha abierto: el bash de la sesión está en una ruta demasiado larga ('{NativeSsh.Herramientas.HerramientasSsh.Sanear(bash)}', {bash.AsSpan().Count('/')} componentes). native_ssh lleva esa ruta en las líneas con que lanza sus procesos limpios y con ella alguna mediría {linea} bytes, más de los {ConstructorComando.MaxBytesLineaTerminal} que admite una línea del terminal: el terminal la cortaría y ningún comando llegaría a ejecutarse. Ese bash es el primero del PATH del perfil (el 'exec bash' de la apertura lo toma de ahí; p. ej. un directorio de spack, mise o EasyBuild delante del PATH). ssh_reset_shell con sinPerfil=true abre un shell sin ~/.profile ni ~/.bash_profile, con el bash del PATH por defecto (no basta si ese directorio lo pone ~/.bashrc); para el shell de siempre, pon ese directorio detrás de /usr/bin en el PATH del perfil.";

        // motivo: el de RutasShell.TryLeer, que ya tapó, acotó y escapó lo que cita del servidor (sin sanearlo otra vez: el recorte se
        // llevaba la comilla que cerraba la cita y podía partir un escape), o uno fijo.
        private string DescribirSinRutas(string motivo) =>
            $"El shell de {Destino.Clave} no se ha abierto: native_ssh lanza sus propios procesos por la ruta absoluta de bash, env, base64 y stty (para que ninguna función, alias ni cambio de PATH los sustituya) y no las encontró ({motivo}). Vuelve a intentarlo; si se repite, ese servidor no tiene esos programas en /usr/bin ni en /bin, o el bash de la sesión no es el del sistema.";

        private string DescribirSinRed(int codigo)
        {
            string causa = codigo switch
            {
                1 => "la comprobación no la hizo el shell de la sesión",
                2 => "el testigo del shell o PROMPT_COMMAND no quedaron de solo lectura",
                3 => "PROMPT_COMMAND no quedó con ese valor de solo lectura: el shell ya lo tenía de solo lectura, lo que pasa si el perfil lo dejó así y además el 'exec bash' de la apertura no se pudo hacer, p. ej. con un PATH sin bash",
                4 => "el testigo del shell o PROMPT_COMMAND llegarían al entorno de los procesos que lance",
                5 => "la comprobación en modo POSIX no llegó a hacerse; pasa con un 'readonly POSIXLY_CORRECT' del perfil si además el 'exec bash' de la apertura no se pudo hacer, p. ej. con un PATH sin bash",
                _ => $"código {codigo}"
            };
            return $"El shell de {Destino.Clave} no se ha abierto: native_ssh deja PROMPT_COMMAND de solo lectura con su propio valor (así lo tecleado con ssh_input no se ejecuta aunque bash abandone la línea de un comando) y no pudo comprobar que quedara así ({causa}). Si lo fija el perfil (~/.bashrc, ~/.bash_profile, /etc/profile, /etc/bash.bashrc), ssh_reset_shell con sinPerfil=true abre un shell sin él.";
        }

        // La entrada relativa que cita el motivo, del servidor y de hasta lo que da la captura, va tapada con los secretos de la
        // sesión, los del contexto y los de las demás abiertas (FiltroTapado.TaparTrozo), buscados en el PATH entero (un secreto
        // con ':' queda partido entre dos entradas), y acotada después como los demás textos libres del servidor en el log
        // (AcotarTextoLibre): antes iba entera, hasta 16 KiB en una línea, y sin tapar hasta el proveedor. Las abiertas, sin que
        // ninguna se libere a mitad (SecretosVivos.ConLasAbiertas): una que se liberaba a la vez ya no deja la entrada entera
        // como la marca.
        private bool TryLeerPath(bool isCompleta, ReadOnlySpan<byte> salida, Guid id, [NotNullWhen(true)] out string? path, [NotNullWhen(false)] out string? motivo)
        {
            if (isCompleta)
                return LectorCapturaPath.TryLeer(salida, id, out path, out motivo, (texto, inicio, longitud) => NativeSsh.Herramientas.HerramientasSsh.AcotarTextoLibre(NativeSsh.Transporte.FiltroTapado.TaparTrozo(texto, inicio, longitud, Secretos)));

            path = null;
            motivo = $"la salida de la captura superó {MaxBytesCapturaPath} bytes";
            return false;
        }
    }
}

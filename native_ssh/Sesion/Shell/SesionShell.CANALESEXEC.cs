using System.Net;
using System.Text;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Seguridad;
using NativeSsh.Transporte;

namespace NativeSsh.Sesion.Shell
{
    public sealed partial class SesionShell
    {
        // Hasta dónde llegó una lectura cuyo límite local venció: Apertura es el canal pedido sin que el servidor lo haya
        // confirmado (puede que la petición ni siquiera haya salido si la conexión no acepta datos); Canal, confirmado.
        private enum EtapaExecEnum
        {
            Cupo,
            Conexion,
            Apertura,
            Canal
        }

        // Canal exec sobre la conexión de la sesión, sin pasar por la cola del shell. 'timeout' cubre la espera de cupo,
        // la conexión (si no la hay) y la ejecución; al agotarse se cierra el canal y se lanza NativeSshException.
        // La operación termina al agotarse el límite local aunque la apertura del canal siga sin respuesta del servidor o
        // su proceso remoto siga vivo: el canal conserva su cupo hasta que el servidor lo cierra de verdad (como mucho al
        // vencer su plazo remoto), para no superar el MaxSessions del servidor con canales que ya nadie usa. Las lecturas
        // que esperan ese cupo fallan al vencer su propio límite y lo dicen.
        // Las lecturas (ssh_read_file, ssh_search, la vista previa de una salida guardada…) usan este: de su stderr, la traza
        // solo lleva el tamaño, porque un perfil que manda stdout a stderr ('exec 1>&2' en ~/.bashrc) llevaría ahí lo leído.
        // Los scripts de control de native_ssh (borrados, limpieza), EjecutarExecControlAsync.
        // isDirectorioExigido: el script usa una ruta relativa al directorio de trabajo; si ese directorio ya no existe o no se
        // puede atravesar, no se ejecuta (NativeSshException con MensajeDirectorioPerdido) en lugar de resolverla contra $HOME.
        // instantanea: el directorio con que trabaja la llamada (el de la instantánea, aunque el de la sesión ya sea otro); sin
        // ella, el de la sesión al abrir el canal. Una instantánea de otra sesión no se usa: error sin enviar nada.
        public Task<ResultadoCanalExec> EjecutarExecAsync(string script, TimeSpan timeout, CancellationToken cancellationToken, bool isDirectorioExigido = false, InstantaneaDirectorio? instantanea = null, EscrituraPedida? escritura = null) =>
            instantanea is not null && !ReferenceEquals(instantanea.Sesion, this)
                ? throw new NativeSshException(MensajeSinLaSesion(instantanea.Sesion), new OtraSesionException())
                : EjecutarExecAsync(script, timeout, escritura, isErroresEnTraza: false, cancellationToken, isDirectorioExigido: isDirectorioExigido, instantanea: instantanea);

        // Una lectura con una ruta relativa sin directorio fijado en una conexión que no tiene directorio de partida
        // (DescribirSinHome, con la causa medida).
        internal static string MensajeLecturaSinHome(CapturaHome? home) =>
            $"No se ha hecho: la ruta es relativa, no hay directorio de trabajo fijado con ssh_set_cwd y {DescribirSinHome(home)}, así que native_ssh no sabe a qué directorio se refiere. Pasa la ruta absoluta, o fija antes un directorio con ssh_set_cwd (con una ruta absoluta).{RecuperacionSinHome(home)}";

        // El directorio de partida de la conexión (HomeDeLaConexion): el ya medido o, si aún no, el que da un canal exec con el
        // fragmento de la captura (ConstructorComando.ScriptHomeCuenta), sin abrir el shell (sin login ni terminal, también en
        // un destino de solo lectura). Con MaxSessions 1 y el shell abierto no se llega aquí: el shell ya lo midió al abrirse.
        // Si el canal no responde como debe, NativeSshException sin hacer nada más. escritura: la de una herramienta que escribe,
        // para que el canal compruebe antes de abrirse si la conexión es de solo lectura (no se mide nada en ella si lo es).
        // Una medida de una conexión que ya no es la de la sesión (cayó y otra la sustituyó mientras se medía) no cuenta
        // (FijarHomeDeLaConexion): se vuelve a mirar el de la conexión de ahora, ya medido o midiéndolo en ella. Antes se
        // devolvía la de la conexión vieja, y lo que la pidió seguía con ella en la nueva.
        internal async Task<CapturaHome> HomeDeLaConexionAsync(TimeSpan timeout, CancellationToken cancellationToken, EscrituraPedida? escritura = null)
        {
            for (int intento = 0; intento < MaxMedidasHome; intento++)
            {
                if (HomeDeLaConexion is { } medido)
                    return medido;

                Guid id = Guid.NewGuid();
                string nonce = ConstructorComandoExec.CrearNonce();
                string comando = ConstructorComandoExec.Construir(ConstructorComando.ScriptHomeCuenta(id, Destino.Usuario), null, timeout, nonce, _pathLogin, isConEntrada: false);
                IConexionSsh? usada = null;
                ResultadoCanalExec resultado = await EjecutarCanalExecAsync(comando, nonce, timeout, escritura, isErroresEnTraza: false, (conexion, confirmar, token) =>
                {
                    usada = conexion;
                    return conexion.EjecutarExecAsync(comando, _opciones.MaxBytesSalidaPorPeticion, confirmar, token);
                }, cancellationToken).ConfigureAwait(false);
                // Lo que dio el canal solo sirve para leer la medida (que es una copia): a cero después, también si no vale.
                try
                {
                    if (resultado.HasExcedidoTope || resultado.CodigoSalida != 0 || usada is null)
                        throw new NativeSshException($"No se pudo saber el directorio de la cuenta en {Destino.Clave} (el canal que lo mide terminó con el código {resultado.CodigoSalida?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "ninguno"}{(resultado.HasExcedidoTope ? " y una salida demasiado larga" : string.Empty)}). No se ha hecho nada: pasa la ruta absoluta.");

                    if (FijarHomeDeLaConexion(LectorCapturaHome.Leer(resultado.Salida.Span, id, MaxBytesDirectorioTrabajo, isDelCanal: true), usada) is { } vale)
                        return vale;
                }
                finally
                {
                    resultado.Borrar();
                }
            }

            throw new NativeSshException($"No se pudo saber el directorio de la cuenta en {Destino.Clave} (la conexión se sustituyó por otra mientras se medía, {MaxMedidasHome} veces seguidas). No se ha hecho nada: pasa la ruta absoluta.");
        }

        // Intentos de HomeDeLaConexionAsync: cada uno que no cuenta es una conexión que cayó y otra que la sustituyó mientras se
        // medía; tres seguidos son una conexión que no se sostiene.
        private const int MaxMedidasHome = 3;

        // Un script de control (no lee archivos del usuario): la traza lleva también los primeros 256 bytes de su stderr. Son
        // los borrados de lo que native_ssh dejó en el servidor (temporales de subida, salidas guardadas): solo van por la
        // conexión viva de la sesión; si cayó, no se vuelve a conectar (la conexión nueva podría ir a otra máquina, también a una
        // de solo lectura) y se lanza NativeSshException sin enviar nada. Tampoco se envía si esa conexión va a un destino de
        // solo lectura o no se puede comprobar si va (ExigirConexionParaBorrarAsync).
        public Task<ResultadoCanalExec> EjecutarExecControlAsync(string script, TimeSpan timeout, CancellationToken cancellationToken) =>
            EjecutarExecAsync(script, timeout, escritura: null, isErroresEnTraza: true, cancellationToken, isSinReconectar: true);

        // Un script de control de una interrupción: quién lee el terminal (QuienLeeAsync) y el SIGHUP de antes de cerrar (TryColgarAsync). No hace
        // cola detrás de las lecturas en curso, que pueden durar minutos y llenan el cupo cuando el modelo lanza varias con una orden en marcha: sin
        // esa respuesta se escribía en el terminal aunque otro programa lo estuviera leyendo (TomarPlazaAsync). Con el MaxSessions del servidor justo
        // para ellas (5 con las cuatro), el servidor rechaza ese canal de más, y entonces sí espera a que acabe una, dentro de lo que dé 'cancellationToken'.
        private async Task<ResultadoCanalExec> EjecutarExecDeInterrupcionAsync(string script, TimeSpan timeout, CancellationToken cancellationToken)
        {
            try
            {
                return await EjecutarExecAsync(script, timeout, escritura: null, isErroresEnTraza: true, cancellationToken, isSinReconectar: true, isInterrupcion: true).ConfigureAwait(false);
            }
            catch (NativeSshException ex) when (ex.InnerException is CanalRechazadoException && _cupoExec.CurrentCount == 0)
            {
                DepuracionInterna.Escribir($"el servidor rechazó el canal de más, con todas las plazas ocupadas; se espera una: {ex.GetType().Name}: {ex.Message}");
                return await EjecutarExecControlAsync(script, timeout, cancellationToken).ConfigureAwait(false);
            }
        }

        // Un script que solo lee pero que lleva una escritura (el temporal del candado del sondeo de ssh_info): antes de abrir el
        // canal se comprueba con la dirección de la conexión que el destino no es de solo lectura (ConexionSoloLecturaException
        // si lo es, sin enviar nada). De su stderr, la traza solo lleva el tamaño, como en las lecturas.
        public Task<ResultadoCanalExec> EjecutarExecConEscrituraAsync(string script, TimeSpan timeout, EscrituraPedida escritura, CancellationToken cancellationToken) =>
            EjecutarExecAsync(script, timeout, escritura, isErroresEnTraza: false, cancellationToken);

        private async Task<ResultadoCanalExec> EjecutarExecAsync(string script, TimeSpan timeout, EscrituraPedida? escritura, bool isErroresEnTraza, CancellationToken cancellationToken, bool isSinReconectar = false, bool isDirectorioExigido = false, InstantaneaDirectorio? instantanea = null, bool isInterrupcion = false)
        {
            string nonce = ConstructorComandoExec.CrearNonce();
            string? path = _pathLogin;
            string? directorio = instantanea is null ? _directorioTrabajo : instantanea.Directorio;
            // Una ruta relativa sin directorio fijado parte del directorio de partida de la conexión, como las escrituras
            // (HomeDeLaConexion, medido ahora si aún no lo está): el canal recibe esa ruta absoluta y, si ya no existe, no se
            // ejecuta; sin directorio de partida no se envía nada. Antes, sin shell (y siempre en solo lectura) el canal se fiaba
            // de su propio $HOME y del directorio en que lo dejaba el perfil.
            bool isEnHome = isDirectorioExigido && string.IsNullOrEmpty(directorio);
            if (isEnHome)
            {
                CapturaHome home = await HomeDeLaConexionAsync(timeout, cancellationToken, escritura).ConfigureAwait(false);
                directorio = home.Directorio ?? throw new NativeSshException(MensajeLecturaSinHome(home));
            }

            DepuracionInterna.Escribir($"destino={Destino.Clave} timeout={timeout} nonce={nonce} directorio={directorio ?? "-"} script={ParametroTraza.Acotar(script)}");
            string comando = ConstructorComandoExec.Construir(script, directorio, timeout, nonce, path, isConEntrada: false, isDirectorioExigido);
            ResultadoCanalExec resultado = await EjecutarCanalExecAsync(comando, nonce, timeout, escritura, isErroresEnTraza, (conexion, confirmar, token) => conexion.EjecutarExecAsync(comando, _opciones.MaxBytesSalidaPorPeticion, confirmar, token), cancellationToken, isSinReconectar, isInterrupcion).ConfigureAwait(false);
            if (isDirectorioExigido && ConstructorComandoExec.LeerSinDirectorio(resultado.CodigoSalida, resultado.Salida.Span) is { } isInexistente)
            {
                // No se entrega: lo que llegó, a cero.
                resultado.Borrar();
                throw new NativeSshException(isEnHome ? MensajeDirectorioPerdido(null, isInexistente, isComando: false, home: directorio) : MensajeDirectorioPerdido(directorio, isInexistente, isComando: false), new DirectorioPerdidoException());
            }

            return resultado with { PathLogin = path };
        }

        // Antes de cada borrado de lo que native_ssh dejó en el servidor, por la conexión ya abierta de la sesión: esa conexión
        // pudo rehacerla otra herramienta (una lectura, permitida en solo lectura, vuelve a conectar sin comprobar el modo) a una
        // dirección que ya es de solo lectura, o ssh_set_readonly pudo proteger la suya. Se comprueba su dirección con las dos
        // listas, sin volver a conectar; si es de solo lectura o no se puede comprobar, no se envía nada: NativeSshException con
        // ConexionSoloLecturaException dentro, para que quien borra diga qué queda y dónde.
        internal async Task ExigirConexionParaBorrarAsync(IConexionSsh conexion, CancellationToken token)
        {
            if (!_opciones.HasSoloLectura)
                return;

            IPAddress? direccion = conexion.DireccionRemota;
            if (await DestinosSoloLectura.RechazoAsync(_opciones, Destino, new ExtremoConectado(direccion), "borrado", ComprobacionEnum.AntesDeEnviar, token).ConfigureAwait(false) is { } rechazo)
                throw new NativeSshException(SinBorrarEnSoloLectura(rechazo.IsSinComprobar, direccion), new ConexionSoloLecturaException(rechazo.IsSinComprobar));
        }

        // Lo que no se envía para borrar lo que native_ssh dejó en el servidor cuando la conexión de la sesión va a un destino de
        // solo lectura (isSinComprobar: no se pudo comprobar si va).
        internal string SinBorrarEnSoloLectura(bool isSinComprobar, IPAddress? direccion)
        {
            string conexion = $"la conexión de la sesión con {Destino.Clave}{(direccion is null ? string.Empty : $" (a {direccion})")}";
            return isSinComprobar
                ? $"No se ha enviado: no se pudo comprobar si {conexion} va a un destino de solo lectura y native_ssh no borra nada sin comprobarlo."
                : $"No se ha enviado: {conexion} va a un destino de solo lectura y native_ssh no borra nada en él, tampoco lo que dejó en el servidor.";
        }

        // El canal exec de EjecutarExecAsync y de EjecutarExecConFlujoAsync: 'abrir' lo ejecuta sobre la conexión.
        // escritura (las de ssh_upload_file por canales exec o sftp): antes de abrir el canal se comprueba con la dirección de
        // la conexión que el destino pedido no es de solo lectura, como hace el shell con las escrituras.
        // isSinReconectar: solo con la conexión viva de la sesión (EjecutarExecControlAsync).
        // isInterrupcion: sin hacer cola en el cupo (EjecutarExecDeInterrupcionAsync, el único que lo pide).
        private async Task<ResultadoCanalExec> EjecutarCanalExecAsync(string comando, string nonce, TimeSpan timeout, EscrituraPedida? escritura, bool isErroresEnTraza, Func<IConexionSsh, Action, CancellationToken, Task<ResultadoCanalExec>> abrir, CancellationToken cancellationToken, bool isSinReconectar = false, bool isInterrupcion = false)
        {
            if (IsCerrando)
                throw new NativeSshException(MensajeCerrada);

            // El script se acota en el servidor con 'timeout'; el límite local, algo mayor, solo actúa si el servidor
            // no responde (o no tiene 'timeout') y cubre la espera de cupo y la conexión.
            using CancellationTokenSource limite = new(timeout + MargenLimiteLocalExec);
            using CancellationTokenSource enlazado = CancellationTokenSource.CreateLinkedTokenSource(limite.Token, cancellationToken, _cierre.Token);
            CancellationToken token = enlazado.Token;
            SemaphoreSlim cupo = _cupoExec;
            bool isCupoTomado = false;
            bool isCanalContado = false;
            EtapaExecEnum etapa = EtapaExecEnum.Cupo;
            Task<ResultadoCanalExec>? ejecucion = null;
            AperturaExec? apertura = null;
            bool isEntregado = false;
            try
            {
                cupo = await TomarPlazaAsync(isInterrupcion, token).ConfigureAwait(false);
                isCupoTomado = true;
                AlTomarCupoExecPrueba?.Invoke();
                // WaitAsync da por buena la espera si el sitio llega a la vez que la cancelación (al cerrarse la sesión, los que lo
                // ocupan lo sueltan justo entonces): lo ya cancelado no se envía.
                token.ThrowIfCancellationRequested();
                etapa = EtapaExecEnum.Conexion;
                IConexionSsh conexion = isSinReconectar
                    ? _conexion is { IsConectada: true } viva ? viva : throw new NativeSshException(SinReconectarParaBorrar)
                    : await ObtenerConexionAsync(token).ConfigureAwait(false);
                ExigirServidorNoWindows(conexion);
                if (escritura is { } pedida)
                    await ExigirConexionEscribibleAsync(conexion, pedida, token).ConfigureAwait(false);
                if (isSinReconectar)
                    await ExigirConexionParaBorrarAsync(conexion, token).ConfigureAwait(false);
                _ = Interlocked.Increment(ref _canalesExecActivos);
                isCanalContado = true;
                etapa = EtapaExecEnum.Apertura;
                apertura = new AperturaExec(this);
                ejecucion = abrir(conexion, apertura.Confirmar, token);
                // Con sus arrays apuntados antes de recortar nada: quien reciba el resultado los pone a cero cuando acaba con él
                // (ResultadoCanalExec.Borrar), y aquí mismo si no se entrega (lo que llegó no era del programa, o no cuadra).
                ResultadoCanalExec resultado = (await ejecucion.WaitAsync(token).ConfigureAwait(false)).ConBuferes();
                try
                {
                    ResultadoCanalExec entregado = ExigirProgramaArrancado(resultado, nonce, comando.Length, isErroresEnTraza) with { HuellaHost = conexion.HuellaHost, Extremo = new ExtremoConectado(conexion.DireccionRemota) };
                    isEntregado = true;
                    return entregado;
                }
                catch
                {
                    resultado.Borrar();
                    throw;
                }
            }
            catch (Exception ex) when (IsCerrando && !cancellationToken.IsCancellationRequested && !(etapa == EtapaExecEnum.Conexion && IsFalloRealDeLaConexion(ex)))
            {
                // Con la sesión cerrándose, el fallo del canal (cancelación, objeto liberado, conexión cerrada) es
                // consecuencia del cierre: no se muestra el error crudo de SSH.NET. No el de la conexión que falló de verdad
                // (IsFalloRealDeLaConexion): sigue con su diagnóstico.
                DepuracionInterna.Escribir($"la sesión se cerró durante el canal exec (etapa {etapa}): {ex.GetType().Name}: {ex.Message}");
                // Con la apertura ya pedida, la orden pudo llegar al servidor y ejecutarse, o no: lo dice la de dentro
                // (CanalCortadoPorElCierreException). Antes de pedirla, seguro que no.
                throw new NativeSshException(MensajeCerradaDuranteLaOperacion, etapa == EtapaExecEnum.Apertura ? new CanalCortadoPorElCierreException(ex) : ex);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                DepuracionInterna.Escribir($"límite local del canal exec agotado (etapa {etapa}, confirmada={apertura?.IsConfirmada}): {ex.GetType().Name}: {ex.Message}");
                string mensaje = DescribirTiempoAgotadoExec(etapa == EtapaExecEnum.Apertura && apertura is { IsConfirmada: true } ? EtapaExecEnum.Canal : etapa, timeout);
                // Con la apertura ya pedida, la orden pudo llegar al servidor y ejecutarse, o no (IsOrdenPedidaSinResultado).
                // Antes de pedirla, seguro que no.
                throw new NativeSshException(mensaje) { IsOrdenPedidaSinResultado = etapa == EtapaExecEnum.Apertura };
            }
            catch (EntradaSinLeerException ex)
            {
                // Con código 0 y la entrada sin leer entera: si ni siquiera arrancó el programa, fue el shell de login, que salió
                // antes (ExigirProgramaArrancado lo dice); si arrancó, el error del adaptador.
                DepuracionInterna.Escribir($"código 0 con la entrada sin leer entera: {ex.GetType().Name}: {ex.Message} ({ex.InnerException?.GetType().Name}: {ex.InnerException?.Message})");
                try
                {
                    _ = ExigirProgramaArrancado(ex.Resultado, nonce, comando.Length, isErroresEnTraza, isExigirFin: false);
                }
                finally
                {
                    ex.Resultado.Borrar();
                }

                throw new NativeSshException($"Falló el canal exec en {Destino.Clave}: {ex.Message}", ex);
            }
            catch (PeticionExecRechazadaException ex)
            {
                DepuracionInterna.Escribir($"petición exec rechazada (longitud {comando.Length}): {ex.GetType().Name}: {ex.Message}");
                throw new NativeSshException(DescribirPeticionExecRechazada(comando.Length), ex);
            }
            catch (CanalRechazadoException ex)
            {
                // Este canal ya cuenta en _canalesExecActivos: no es uno de los que ocupan sesiones.
                DepuracionInterna.Escribir($"canal exec rechazado (activos={_canalesExecActivos}): {ex.GetType().Name}: {ex.Message}");
                AnotarCanalRechazado();
                AnotarSiSoloElShell(lecturasPropias: isCanalContado ? 1 : 0, _conexion);
                throw new NativeSshException(DescribirCanalExecRechazado(lecturasPropias: isCanalContado ? 1 : 0), ex);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or NativeSshException))
            {
                // El mensaje del adaptador (de SSH.NET o de .NET), imprevisto, puede traer texto del servidor: escapado como en
                // «No se pudo conectar» (EscaparMensajeExcepcion).
                DepuracionInterna.Escribir($"falló el canal exec (etapa {etapa}): {ex.GetType().Name}: {ex.Message}");
                // Con la apertura ya pedida (la conexión cae a mitad, p. ej.), la orden pudo llegar al servidor y ejecutarse, o no.
                throw new NativeSshException($"Falló el canal exec en {Destino.Clave}: {NativeSsh.Herramientas.HerramientasSsh.EscaparMensajeExcepcion(ex, Secretos)}", ex) { IsOrdenPedidaSinResultado = etapa == EtapaExecEnum.Apertura };
            }
            finally
            {
                AntesDeLiberarCanalExecPrueba?.Invoke();
                if (ejecucion is { IsCompleted: false })
                    _ = LiberarCanalExecAlCerrarseAsync(ejecucion, apertura, cupo);
                else
                {
                    // El canal terminó y su resultado no se entregó (la espera venció o se canceló justo al terminar, o la sesión se
                    // cerraba con la entrada sin leer entera): nadie más lo tiene, a cero.
                    if (!isEntregado && ejecucion is not null)
                        BorrarSinEntregar(ejecucion);
                    apertura?.Terminar();
                    LiberarCanalExec(isCupoTomado, isCanalContado, cupo);
                }
            }
        }

        // Espera su turno en el cupo y devuelve de cuál es la plaza, para soltarla ahí. La de una interrupción no espera: una de las cuatro si la hay
        // libre y, si no, la suya; si el servidor aún no ha cerrado el canal anterior de esa plaza, hace cola como los demás.
        private async Task<SemaphoreSlim> TomarPlazaAsync(bool isInterrupcion, CancellationToken token)
        {
            if (isInterrupcion)
            {
                if (_cupoExec.Wait(0, CancellationToken.None))
                    return _cupoExec;
                if (_cupoInterrupcion.Wait(0, CancellationToken.None))
                    return _cupoInterrupcion;
            }

            await _cupoExec.WaitAsync(token).ConfigureAwait(false);
            return _cupoExec;
        }

        // El resultado de un canal ya terminado que no se entregó: el suyo o el de su EntradaSinLeerException.
        private static void BorrarSinEntregar(Task<ResultadoCanalExec> ejecucion)
        {
            if (ejecucion.IsCompletedSuccessfully)
                ejecucion.Result.Borrar();
            else if (ejecucion.Exception?.InnerException is EntradaSinLeerException sinLeer)
                sinLeer.Resultado.Borrar();
        }

        // Solo para pruebas: se llama al empezar el 'finally' de EjecutarCanalExecAsync, para terminar ahí el canal (lo que en
        // producción solo coincide por una carrera).
        internal Action? AntesDeLiberarCanalExecPrueba { get; set; }

        // Solo para pruebas: se llama con el sitio recién cogido, el de un canal exec o el de uno sftp, para cancelar ahí a quien
        // lo esperaba (lo que en producción solo coincide por una carrera).
        internal Action? AlTomarCupoExecPrueba { get; set; }

        // Un servidor que anunció OpenSSH for Windows no recibe ningún canal exec ni sftp, tenga el shell que tenga (cmd,
        // PowerShell, Git Bash o el bash de WSL): las herramientas suponen la semántica de Linux. Se rechaza antes de abrirlo.
        private void ExigirServidorNoWindows(IConexionSsh conexion)
        {
            if (conexion.IsServidorWindows)
                throw new NativeSshException(RespuestaWindows.DescribirServidor(Destino.Clave));
        }

        // Lo que devolvió el programa de ConstructorComandoExec, sin sus marcas de inicio (la de stdout la quita el adaptador:
        // IsMarcaSalida). Con cualquiera de las dos, el programa arrancó: un perfil puede cerrar o redirigir una de sus salidas
        // sin terminar el shell de login. Sin ninguna, lo que llegó es del shell de login: un comando truncado (WS2), un
        // servidor sin bash, un bash de Git Bash, MSYS2 o Cygwin o, si no es ninguno de esos, un shell de login que terminó antes (p. ej. un
        // 'exit' en ~/.bashrc, con código 0 y nada escrito) o que cerró o redirigió las dos salidas (entonces el programa pudo
        // ejecutarse sin que se vea). Siempre es un error: devolverlo como del script hacía responder a las lecturas «vacío» o
        // «no hay nada», y dar por hechos los borrados. Solo pasan sin marca una salida por encima del tope (llega sin nada) y
        // un canal que terminó sin código: los dice quien lee (EjecutarLecturaAsync).
        private ResultadoCanalExec ExigirProgramaArrancado(ResultadoCanalExec resultado, string nonce, int longitudComando, bool isErroresEnTraza, bool isExigirFin = true)
        {
            // De stdout, solo su tamaño: es el contenido de las lecturas (ssh_read_file, ssh_search, la vista previa de una salida
            // guardada), que no entra en la traza. De stderr, el tamaño y, solo en los scripts de control (isErroresEnTraza), como
            // mucho sus primeros 256 bytes (errores y marcas): en una lectura, un perfil que manda stdout a stderr lo llenaría
            // con lo leído.
            DepuracionInterna.Escribir($"destino={Destino.Clave} codigo={resultado.CodigoSalida} senal={resultado.SenalSalida} isTope={resultado.HasExcedidoTope} isMarcaSalida={resultado.IsMarcaSalida} bytesSalida={resultado.Salida.Length} bytesErrores={resultado.Errores.Length}{(isErroresEnTraza ? $" errores={Convert.ToHexString(resultado.Errores.Span[..Math.Min(resultado.Errores.Length, 256)])}" : string.Empty)} longitudComando={longitudComando}");
            // El programa arrancó con todos sus argumentos (ConstructorComandoExec): sus marcas no son del script, ni lo que el
            // shell de login escribiera en stderr antes que la suya.
            bool isMarcaErrores = ConstructorComandoExec.TryQuitarMarcaInicio(resultado.Errores, nonce, out ReadOnlyMemory<byte> errores);
            // La de stdout solo cuenta con el nonce de esta llamada.
            bool isMarcaSalida = resultado.IsMarcaSalida && string.Equals(resultado.NonceInicio, nonce, StringComparison.Ordinal);

            // La de stderr también en stdout, delante de la de stdout (un '2>&1' en el perfil) o detrás (un 'tee' que la repite,
            // tarde o a las dos salidas a la vez), llegue o no también por stderr: el perfil mezcla los errores con la salida y
            // cualquier aviso del script pasaría por dato: error con la causa, nunca una mezcla silenciosa. Tan
            // tarde que llega detrás de la línea de fin del programa, está en Fin y no en Salida (ni en el flujo): es la misma
            // mezcla, no un perfil que escribe después de la orden.
            // Al revés, la línea de inicio de stdout en stderr con la marca de stdout en su sitio: un 'tee /dev/stderr' que repite
            // stdout en stderr; lo que dé stderr no son solo errores del script.
            if (isMarcaSalida && (resultado.IsMarcaErroresDelante || resultado.IsMarcaErroresEnFlujo || ConstructorComandoExec.IsMarcaErroresEnSalida(resultado.Salida.Span, nonce)
                || ConstructorComandoExec.IsMarcaErroresEnSalida(resultado.Fin.Span, nonce) || ConstructorComandoExec.ContieneInicio(resultado.Errores.Span, nonce)))
                throw new NativeSshException(DescribirErroresEnLaSalida(), new ErroresEnLaSalidaException());

            // Lo que llegó por stderr detrás de la línea de fin de stderr lo escribió el shell de login después de la orden (con
            // stdout en su sitio: con stdout en stderr, 'exec 1>&2', la de fin de stdout va detrás y es la salida perdida).
            bool isFinErrores = false;
            if (isMarcaErrores && isMarcaSalida && ConstructorComandoExec.TryQuitarFinErrores(errores, nonce, out ReadOnlyMemory<byte> erroresDelante, out bool isAlgoDetras))
            {
                if (isAlgoDetras && isExigirFin)
                    throw new NativeSshException(DescribirSalidaDespues(), new SalidaSinFinException());
                errores = erroresDelante;
                isFinErrores = true;
            }

            // Un perfil que corta stderr ('exec 2> >(head -c N >&2)') deja al final un trozo de una línea del programa: de la de fin
            // de stderr si llegó la de inicio, de la de inicio si no. Se quita (no es un error del script ni se cita) y el resultado
            // dice que stderr llegó cortado (IsErroresCortados), para que quien lea dé esa causa si no queda ningún error
            // Con el nonce de la llamada: nada del script lo imita.
            int trozoErrores = isFinErrores ? 0 : isMarcaErrores
                ? ConstructorComandoExec.LongitudTrozoFinal(errores.Span, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFinErrores(nonce)), ConstructorComandoExec.PrefijoMarcaFinErrores.Length)
                : ConstructorComandoExec.LongitudTrozoFinal(errores.Span, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaErrores(nonce)), ConstructorComandoExec.PrefijoMarcaErrores.Length);
            bool isErroresCortados = trozoErrores > 0;
            errores = errores[..^trozoErrores];
            // Sin la línea de fin de stderr (lo cortó o lo cerró el perfil, o el canal con flujo tiró lo que pasaba de su tope), a
            // lo que llegó pudo faltarle el final, y puede acabar a mitad de un secreto. Salvo si lo que quedaba al final era un
            // trozo de esa línea (con la de inicio llegada, trozoErrores es de la de fin): el corte cayó en ella y lo de delante
            // llegó entero. El corte justo antes de ella, o un stderr que llena el tope, no se distinguen: pudo faltar el final.
            bool isErroresIncompletos = !isFinErrores && !(isMarcaErrores && trozoErrores > 0);
            // Solo la de stderr: el programa se ejecutó, pero su stdout no llegó (el perfil lo cerró o lo redirigió: 'exec >&-',
            // 'exec >/dev/null', 'exec 1>&2'). Nada de lo que devuelva es fiable (ni sus errores, que con '1>&2' traen su salida
            // y sus marcas): error con esa causa, también para quien tenga un efecto (no se sabe si se hizo). Por encima del tope
            // no llega nada y lo dice quien lee.
            if (isMarcaErrores)
                return isMarcaSalida || resultado.HasExcedidoTope
                    ? ExigirFin(resultado with { Errores = errores, IsMarcaErrores = true, IsErroresCortados = isErroresCortados, IsErroresIncompletos = isErroresIncompletos }, nonce, isExigirFin)
                    : throw new NativeSshException(DescribirSalidaPerdida(resultado.CodigoSalida), new SalidaPerdidaException());

            // Solo la de stdout (el perfil cerró o tiró stderr: 'exec 2>/dev/null', 'exec 2>&-'): el programa arrancó.
            if (isMarcaSalida)
                return ExigirFin(resultado with { Errores = errores, IsErroresCortados = isErroresCortados, IsErroresIncompletos = isErroresIncompletos }, nonce, isExigirFin);

            // Ninguna de las dos en su sitio, pero sí cruzadas: la de stderr en stdout o la de stdout (con el nonce de la llamada) en
            // stderr. El programa arrancó y el perfil intercambia o mezcla las salidas ('exec 3>&1 1>&2 2>&3', un 'script' que
            // las junta en un terminal): error con esa causa, sin citar lo que llegó (que es la salida del script, no del perfil).
            if (ConstructorComandoExec.IsMarcaErroresEnSalida(resultado.Recortado.Span, nonce) || ConstructorComandoExec.ContieneInicio(resultado.Errores.Span, nonce))
                throw new NativeSshException(DescribirErroresEnLaSalida(), new ErroresEnLaSalidaException());

            // Ninguna de las dos, pero sí un trozo de la línea de inicio de stderr al final de stderr o de la de stdout al final de lo
            // que llegó por stdout: el perfil corta las dos salidas ('exec > >(head -c N) 2> >(head -c N >&2)') y el programa
            // arrancó (lo que llega es el principio de sus líneas). Error con esa causa, sin citar el trozo; nunca «terminó antes».
            if (isErroresCortados || ConstructorComandoExec.LongitudTrozoFinal(resultado.Recortado.Span, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaInicio(nonce)), ConstructorComandoExec.PrefijoMarcaInicio.Length) > 0)
                throw new NativeSshException(DescribirSalidasCortadas(resultado.CodigoSalida), new SalidaPerdidaException());

            // El bash del programa es de Git Bash, MSYS2 o Cygwin (un sshd sin la versión de OpenSSH for Windows); el programa
            // lo vio antes de ejecutar nada.
            if (ConstructorComandoExec.IsWindows(resultado.CodigoSalida, resultado.Salida.Span, resultado.Errores.Span))
                throw new NativeSshException(RespuestaWindows.DescribirBash(Destino.Clave));

            // WS2: el servidor truncó la línea de órdenes; el programa lo vio antes de ejecutar nada.
            if (ConstructorComandoExec.IsTruncado(resultado.CodigoSalida, resultado.Salida.Span, resultado.Errores.Span))
                throw new NativeSshException(DescribirComandoTruncado(longitudComando));

            // Sin bash en el servidor, el shell del usuario (con -c, sin login) no encuentra el 'bash' del comando: 127,
            // nada en stdout y su error en stderr. Se dice la causa en lugar de devolver ese stderr crudo.
            return resultado is { CodigoSalida: 127, Salida.IsEmpty: true } && RespuestaSinBash.BuscarLinea(TapadoSecretos.ATextoSinTrozo(resultado.Errores.Span, resultado.Errores.Length, isFinalIncompleto: false, Secretos), Secretos) is { } faltaBash
                ? throw new NativeSshException(RespuestaSinBash.Describir(Destino.Clave, faltaBash, isLogin: false))
                : resultado is { HasExcedidoTope: false, CodigoSalida: { } codigo }
                ? throw new NativeSshException(DescribirShellSinPrograma(codigo, resultado.Errores.Span), new ProgramaSinMarcaInicioException())
                : resultado;
        }

        // El error de un canal exec sin ninguna marca de inicio de su programa (ExigirProgramaArrancado): el programa pudo
        // ejecutarse igual si el perfil cerró o redirigió las dos salidas, así que quien tenga un efecto no puede darlo ni por
        // hecho ni por no hecho.
        public static bool IsSinMarcaInicio(Exception ex) => ex is NativeSshException { InnerException: ProgramaSinMarcaInicioException };

        // El error de un canal exec cuyo programa se ejecutó con los errores mezclados en su salida (ExigirProgramaArrancado):
        // quien tenga un efecto tampoco sabe si se hizo.
        public static bool IsErroresEnLaSalida(Exception ex) => ex is NativeSshException { InnerException: ErroresEnLaSalidaException };

        // Un canal exec cuyo programa pudo ejecutarse sin que su resultado sea fiable (sin ninguna marca de inicio, o con los
        // errores mezclados con la salida): quien tenga un efecto no puede darlo ni por hecho ni por no hecho.
        public static bool IsResultadoSinComprobar(Exception ex) => IsSinMarcaInicio(ex) || IsErroresEnLaSalida(ex) || ex is NativeSshException { InnerException: SalidaPerdidaException or SalidaSinFinException or SalidaAjenaException };

        // El programa arrancó: su stdout tiene que terminar exactamente en su línea de fin (ConstructorComandoExec), con el nonce
        // de la llamada. Si está pero no al final, el shell de login escribió después de la orden (un 'trap … EXIT', un trabajo
        // en segundo plano de ~/.bashrc): error con esa causa, nunca contenido. Si no está, la
        // salida no llegó entera: error, salvo que el canal termine por una señal o con un código de señal (128+n), que dicen
        // quienes leen (un SIGKILL, el plazo), o que pase del tope (también lo dicen ellos). Con ella, su código es el del
        // programa, y los bytes entre las dos líneas tienen que ser los que contó el programa: si no, otro proceso (un trabajo
        // en segundo plano de ~/.bashrc) escribió en la salida mientras corría la orden, y lo que llegó no es solo del script;
        // sin recuento (el programa no pudo contarlos), tampoco se puede afirmar.
        private ResultadoCanalExec ExigirFin(ResultadoCanalExec resultado, string nonce, bool isExigirFin) =>
            !isExigirFin || resultado.HasExcedidoTope
                ? resultado
                : ConstructorComandoExec.ComprobarFin(resultado.Fin.Span, nonce, out int codigo, out long bytes) switch
                {
                    ConstructorComandoExec.EstadoFinEnum.Bien => bytes == (resultado.BytesFlujo ?? resultado.Salida.Length)
                        ? resultado with { CodigoSalida = codigo, SenalSalida = null }
                        : throw new NativeSshException(DescribirSalidaDurante(), new SalidaAjenaException()),
                    // Con el plazo vencido (124), un SIGKILL (137) o un SIGTERM (143, el del 'timeout' de busybox) el programa no espera el
                    // recuento (ConstructorComandoExec): el código pasa a quien lee, que da el error del plazo o de la señal, sin la
                    // salida, que nadie comprobó.
                    ConstructorComandoExec.EstadoFinEnum.SinRecuento => codigo is 124 or 137 or 143
                        ? resultado with { CodigoSalida = codigo, SenalSalida = null, Salida = ReadOnlyMemory<byte>.Empty, BytesFlujo = null }
                        : throw new NativeSshException(DescribirSalidaSinRecuento(), new SalidaAjenaException()),
                    ConstructorComandoExec.EstadoFinEnum.NoAlFinal => throw new NativeSshException(DescribirSalidaDespues(), new SalidaSinFinException()),
                    ConstructorComandoExec.EstadoFinEnum.Ausente => resultado.CodigoSalida is null or >= 128
                        ? resultado
                        : throw new NativeSshException(DescribirSalidaSinFin(resultado.CodigoSalida.Value), new SalidaSinFinException()),
                    _ => throw new ArgumentOutOfRangeException(nameof(resultado))
                };

        private string DescribirSalidaDespues() =>
            $"El perfil del usuario en {Destino.Clave} escribe en la salida después de la orden de native_ssh (p. ej. un 'trap … EXIT' o un proceso en segundo plano en ~/.bashrc, que bash ejecuta también en los comandos sin terminal): lo que llegó detrás no es de la orden, así que el resultado no se da. Si tenía un efecto, no se pudo comprobar si se hizo. Haz que eso solo se aplique a los shells interactivos (detrás de la comprobación de interactivo de ~/.bashrc).";

        private string DescribirSalidaDurante() =>
            $"Otro proceso escribe en la salida mientras corre la orden de native_ssh en {Destino.Clave} (p. ej. un proceso en segundo plano lanzado desde ~/.bashrc, que bash ejecuta también en los comandos sin terminal): lo que llegó no es solo de la orden, así que el resultado no se da. Si tenía un efecto, no se pudo comprobar si se hizo. Haz que eso solo se aplique a los shells interactivos (detrás de la comprobación de interactivo de ~/.bashrc).";

        private string DescribirSalidaSinRecuento() =>
            $"native_ssh no pudo contar en {Destino.Clave} los bytes que escribió su orden (el perfil del usuario limita demasiado los descriptores de archivo abiertos, p. ej. un 'ulimit -n' bajo en ~/.bashrc, que bash ejecuta también en los comandos sin terminal; o faltan 'tee' o 'wc' en el servidor, o murieron), así que no puede comprobar que lo que llegó sea solo de la orden y el resultado no se da. Si tenía un efecto, no se pudo comprobar si se hizo. Si el perfil fija ese límite, súbelo o haz que solo se aplique a los shells interactivos (detrás de la comprobación de interactivo de ~/.bashrc).";

        private string DescribirSalidaSinFin(int codigo) =>
            $"La salida de la orden de native_ssh en {Destino.Clave} (código {codigo}) no termina en su marca de fin: o no llegó entera, o el perfil del usuario escribió mucho detrás de ella (p. ej. un 'trap … EXIT' o un proceso en segundo plano en ~/.bashrc, que bash ejecuta también en los comandos sin terminal). No hay resultado que dar (no es una respuesta vacía ni un «no se encontraron»); si tenía un efecto, no se pudo comprobar si se hizo. Vuelve a lanzar la operación; si se repite, revisa el ~/.bashrc del usuario en el servidor.";

        // El error de un canal exec cuyo programa se ejecutó sin que llegara su stdout (ExigirProgramaArrancado).
        private string DescribirSalidaPerdida(int? codigo) =>
            $"La orden de native_ssh se ejecutó en {Destino.Clave}{(codigo is { } c ? $" (código {c})" : string.Empty)}, pero su salida estándar no llegó: el perfil del usuario la cierra o la redirige (p. ej. un 'exec >&-', 'exec >/dev/null' o 'exec 1>&2' en ~/.bashrc, que bash ejecuta también en los comandos sin terminal), así que no hay resultado que dar (no es una respuesta vacía ni un «no se encontraron»). Si tenía un efecto, no se pudo comprobar si se hizo. Haz que esa redirección del perfil solo se aplique a los shells interactivos (detrás de la comprobación de interactivo de ~/.bashrc).";

        // El error de un canal exec cuyo perfil corta las dos salidas (ExigirProgramaArrancado): el programa arrancó, pero de sus
        // salidas solo llegó el principio de sus marcas.
        private string DescribirSalidasCortadas(int? codigo) =>
            $"La orden de native_ssh arrancó en {Destino.Clave}{(codigo is { } c ? $" (código {c})" : string.Empty)}, pero el perfil del usuario corta su salida y sus errores (p. ej. un 'exec > >(head -c N)' o un 'exec 2> >(head -c N >&2)' en ~/.bashrc, que bash ejecuta también en los comandos sin terminal): solo llegó el principio de las marcas de native_ssh, así que no hay resultado que dar (no es una respuesta vacía ni un «no se encontraron»). Si tenía un efecto, no se pudo comprobar si se hizo. Haz que esa redirección del perfil solo se aplique a los shells interactivos (detrás de la comprobación de interactivo de ~/.bashrc).";

        // El error de un canal exec cuyo perfil mezcla stderr con stdout (ExigirProgramaArrancado): el programa se ejecutó, pero
        // su resultado no se puede separar de sus errores.
        public string DescribirErroresEnLaSalida() =>
            $"El perfil del usuario en {Destino.Clave} mezcla los errores de las órdenes de native_ssh con su salida (sus errores llegan por la salida estándar, p. ej. por un 'exec 2>&1' o un 'exec 2> >(tee …)' en ~/.bashrc, que bash ejecuta también en los comandos sin terminal): la orden se ejecutó, pero su resultado no se puede separar de sus errores y no se da. Si tenía un efecto, no se pudo comprobar si se hizo. Haz que esa redirección del perfil solo se aplique a los shells interactivos (detrás de la comprobación de interactivo de ~/.bashrc).";

        // Máximo de caracteres de la última línea de stderr que cita DescribirShellSinPrograma.
        private const int MaxCaracteresLineaShellSinPrograma = 300;

        // El shell de login terminó sin arrancar el programa del canal exec (o cerró sus dos salidas). Cita el código y la última
        // línea de stderr (lo que escribiera el perfil), nunca stdout: puede ser cualquier cosa, y en una lectura se tomaría por
        // el contenido. Esa línea es texto del servidor: tapada, acotada y escapada, en ese orden, como el demás texto del
        // servidor en los errores (EscaparTextoServidor): el tope cuenta los caracteres del perfil, no los del escape. No dice que ssh_exec no funciona: con su shell ya abierto, es la vía para reparar ~/.bashrc; sin él, un
        // 'exit' que solo actúa sin terminal interactivo ('[ -z "$PS1" ] && exit') tampoco le afecta.
        private string DescribirShellSinPrograma(int codigo, ReadOnlySpan<byte> errores)
        {
            // Los secretos de ssh_input de la sesión se tapan en bytes, antes de pasarlo a texto y de acotar la línea (el corte
            // dejaría un trozo), con la sesión del shell (también fuera de una llamada) y las demás abiertas (ATextoSinTrozo). Y el
            // corte de la línea, el de los textos del servidor (TapadoSecretos.CorteDelTexto), no parte la marca. Ese stderr
            // puede acabar a mitad de un secreto de la sesión (un perfil que lo corta, 'exec 2> >(head -c N >&2)', o un shell que
            // murió escribiéndolo): ese principio no lo reconocen ni el tapado ni la frontera, y se quita (CorteSinTrozo, sin
            // quitarle el final a una aparición entera).
            ReadOnlySpan<byte> sinBlancos = errores.TrimEnd(" \t\r\n"u8);
            string texto = FiltroTapado.TaparAntesDeTransformar(TapadoSecretos.ATextoSinTrozo(sinBlancos, sinBlancos.Length, isFinalIncompleto: true, Secretos).TrimEnd());
            string ultima = texto[(texto.LastIndexOf('\n') + 1)..].Trim();
            string escrito = ultima.Length == 0 ? string.Empty
                : ultima.Length > MaxCaracteresLineaShellSinPrograma ? $"; lo último que escribió en stderr: «{NativeSsh.Herramientas.HerramientasSsh.EscaparTextoServidor(ultima[..TapadoSecretos.CorteDelTexto(ultima, MaxCaracteresLineaShellSinPrograma, isAlFinal: false)])}…»"
                : $"; lo último que escribió en stderr: «{NativeSsh.Herramientas.HerramientasSsh.EscaparTextoServidor(ultima)}»";
            string remedio = IsShellInicializado
                ? "Mientras el perfil haga eso, con este usuario no funcionan las herramientas que van por canales exec (ssh_read_file, ssh_search, ssh_find, ssh_list_dir, ssh_stat y las transferencias por exec), pero el shell con terminal de ssh_exec sigue abierto: repara ~/.bashrc con ssh_replace_file_content, ssh_write_file o ssh_exec y vuelve a lanzar la operación."
                : "Mientras el perfil haga eso, con este usuario no funcionan las herramientas que van por canales exec (ssh_read_file, ssh_search, ssh_find, ssh_list_dir, ssh_stat y las transferencias por exec). Si ese 'exit' solo actúa cuando no hay terminal interactivo (p. ej. '[ -z \"$PS1\" ] && exit'), ssh_replace_file_content, ssh_write_file y ssh_exec, que abren un shell con terminal, sí funcionan para reparar ~/.bashrc; si no, tampoco se abrirá ese shell (ni con ssh_reset_shell y sinPerfil=true, que pasa por el mismo shell de login): repara entonces el archivo por otra vía (otro usuario con permisos o la consola del servidor) y vuelve a lanzar la operación.";
            return $"El shell de login del usuario en {Destino.Clave} terminó antes de ejecutar la orden de native_ssh (código {codigo}{escrito}): algo en su perfil lo cierra, casi siempre un 'exit' en ~/.bashrc (estos comandos van sin login, así que ~/.profile no se lee). bash lee ~/.bashrc también en los comandos que sshd lanza sin terminal, como este: en la familia Red Hat (RHEL, CentOS), cuyo ~/.bashrc de serie no comprueba si el shell es interactivo, lo ejecuta entero; en Debian, lo que esté antes de esa comprobación. No llegó ninguna señal de que la orden arrancara, así que no hay resultado (no es una respuesta vacía); casi siempre es que no se ejecutó, aunque, si el perfil cerró o redirigió a la vez su salida y sus errores en lugar de salir, pudo ejecutarse sin que se vea. {remedio}";
        }

        // El servidor no aceptó ejecutar el comando (PeticionExecRechazadaException). Un servidor Windows (donde la causa medida
        // era la longitud del comando) ya no llega a pedir el canal: ExigirServidorNoWindows lo rechaza antes.
        private string DescribirPeticionExecRechazada(int longitud) =>
            $"El servidor {Destino.Clave} rechazó la petición exec del comando de native_ssh ({longitud} caracteres) sin ejecutarlo (el registro de su sshd dice por qué). No se ejecutó nada.";

        private string DescribirComandoTruncado(int longitud) =>
            $"El servidor {Destino.Clave} truncó el comando de native_ssh ({longitud} caracteres): su línea de órdenes tiene un límite de longitud (el sshd de Windows, por ejemplo, la corta hacia los 8191 caracteres) y no llegaron todos sus argumentos. native_ssh lo comprueba antes de ejecutar nada. No se ejecutó nada.";

        private string DescribirTiempoAgotadoExec(EtapaExecEnum etapa, TimeSpan timeout)
        {
            string plazo = $"La operación no terminó en {timeout.TotalSeconds:0.#} s (tiempo agotado)";
            return etapa switch
            {
                EtapaExecEnum.Cupo => Volatile.Read(ref _aperturasExecSinConfirmar) is var sinConfirmar and > 0
                    ? $"{plazo} sin llegar a obtener canal: los {MaxCanalesExecSimultaneos} canales aparte del shell en {Destino.Clave} siguen ocupados, y {sinConfirmar} de ellos con la apertura aún sin confirmar por el servidor (puede que la conexión no acepte datos): esos no se liberan hasta que el servidor responda o caiga la conexión, sin plazo conocido.{DescribirShellsAbandonadosEnElCupo()} Si el servidor no se recupera, ssh_disconnect cierra la conexión y los libera (la siguiente operación abrirá una conexión nueva)."
                    : $"{plazo} sin llegar a obtener canal: los {MaxCanalesExecSimultaneos} canales aparte del shell en {Destino.Clave} siguen ocupados, por lecturas, transferencias o borrados de native_ssh en curso, o por otros ya abandonados cuyo proceso remoto aún no ha terminado (el servidor mantiene su sesión hasta entonces, como mucho hasta el plazo de cada una).{DescribirShellsAbandonadosEnElCupo()} Reintenta en unos segundos.",
                EtapaExecEnum.Conexion => $"{plazo} sin llegar a obtener canal: la conexión con {Destino.Clave} no se estableció a tiempo.",
                EtapaExecEnum.Apertura => $"{plazo} sin que el servidor confirmara la apertura de su canal exec (puede que la petición ni siquiera llegara a salir, si la conexión con {Destino.Clave} no acepta datos): no se sabe si el comando llegó a arrancar. Su canal cuenta para el límite de canales aparte simultáneos hasta que la apertura termine: si el servidor la confirma más tarde, el canal se cierra entonces y lo que llegara a arrancar queda acotado por su plazo remoto.",
                EtapaExecEnum.Canal => $"{plazo}; se abandona y su canal exec se cierra (el servidor lo libera cuando termina su proceso remoto, como mucho al vencer su plazo).",
                _ => throw new ArgumentOutOfRangeException(nameof(etapa), etapa, null)
            };
        }

        // El servidor rechazó el canal (casi siempre su MaxSessions). Solo se nombra como causa lo que de verdad ocupa sesiones
        // en esta conexión ahora mismo: un mensaje que pide esperar a unas lecturas que no existen deja al usuario reintentando
        // algo que no se arregla solo (los shells abandonados no tienen plazo).
        // Si lo único que ocupa sesiones es el shell de ssh_exec (IsSoloElShellOcupando), el servidor admite una sola sesión por
        // conexión (MaxSessions 1) y reintentar no sirve mientras el shell siga abierto: la receta de una lectura es la de una
        // transferencia (ssh_reset_shell, que conserva la conexión y el directorio), además de hacerla por el shell. Una transferencia (isTransferencia) no
        // se ofrece por el shell: su receta es la medida (ssh_reset_shell cierra el shell al momento y libera la sesión, y pierde
        // menos que ssh_disconnect: conserva la conexión y el directorio de ssh_set_cwd; un comando de la cola lo vuelve a abrir, y
        // una subida al colocar el archivo), con lo que se pierde en negrita.
        private string DescribirCanalExecRechazado(int lecturasPropias, bool isTransferencia = false)
        {
            bool isShellActivo = IsShellActivo;
            string conexion = isShellActivo ? "La conexión sigue abierta y el shell de ssh_exec sigue disponible" : "La conexión sigue abierta";
            string siguiente = ShellsAbandonados > 0
                ? $"{conexion}, pero reintentar no sirve mientras sigan abiertos esos shells: ssh_disconnect cierra la conexión y los libera (la siguiente operación abrirá una conexión nueva)."
                : IsSoloElShellOcupando(lecturasPropias) && isTransferencia
                ? $"{conexion}, pero, si el shell es lo único que ocupa sesiones, el servidor solo admite una por conexión (MaxSessions 1) y reintentar no sirve mientras el shell siga abierto: {RecetaTransferenciaConUnaSesion}"
                : IsSoloElShellOcupando(lecturasPropias)
                ? $"{conexion}, pero, si el shell es lo único que ocupa sesiones, el servidor solo admite una por conexión (MaxSessions 1) y reintentar no sirve mientras el shell siga abierto: haz la operación con ssh_exec en el shell, o cierra el shell con ssh_reset_shell y lanza las lecturas antes de volver a usar ssh_exec (si hay comandos esperando en la cola del shell, el primero lo volvería a abrir: vaciarCola=true los quita sin ejecutarlos; se pierde el estado actual del shell, y se conservan la conexión y el directorio de ssh_set_cwd)."
                : $"{conexion}: reintenta en unos segundos o lanza menos operaciones a la vez.";
            return $"El servidor rechazó abrir otro canal en la conexión SSH con {Destino.Clave}: probablemente se alcanzó su límite de sesiones por conexión (MaxSessions de sshd; por defecto 10, y native_ssh usa como mucho el shell y {MaxCanalesExecSimultaneos} canales aparte, que comparten las lecturas, las transferencias y los borrados de lo que native_ssh dejó en el servidor, y uno más mientras interrumpe una orden).{DescribirSesionesOcupadas(lecturasPropias, isShellActivo)} {siguiente}";
        }

        // Lo único que ocupa sesiones en esta conexión es el shell de ssh_exec (sin contar la operación que pregunta): ni
        // canales aparte, ni shells abandonados, ni anteriores cerrándose.
        private bool IsSoloElShellOcupando(int lecturasPropias) =>
            ShellsAbandonados == 0 && IsShellActivo && CanalesExecActivos - lecturasPropias <= 0 && Volatile.Read(ref _shellsCerrandose) == 0 && AperturasSinShell == 0;

        // La receta de una transferencia con MaxSessions 1 y el shell abierto, y lo que se pierde (en negrita, para que no se
        // pase por alto). Medido con un sshd con MaxSessions 1: tras ssh_reset_shell, la bajada y la subida (con ruta absoluta o
        // relativa, con o sin ssh_set_cwd) terminan; un comando de la cola vuelve a abrir el shell y la transferencia se rechaza
        // otra vez; tras una subida, la siguiente transferencia también (la colocación lo abrió).
        public const string RecetaTransferenciaConUnaSesion = "cierra el shell con ssh_reset_shell y repite la transferencia antes de volver a usar ssh_exec. Si hay comandos esperando en la cola del shell, el primero lo volvería a abrir: usa vaciarCola=true, que los quita sin ejecutarlos. Cada subida vuelve a abrir el shell al colocar el archivo: antes de la siguiente transferencia, otro ssh_reset_shell. **ssh_reset_shell cierra el shell: se pierde el estado actual del shell (sus variables, funciones y alias), lo que corre en él y las salidas de guardarSalida; la conexión y el directorio de ssh_set_cwd se conservan**.";

        // El rechazo de un canal de una transferencia (ssh_upload_file, ssh_download_file): el de la preparación o la ruta (exec)
        // o el de sus trozos (sftp o exec). Lo mismo que el de una lectura (qué ocupa sesiones y si reintentar sirve), con la
        // salida de una transferencia. Se pide al componer el error, con su canal ya suelto.
        public string DescribirCanalTransferenciaRechazado() => DescribirCanalExecRechazado(lecturasPropias: 0, isTransferencia: true);

        private string DescribirShellRechazado()
        {
            string siguiente = ShellsAbandonados > 0
                ? "La conexión sigue abierta, pero reintentar no sirve mientras sigan abiertos esos shells: ssh_disconnect cierra la conexión y los libera (la siguiente operación abrirá una conexión nueva)."
                : CanalesExecActivos > 0
                ? "La conexión sigue abierta: reintenta ssh_exec en unos segundos, cuando terminen esos canales."
                : "La conexión sigue abierta: reintenta en unos segundos; si sigue fallando, ssh_disconnect cierra la conexión y lo libera todo (la siguiente operación abrirá una conexión nueva).";
            return $"El servidor rechazó abrir el canal del shell de ssh_exec en la conexión SSH con {Destino.Clave}: probablemente se alcanzó su límite de sesiones por conexión (MaxSessions de sshd; native_ssh usa como mucho el shell y {MaxCanalesExecSimultaneos} canales aparte, que comparten las lecturas, las transferencias y los borrados de lo que native_ssh dejó en el servidor, y uno más mientras interrumpe una orden).{DescribirSesionesOcupadas(lecturasPropias: 0, isConShell: false)} {siguiente}";
        }

        // Lo que native_ssh sabe que ocupa sesiones del servidor en esta conexión, sin contar la operación que pregunta
        // (lecturasPropias); el shell vigente, solo con isConShell (al abrir el shell no hay ninguno vigente). CanalesExecActivos
        // cuenta las lecturas, los canales de las transferencias y los borrados de lo que native_ssh dejó en el servidor (el de
        // guardarSalida de ssh_reset_shell, con MaxSessions 1, se vio ocupar la única sesión): se nombran juntos, sin atribuirlos
        // a las lecturas.
        private string DescribirSesionesOcupadas(int lecturasPropias, bool isConShell)
        {
            int canales = CanalesExecActivos - lecturasPropias;
            int abandonados = ShellsAbandonados;
            int cerrandose = Volatile.Read(ref _shellsCerrandose);
            int aperturas = AperturasSinShell;
            using PooledListRef<string> causas = new();
            if (isConShell)
                causas.Add("el shell de ssh_exec (1 sesión, mientras siga abierto)");
            if (canales > 0)
                causas.Add($"{canales} canal(es) aparte del shell (lecturas, transferencias o borrados de lo que native_ssh dejó en el servidor; en curso, o ya vencidos cuyo proceso remoto aún no ha terminado)");
            if (abandonados > 0)
                causas.Add($"{abandonados} shell(s) abandonado(s) tras una cancelación sin Ctrl+C, que siguen abiertos hasta que el servidor acepte la entrada que tenían pendiente, sin plazo conocido");
            if (cerrandose > 0)
                causas.Add($"{cerrandose} shell(s) anterior(es) cuyo cierre el servidor aún no ha confirmado (su proceso puede seguir vivo sin terminal)");
            if (aperturas > 0)
                causas.Add($"{aperturas} apertura(s) del shell de ssh_exec que aún no son el shell en uso (en curso, ya abierta tras cortarse el comando que la pidió, o descartada por ssh_reset_shell y aún sin cerrar), hasta que se use o se cierre");

            return causas.Tamaño == 0
                ? " Ahora no hay en esta conexión ningún shell ni canal aparte en curso que ocupe sesiones: puede que el servidor tenga un límite muy bajo o rechace el canal por otro motivo."
                : $" Ocupan sesiones en esta conexión: {string.Join("; ", causas.Span)}.";
        }

        // Un shell abandonado (AbandonarCanal) retiene una plaza del cupo hasta cerrarse, sin plazo conocido.
        private string DescribirShellsAbandonadosEnElCupo() => ShellsAbandonados is var abandonados and > 0
            ? $" Además, {abandonados} plaza(s) las retiene un shell abandonado tras una cancelación sin Ctrl+C, que sigue ocupando su sesión en el servidor hasta que este acepte la entrada que tenía pendiente y se cierre (ssh_disconnect lo libera)."
            : "";

        // La tarea de IConexionSsh.EjecutarExecAsync termina cuando el canal está cerrado (si su apertura seguía en curso,
        // cuando termina y se cierra): hasta entonces sigue contando como canal abierto en la conexión.
        private async Task LiberarCanalExecAlCerrarseAsync(Task<ResultadoCanalExec> ejecucion, AperturaExec? apertura, SemaphoreSlim cupo)
        {
            try
            {
                // Nadie espera ya su resultado: lo que trajera, a cero.
                (await ejecucion.ConfigureAwait(false)).Borrar();
            }
            catch (Exception ex)
            {
                // Flujo normal: el canal abandonado terminó con error al cerrarse; nadie espera ya su resultado (queda en el log), ni
                // el que lleva una entrada sin leer entera, que se pone a cero.
                (ex as EntradaSinLeerException)?.Resultado.Borrar();
                DepuracionInterna.Escribir($"canal exec abandonado cerrado con error: {ex.GetType().Name}: {ex.Message}");
                _logger.CanalExecCerradoTrasAbandonarlo(ex, Destino.Clave);
            }
            finally
            {
                apertura?.Terminar();
                LiberarCanalExec(isCupoTomado: true, isCanalContado: true, cupo);
            }
        }

        // cupo: del que salió la plaza (TomarPlazaAsync); sin él, el de las lecturas y las transferencias.
        private void LiberarCanalExec(bool isCupoTomado, bool isCanalContado, SemaphoreSlim? cupo = null)
        {
            if (isCanalContado)
                _ = Interlocked.Decrement(ref _canalesExecActivos);
            if (isCupoTomado)
                _ = (cupo ?? _cupoExec).Release();
        }

        // Apertura de un canal exec: sin confirmar cuenta en _aperturasExecSinConfirmar hasta que el servidor la confirma
        // (Confirmar, desde el adaptador) o la operación termina sin confirmación (Terminar); solo la primera cuenta.
        private sealed class AperturaExec
        {
            private readonly SesionShell _sesion;
            private int _estado;

            public AperturaExec(SesionShell sesion)
            {
                _sesion = sesion;
                _ = Interlocked.Increment(ref sesion._aperturasExecSinConfirmar);
            }

            public bool IsConfirmada => Volatile.Read(ref _estado) == 1;

            public void Confirmar() => Finalizar(1);

            public void Terminar() => Finalizar(2);

            private void Finalizar(int estado)
            {
                if (Interlocked.CompareExchange(ref _estado, estado, 0) == 0)
                    _ = Interlocked.Decrement(ref _sesion._aperturasExecSinConfirmar);
            }
        }
    }
}

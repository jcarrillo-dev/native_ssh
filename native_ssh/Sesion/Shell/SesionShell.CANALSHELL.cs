using System.Diagnostics;
using System.Security.Cryptography;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Sesion.Shell
{
    public sealed partial class SesionShell
    {
        // Cola de la salida del shell durante la inicialización (ShellAbierto.AnotarInicializacion).
        private const int MaxBytesColaInicializacion = 4096;

        // Resultado de cerrar el canal del shell (TryCerrarCanal).
        private enum CierreCanalEnum
        {
            Confirmado,
            SinConfirmar,
            YaCerrado
        }

        // Para las pruebas: si el búfer de escritura del canal vigente está a cero (true sin canal).
        internal bool IsEscritorACeroParaPruebas
        {
            get
            {
                ShellAbierto? canal;
                lock (_candadoProceso)
                    canal = _canal;
                return canal is null || canal.Escritor.BuferParaPruebas.IndexOfAnyExcept((byte)0) < 0;
            }
        }

        // Las rutas medidas al abrir el shell vigente (null sin canal o antes de medirlas): con las que el lanzador recibirá el
        // envío siguiente, salvo que el shell se vuelva a abrir antes (ssh_reset_shell o una conexión nueva las miden otra vez).
        internal RutasShell? RutasMedidas
        {
            get
            {
                lock (_candadoProceso)
                    return _canal?.Rutas;
            }
        }

        // Para las pruebas: las rutas medidas al abrir el shell vigente (RutasMedidas).
        internal RutasShell? RutasParaPruebas => RutasMedidas;

        private void CerrarCanalActual()
        {
            ShellAbierto? canal;
            lock (_candadoProceso)
                canal = _canal;

            if (canal is not null)
                CerrarCanal(canal);
        }

        private void CerrarCanal(ShellAbierto canal) => _ = TryCerrarCanal(canal);

        // Confirmado si el servidor confirmó el cierre en EsperaCierreCanalShell (o la conexión ya no lo exigía); SinConfirmar
        // si sigue pendiente; YaCerrado si el canal ya no era el vigente (lo cerró otro).
        private CierreCanalEnum TryCerrarCanal(ShellAbierto canal)
        {
            TaskCompletionSource<int>? espera;
            lock (_candadoProceso)
            {
                if (!ReferenceEquals(_canal, canal))
                    return CierreCanalEnum.YaCerrado;

                espera = DesvincularCanalBajoCandado();
            }

            return CerrarDesvinculado(canal, espera);
        }

        // Con _candadoProceso tomado y el canal vigente: deja de serlo (nadie escribe más en él: TryEnviarBajoCandado lo
        // comprueba, y la salida que llegue ya no va a ninguna petición). Devuelve la espera del marcador que hubiera, para
        // CerrarDesvinculado, que lo cierra siempre a continuación (sus dos llamadores). Desde aquí cuenta entre los que se
        // cierran (LiberarCanalDescartado lo descuenta al terminar): antes contaba desde que empezaba a cerrarse, y un canal
        // rechazado entre medias decía que no había ningún shell en curso.
        private TaskCompletionSource<int>? DesvincularCanalBajoCandado()
        {
            _ = Interlocked.Increment(ref _shellsCerrandose);
            _canal = null;
            _conexionDelCanal = null;
            TaskCompletionSource<int>? espera = _esperaMarcador;
            _esperaMarcador = null;
            _salidaConCanalCerrado = _salidaActual;
            _salidaActual = null;
            _escaner.Desactivar();
            return espera;
        }

        // El cierre de un canal ya desvinculado (DesvincularCanalBajoCandado): la espera del marcador recibe el cierre y el canal
        // se libera, con su confirmación acotada por EsperaCierreCanalShell (y, en un ssh_reset_shell, por su cancellationToken).
        private CierreCanalEnum CerrarDesvinculado(ShellAbierto canal, TaskCompletionSource<int>? espera, CancellationToken cancellationToken = default)
        {
            _logger.CanalShellCerrado(Destino.Clave);
            _ = (espera?.TrySetResult(CodigoCanalCerrado));
            // SSH.NET espera sin plazo el CLOSE del servidor, que no llega mientras el bash remoto no termine: uno que no
            // muere al perder el terminal (trap '' HUP con un trabajo en primer plano) no puede bloquear a quien cierra.
            Task cierre = Task.Factory.StartNew(LiberarCanalDescartado, canal, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            CierreCanalEnum resultado = EsperarAcotado(cierre, EsperaCierreCanalShell, cancellationToken) ? CierreCanalEnum.Confirmado : CierreCanalEnum.SinConfirmar;
            DepuracionInterna.Escribir($"destino={Destino.Clave} cierre del canal del shell: {resultado} (con espera pendiente={espera is not null})");
            return resultado;
        }

        // Deja de usar el canal del shell sin cerrarlo, porque una escritura (la entrada de ssh_input) sigue dentro de un envío
        // que el servidor no acepta. Cerrarlo con ella dentro ya no corta la conexión: con el fork, SSH.NET no envía datos
        // después del CLOSE, y una escritura que espera ventana falla en cuanto se cierra el canal; una bloqueada en el
        // envío TCP solo haría esperar a quien cierra. Esperar a la escritura no es necesario y es candidato a quitarse
        // (quitarlo cambia cuándo se libera el MaxSessions y los mensajes de los shells abandonados).
        // Desde aquí ya no es el vigente, así que nadie escribe más en él (toda escritura lo comprueba con
        // el candado del canal tomado) y el siguiente comando abre un shell nuevo sin esperar a esa entrada. Se cierra en
        // cuanto la escritura termina (CerrarSiAbandonado) y, como sigue ocupando una sesión del MaxSessions del servidor,
        // retiene hasta entonces una plaza del cupo de canales exec. false si ya no era el vigente (lo cerró otro).
        private bool AbandonarCanal(ShellAbierto canal)
        {
            lock (_candadoProceso)
            {
                if (!ReferenceEquals(_canal, canal))
                    return false;

                _canal = null;
                _conexionDelCanal = null;
                _esperaMarcador = null;
                _salidaActual = null;
                _escaner.Desactivar();
            }

            _logger.CanalShellAbandonado(Destino.Clave);
            _ = Interlocked.Increment(ref _shellsAbandonados);
            canal.MarcarAbandonado();
            _ = RetenerCupoMientrasSigaAbiertoAsync(canal);
            CerrarSiAbandonado(canal);
            return true;
        }

        // Lo llama quien suelta el candado de escritura del canal y quien lo abandona: el primero que lo encuentre abandonado
        // y libre lo cierra, en segundo plano (SSH.NET espera el CLOSE del servidor). Nunca con el candado ya tomado por el
        // mismo hilo (Lock admite reentrada y el cierre se colaría dentro de esa escritura).
        private void CerrarSiAbandonado(ShellAbierto canal)
        {
            if (!canal.IsAbandonado || !canal.CandadoEscritura.TryEnter())
                return;

            bool isPrimero;
            try
            {
                isPrimero = canal.TryIniciarCierre();
            }
            finally
            {
                canal.CandadoEscritura.Exit();
            }

            if (isPrimero)
                _ = Task.Factory.StartNew(LiberarCanalAbandonado, canal, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private void LiberarCanalAbandonado(object? estado)
        {
            ShellAbierto canal = (ShellAbierto)estado!;
            _logger.CanalShellAbandonadoCerrado(Destino.Clave);
            LiberarCanal(canal);
            _ = Interlocked.Decrement(ref _shellsAbandonados);
            canal.MarcarCerrado();
        }

        // La plaza se toma en cuanto haya una libre (los canales aparte en curso no se interrumpen) y se devuelve al cerrarse el
        // canal; si se cierra antes, se devuelve al momento.
        private async Task RetenerCupoMientrasSigaAbiertoAsync(ShellAbierto canal)
        {
            try
            {
                await _cupoExec.WaitAsync(_cierre.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                // Flujo normal: la sesión se cierra antes de que haya plaza; no hay nada que retener.
                DepuracionInterna.Escribir($"sesión cerrada antes de retener la plaza del shell: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            try
            {
                await canal.Cerrado.ConfigureAwait(false);
            }
            finally
            {
                _ = _cupoExec.Release();
            }
        }

        // Cuenta en _shellsCerrandose mientras SSH.NET espera el CLOSE del servidor: quien lo lanza lo cuenta antes (sin un instante
        // en que el canal siga abierto sin contar en nada) y aquí se descuenta al terminar.
        private void LiberarCanalDescartado(object? estado)
        {
            try
            {
                // Un canal del shell ya en uso (ShellAbierto) o uno cuya apertura se descartó (ICanalShell, sin búfer propio).
                if (estado is ShellAbierto shell)
                    LiberarCanal(shell);
                else
                    LiberarCanal((ICanalShell)estado!);
            }
            finally
            {
                _ = Interlocked.Decrement(ref _shellsCerrandose);
            }
        }

        private void LiberarCanal(ICanalShell canal)
        {
            try
            {
                canal.Dispose();
            }
            catch (Exception ex)
            {
                // Flujo normal: el canal ya no se usa; el fallo al liberarlo queda en el log y se sigue.
                DepuracionInterna.Escribir($"error al liberar el canal del shell: {ex.GetType().Name}: {ex.Message}");
                _logger.ErrorCerrandoCanal(ex, Destino.Clave);
            }
        }

        // Cierra el canal y deja a cero su búfer de escritura si nadie está escribiendo en él (si alguien escribe, lo pone a
        // cero él al terminar: TryEnviarBajoCandado).
        private void LiberarCanal(ShellAbierto canal)
        {
            LiberarCanal(canal.Canal);
            if (!canal.CandadoEscritura.TryEnter())
                return;

            try
            {
                canal.Escritor.Clear();
            }
            finally
            {
                canal.CandadoEscritura.Exit();
            }
        }

        // Canal del shell con lo que hace falta para escribir en él: su candado de escritura, su búfer y la marca de la
        // escritura en curso. Son de cada canal y no de la sesión: una escritura que el servidor no acepta solo retiene el
        // suyo, y el búfer que SSH.NET aún está enviando (ShellStream.Write lo copia por trozos mientras envía) no lo pisa
        // la escritura de otro canal.
        private sealed class ShellAbierto(ICanalShell canal)
        {
            private readonly TaskCompletionSource _cerrado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Marca de tiempo (Stopwatch) del inicio de la escritura en curso; 0 si no hay ninguna.
            private long _inicioEscritura;
            private int _isAbandonado;
            private int _isCierreIniciado;

            public ICanalShell Canal { get; } = canal;

            // Testigo aleatorio de este canal (IdentidadShell), que la captura guarda en su bash: cada canal tiene el suyo.
            public Guid Testigo { get; } = IdentidadShell.NuevoTestigo();

            // La del bash del canal, capturada al inicializarlo (CapturarIdentidadYPathAsync); null hasta entonces. Solo la
            // escribe y la lee el bucle.
            public IdentidadShell? Identidad { get; set; }

            // La conexión por la que se abrió: el directorio de partida de este shell es el de esa conexión (HomeDelShell).
            public IConexionSsh? Conexion { get; init; }

            // Si la captura de este shell ya midió el directorio de partida (y lo juntó con el de la conexión). Antes de eso, y
            // si la conexión del shell ya no es la de la sesión, no tiene directorio de partida. Solo lo escribe el bucle.
            public bool IsHomeMedido { get; set; }

            // Centinela aleatorio de este canal: la primera línea de cada envío y lo que espera cada cola
            // (la cola del protocolo: ConstructorComando.Cola). Nuevo en cada canal, como el testigo.
            public Guid Centinela { get; } = IdentidadShell.NuevoTestigo();

            // Las rutas de los programas de los procesos limpios y el estado del terminal, medidos en la captura
            // (RutasShell); null hasta entonces. Sin ellas el shell no abre.
            public RutasShell? Rutas { get; set; }

            // La red del prompt de este canal (ConstructorComando.TextoRed, EscribirRed): su id (el de su marca de vuelta al
            // prompt) y su texto, el de PROMPT_COMMAND; null hasta fijarla.
            public Guid IdRed { get; } = IdentidadShell.NuevoTestigo();

            public string? TextoRed { get; set; }

            // La última línea de este canal con cola (un comando o una recuperación): su recuento de lo tecleado descartado llega
            // delante del envío siguiente (EscanerMarcador). null tras abrirse.
            public Guid? UltimaCola { get; set; }

            // Quién compuso lo que hay en el búfer de escritura y, en un comando de ssh_exec, el texto del cliente: solo para
            // SesionShell.ObservadorEscrituraPtyPrueba. Se vacían al terminar cada escritura.
            public EscrituraEnum? EscrituraPendiente { get; set; }

            public string? ComandoClientePendiente { get; set; }

            // Id del último comando enviado a este canal (solo el bucle).
            public string? UltimoComando { get; set; }

            // Nombre del directorio de este shell para guardarSalida (SalidaGuardada): aleatorio y propio de cada canal. El
            // bucle anota el canal la primera vez que le envía un comando con guardarSalida (AnotarShellConGuardado).
            public Guid IdGuardado { get; } = IdentidadShell.NuevoTestigo();

            public bool IsGuardadoAnotado { get; set; }

            // Si ssh_reset_shell o el cierre de la sesión ya mandaron borrar los archivos de guardarSalida de este shell.
            public MarcaBorradoGuardado BorradoGuardado { get; } = new();

            // Abierto sin perfil (petición 'exec' con ComandoSinPerfil).
            public bool IsSinPerfil { get; init; }

            public Lock CandadoEscritura { get; } = new();
            public EscritorBorrable Escritor { get; } = new(4096);

            // Mientras se inicializa: lo último que escribió el shell (MaxBytesColaInicializacion), para decir por qué falló si
            // falla (DescribirCierreEnLaInicializacion, DescribirInicializacionAgotada). Lo que escribe el login puede llevar un
            // secreto que la sesión ya tenía (un perfil que lo imprime en un shell abierto tras ssh_reset_shell): va en un array
            // fijado (el recolector no lo mueve ni deja copias viejas), que se crea con lo primero que llega y se pone a cero en
            // cuanto la inicialización termina, bien o mal, y si se abandona; y solo se pasa a texto si se cita. Antes era un array
            // del montón que no se borraba nunca y, también al abrirse bien, se pasaba entero a un string que se tiraba: tras
            // ssh_disconnect quedaban una copia en UTF-8 y otra en UTF-16 (medido con el binario). Todo con _candadoProceso tomado:
            // solo escribe en ella la bomba, que lo tiene.
            private byte[]? _colaInicializacion;
            private int _longitudCola;
            private bool _isColaCerrada;

            // Si la cola ya soltó el principio de lo que llegó (su tope): su primera línea puede empezar a mitad de una.
            private bool _isPrincipioDescartado;

            public void AnotarInicializacion(ReadOnlySpan<byte> datos)
            {
                if (_isColaCerrada || datos.IsEmpty)
                    return;

                byte[] cola = _colaInicializacion ??= GC.AllocateArray<byte>(MaxBytesColaInicializacion, pinned: true);
                if (datos.Length >= cola.Length)
                {
                    _isPrincipioDescartado |= datos.Length > cola.Length || _longitudCola > 0;
                    datos[^cola.Length..].CopyTo(cola);
                    _longitudCola = cola.Length;
                    return;
                }

                int sobran = Math.Max(0, _longitudCola + datos.Length - cola.Length);
                if (sobran > 0)
                {
                    _isPrincipioDescartado = true;
                    cola.AsSpan(sobran, _longitudCola - sobran).CopyTo(cola);
                    _longitudCola -= sobran;
                }

                datos.CopyTo(cola.AsSpan(_longitudCola));
                _longitudCola += datos.Length;
            }

            // Terminó la inicialización, bien o mal (TerminarInicializacion o DescartarInicializacion). Con _candadoProceso tomado.
            public bool IsInicializado { get; private set; }

            // Terminó mal: la cola como texto (para el error), con los secretos de la sesión ('secretos') tapados, y deja de anotar
            // y la pone a cero. Con _candadoProceso tomado.
            public string TerminarInicializacion(SecretosSesion? secretos)
            {
                IsInicializado = true;
                string texto = _colaInicializacion is { } cola ? TextoSinTrozos(cola.AsSpan(0, _longitudCola), _isPrincipioDescartado, secretos) : string.Empty;
                SoltarColaInicializacion();
                return texto;
            }

            // La cola en texto, tapada en bytes con los secretos de la sesión (sin que el secreto pase por un string) y sin los dos
            // trozos que el tapado no reconoce: al final, lo que puede ser el principio de un secreto que no llegó entero (el login
            // lo escribía cuando se cerró o venció el plazo: ATextoSinTrozo, como en los demás cortes); al principio, si la cola
            // ya soltó lo primero, su primera línea, que puede empezar a mitad de un secreto (un secreto no lleva saltos ni
            // retornos de carro: ssh_input los rechaza con secreto=true). Antes salían los dos en claro.
            private static string TextoSinTrozos(ReadOnlySpan<byte> cola, bool isPrincipioDescartado, SecretosSesion? secretos)
            {
                if (isPrincipioDescartado)
                {
                    int salto = cola.IndexOfAny((byte)'\n', (byte)'\r');
                    cola = salto < 0 ? [] : cola[(salto + 1)..];
                }

                return TapadoSecretos.ATextoSinTrozo(cola, cola.Length, isFinalIncompleto: true, secretos);
            }

            // Terminó bien: nadie cita lo que escribió; deja de anotar y la pone a cero, sin pasarla a texto. Con _candadoProceso
            // tomado.
            public void DescartarInicializacion()
            {
                IsInicializado = true;
                SoltarColaInicializacion();
            }

            // Deja de anotar y pone la cola a cero: al terminar y si la inicialización se abandona (falla de otro modo o se cancela).
            // Con _candadoProceso tomado.
            public void SoltarColaInicializacion()
            {
                _isColaCerrada = true;
                if (_colaInicializacion is { } cola)
                    CryptographicOperations.ZeroMemory(cola);
                _colaInicializacion = null;
                _longitudCola = 0;
            }

            // Se completa cuando un canal abandonado termina de cerrarse.
            public Task Cerrado => _cerrado.Task;

            public double? SegundosEnEscritura
            {
                get
                {
                    long inicio = Interlocked.Read(ref _inicioEscritura);
                    return inicio == 0 ? null : Stopwatch.GetElapsedTime(inicio).TotalSeconds;
                }
            }

            // Lectura con barrera completa: quien acaba de soltar el candado y comprueba esto no puede adelantar la lectura
            // a su propia liberación, así que él o quien abandona el canal ven siempre al otro (CerrarSiAbandonado).
            public bool IsAbandonado => Interlocked.CompareExchange(ref _isAbandonado, 0, 0) != 0;

            public void MarcarInicioEscritura() => _ = Interlocked.Exchange(ref _inicioEscritura, Stopwatch.GetTimestamp());

            public void MarcarFinEscritura() => _ = Interlocked.Exchange(ref _inicioEscritura, 0);

            public void MarcarAbandonado() => _ = Interlocked.Exchange(ref _isAbandonado, 1);

            // true solo para el primero.
            public bool TryIniciarCierre() => Interlocked.Exchange(ref _isCierreIniciado, 1) == 0;

            public void MarcarCerrado() => _cerrado.TrySetResult();
        }
    }
}

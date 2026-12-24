using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;

namespace NativeSsh.Transporte
{
    // Transporte stdio propio (sustituye al StreamServerTransport del SDK de MCP 2.2.0, que el SDK admite por DI): lee BYTES,
    // sin StreamReader ni un string por línea. El del SDK leía cada línea con ReadLineAsync, que crea un string con el mensaje
    // entero (con un secreto de ssh_input dentro, escapado como en JSON) y deja copias en los búferes del StreamReader y en
    // un ArrayPool<char> que se devuelve sin borrar; nada de eso se puede borrar desde fuera (medido: con el filtro de
    // secretos y este transporte, 0 copias en reposo; con el del SDK, 1 o 2).
    // - Un solo lector de stdin: cada línea completa que es un mensaje se anota en LlegadasPeticiones (el orden de llegada,
    //   antes lo hacía EntradaConLlegadasStream delante del StreamReader) y después se entrega al SDK. La anotación lee
    //   la línea con LectorLlamada, que no guarda nada de ella.
    // - El búfer es propio y está fijado (el recolector no lo mueve: no deja copias al compactar). Cada línea se deserializa
    //   desde el búfer (JsonSerializer sobre un ReadOnlySpan<byte>) y se pone a cero en cuanto está deserializada, antes de
    //   entregarla. Cuando el búfer crece (una línea mayor que él: un ssh_write_file grande), el anterior se pone a cero; y si
    //   ha crecido por encima de MaxBytesRetenidos, vuelve a su tamaño inicial en cuanto queda vacío.
    // - Lo que se escribe (las respuestas, que llevan salidas y archivos del servidor: datos en claro) se serializa en un
    //   EscritorBorrable que se pone a cero tras enviarlo (política de búferes de SEC).
    // - Una línea con un nombre repetido en un objeto (DetectorClavesRepetidas) se rechaza antes de anotarla y de
    //   deserializarla: con su id, un error -32600 (Invalid Request); sin él, solo el log. Así no llega a existir el
    //   JsonDocument huérfano (con un secreto) que deja un nombre repetido.
    // - Una petición con el id de otra petición entregada que sigue en vuelo tampoco llega al SDK: -32600 por EnviarAsync, sin
    //   anotar su llegada ni tocar la de la primera. En vuelo: toda petición entregada (un tools/call, un ping, un tools/list)
    //   hasta que sale su respuesta (_enVuelo). La respuesta de una petición nunca termina la llegada de otra.
    // - Como el del SDK: las líneas en blanco se saltan; una línea que no es un mensaje JSON-RPC se descarta y, si lleva un
    //   'id' que se puede recuperar, se responde un error de análisis con ese id (para que el cliente no espere para siempre);
    //   al cerrarse stdin (o fallar la lectura) el transporte se desconecta y el servidor termina. Una lectura pendiente se
    //   abandona al cancelarse (la de la consola no atiende el token): el servidor se puede parar aunque nadie escriba.
    // - El cierre (Cerrar): al cerrarse stdin, al pararse el servidor (SIGTERM: ApplicationStopping) o al liberarse el
    //   transporte, no se pide escribir nada más (tampoco el error que el SDK responde a una llamada que cancela la parada); lo
    //   que ya se había pedido escribir y lo que sigue corriendo tienen TopeCierre para terminar, y después se deja de esperar y
    //   se para el host, que cancela las llamadas que siguen en marcha. Así native_ssh termina, con
    //   su limpieza de salida, aunque el cliente no lea stdout: antes una respuesta a medio escribir en un stdout que nadie leía lo
    //   dejaba colgado (también con SIGTERM), y una llamada que aún esperaba retrasaba la salida hasta el final de su espera. El
    //   origen está en el SDK de MCP 2.2.0: al completarse el canal del transporte, McpSessionHandler.ProcessMessagesCoreAsync
    //   espera sin tope y sin cancelarlas a todas las llamadas en curso (su finally), y McpServer.DisposeAsync vuelve a esperar a
    //   ese bucle; StopApplication cancela el token de la sesión, que el SDK enlaza con el de cada llamada.
    public sealed class TransporteStdio : TransportBase
    {
        public const int TamanoInicial = 64 * 1024;
        public const int MaxBytesRetenidos = 1024 * 1024;

        // El mensaje más largo que se admite (con su '\n'): 64 MiB, 1024 veces el tamaño inicial (el búfer crece duplicándose y
        // llega justo aquí). Una línea más larga se descarta sin procesarla (DescartarLineaAsync); antes crecía sin tope (256
        // MiB sin '\n' llevaban el RSS a 1 GiB). El mismo tope tiene el cuerpo de una petición HTTP (Program.cs).
        public const int MaxBytesLinea = TamanoInicial * 1024;

        private static readonly byte[] SaltoLinea = "\n"u8.ToArray();
        private static readonly JsonReaderOptions OpcionesRecuperacion = new() { MaxDepth = int.MaxValue };

        private readonly Stream _entrada;
        private readonly Stream _salida;
        private readonly LlegadasPeticiones? _llegadas;

        // Las peticiones entregadas, por id, hasta que sale su respuesta, y si cada una es un tools/call (true). Una petición con
        // el id de cualquiera de ellas no se entrega: si no, la respuesta de la primera terminaba la llegada de la segunda antes de
        // que empezara (Responder), y lo de detrás dejaba de esperarla. Antes un tools/call dejaba de estar en vuelo al salir su
        // filtro o al caducar su llegada (LlegadasPeticiones), antes de su respuesta. Solo con llegadas (stdio). Sin respuesta
        // (el cliente canceló la petición: el SDK no responde a lo cancelado), su id se queda en vuelo: la especificación de MCP
        // no deja reutilizar un id en la misma sesión.
        private readonly Dictionary<RequestId, bool> _enVuelo = [];
        private readonly Lock _candadoEnVuelo = new();
        private readonly SecretosEntrantes? _secretos;
        private readonly ContenidosEntrantes? _contenidos;
        private readonly ILogger _logger;
        private readonly LectorLlamada _lector = new();
        private readonly SemaphoreSlim _candadoEscritura = new(1, 1);
        private readonly EscritorBorrable _escritor = new(TamanoInicial);
        private readonly CancellationTokenSource _fin = new();

        // Tras cerrarse stdin, o al pararse el servidor, lo que ya estaba saliendo por stdout o corriendo tiene este tope para
        // terminar; después se deja de esperar (lo que se estaba escribiendo sigue en su hilo hasta que el proceso sale) y se para
        // el host. 1 s: la mitad de los 2 s que los clientes de MCP de TypeScript y Python esperan entre cerrar stdin y mandar
        // SIGTERM (y 2 s más hasta SIGKILL; el de C#, 5 s), para que la limpieza de salida (las sesiones, sus guardarSalida en el
        // servidor, los secretos), que corre después, quepa antes de SIGKILL.
        internal static readonly TimeSpan TopeCierre = TimeSpan.FromSeconds(1);

        // Cancelado al empezar el cierre (Cerrar): desde entonces no se pide escribir nada más.
        private readonly CancellationTokenSource _cierre = new();

        // Cancelado TopeCierre después de empezar el cierre: se deja de esperar lo que se había pedido escribir (en su turno o
        // escribiéndose) y se para el host.
        private readonly CancellationTokenSource _tope;
        private readonly IHostApplicationLifetime? _vida;
        private readonly CancellationTokenRegistration _alPararse;
        private readonly CancellationTokenRegistration _alAgotarseElTope;
        private int _isCerrando;

        // La última respuesta de error que pidió el lector (una línea rechazada): no la espera al pedirla, sino al cerrarse stdin
        // (EsperarRespuestasDelLectorAsync) o al pasar de TopeRespuestasLector. Solo la toca el lector.
        private Task _respuestaLector = Task.CompletedTask;

        // Lo que ocupan (aproximado: el id y el texto de cada error) las respuestas de error del lector que aún no han salido.
        private long _bytesRespuestasLector;
        private readonly Task _lectura;
        private byte[] _bufer = GC.AllocateArray<byte>(TamanoInicial, pinned: true);
        private int _isDispuesto;

        // El instante de la última lectura de stdin (InstantesLlamadas.Siguiente): el de la llegada de las líneas que trajo, que
        // se anotan después (LlegadasPeticiones.Anotar). Solo lo usa el lector.
        private long _instanteLectura;

        // El instante de la lectura de stdin que trajo el primer byte de la línea que se está formando (o de la siguiente, si el
        // búfer está vacío): con él se anota (LlegadasPeticiones.Anotar). Una línea de varios MiB tarda en llegar entera, y lo
        // que empezó a llegar con un ssh_set_cwd en curso depende de él aunque termine de llegar después de que ese
        // ssh_set_cwd falle (antes contaba la lectura de su último byte: una escritura relativa de 16 MiB caía en el
        // directorio anterior 8 de 8 con el binario).
        private long _instanteInicioLinea;

        // llegadas: el orden de llegada de las llamadas (null en las pruebas que no lo miran).
        // secretos: donde se apartan los secretos de ssh_input antes de que el SDK lea el mensaje (null en las pruebas que no
        // lo miran).
        // contenidos: donde se vuelca el 'contenido' grande de ssh_write_file (null en las pruebas que no lo miran).
        // vida: la del host, para cerrarse al pararse el servidor y pararlo al agotarse TopeCierre (null en las pruebas que no lo
        // miran: el cierre no para nada). reloj: el de TopeCierre (el del sistema si es null).
        public TransporteStdio(Stream entrada, Stream salida, LlegadasPeticiones? llegadas, ILoggerFactory? fabricaLogs, SecretosEntrantes? secretos = null, ContenidosEntrantes? contenidos = null, IHostApplicationLifetime? vida = null, TimeProvider? reloj = null)
            : base("stdio", fabricaLogs)
        {
            _secretos = secretos;
            _contenidos = contenidos;
            _entrada = entrada;
            _salida = salida;
            _llegadas = llegadas;
            _vida = vida;
            _tope = new CancellationTokenSource(Timeout.InfiniteTimeSpan, reloj ?? TimeProvider.System);
            _logger = fabricaLogs?.CreateLogger("NativeSsh.Transporte") ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            contenidos?.FijarLogger(_logger);
            _alAgotarseElTope = _tope.Token.Register(static transporte => ((TransporteStdio)transporte!).PararHost(), this);
            _alPararse = vida?.ApplicationStopping.Register(static transporte => ((TransporteStdio)transporte!).Cerrar(), this) ?? default;
            SetConnected();
            _lectura = Task.Run(LeerAsync);
        }

        // Para las pruebas: el búfer de entrada (a cero salvo lo que aún no forma una línea) y su tamaño.
        internal ReadOnlySpan<byte> BuferParaPruebas => _bufer;

        // Solo para pruebas: al salir una respuesta, después de lo que hace con su petición (Responder) y antes de escribirla, la
        // ventana en que el cliente podría reutilizar su id, que en producción solo coincide con la respuesta por una carrera.
        internal Action<RequestId>? AntesDeEscribirRespuestaPrueba { get; init; }

        // Solo para pruebas: el lector se para a esperar sus respuestas de error, que pasan de TopeRespuestasLector.
        internal Action? AlPararLaLecturaPrueba { get; init; }

        // Solo para pruebas: la última respuesta de error que pidió el lector. El lector no espera a escribirla (sale en su turno,
        // en otro hilo), así que una prueba que mira la salida al recibir la línea siguiente la espera antes; como salen en orden,
        // con ella han salido todas las de antes.
        internal Task RespuestaDelLectorParaPruebas => Volatile.Read(ref _respuestaLector);

        // Lo que pueden ocupar las respuestas de error del lector que aún no han salido antes de que espere a que salgan (como
        // esperaba antes a cada una). Sin tope, un cliente que manda líneas rechazadas sin leer stdout hacía crecer la memoria sin
        // límite (medido con el binario: de 77 a 287 MB con 400 líneas de 100 KB); con él, el lector deja de leer stdin, como antes,
        // y solo en ese caso no ve el cierre hasta que el cliente lea stdout o el servidor se pare (SIGTERM). El mismo tope que lo
        // que se retiene del búfer de entrada (MaxBytesRetenidos).
        internal const long TopeRespuestasLector = MaxBytesRetenidos;

        // Lo que envía el SDK (sus respuestas y errores). Los errores que el propio transporte da a una línea que rechaza van
        // por EnviarAsync, sin esto: esa línea no apartó nada ni anotó su llegada, y su id puede ser el de otra petición en vuelo.
        public override Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            if (message is JsonRpcMessageWithId { Id: var id } and not JsonRpcRequest)
            {
                // Respondida una petición, lo que se apartó para ella y no tomó ninguna llamada (el SDK la rechazó antes), a cero, y
                // su llegada, si no llegó a empezar (lo de detrás deja de esperarla). La de una petición que no es un tools/call
                // no apartó nada ni tiene llegada.
                if (!IsOtraEnVuelo(id))
                {
                    _secretos?.Descartar(id);
                    _contenidos?.Descartar(id);
                    _llegadas?.Responder(id);
                }

                AntesDeEscribirRespuestaPrueba?.Invoke(id);
                // Deja de estar en vuelo después de Responder (mientras esta respuesta pueda terminar una llegada con su id, no se
                // anota otra con él) y antes de escribirla (quien reutiliza el id al recibirla no se encuentra con un rechazo).
                QuitarEnVuelo(id);
            }

            return EnviarAsync(message, cancellationToken);
        }

        // Lo que se pide tras el cierre no se escribe. Lo pedido antes sale en su turno hasta que se agota TopeCierre (antes del
        // cierre, lo que esperaba su turno también salía tras cerrarse stdin). La escritura va en otro hilo (EscribirSalida): la
        // de stdout no atiende ningún token y se queda parada mientras nadie lee; quien envía la espera, y solo deja de esperarla
        // al agotarse el tope (no al cancelarse su llamada: lo empezado sale entero, como antes). Lo empezado se queda con el
        // candado y con _escritor hasta que termina (si no termina, hasta que el proceso sale): soltarlos antes dejaría escribir
        // otra respuesta en medio de la suya, o borrar lo que aún se está escribiendo.
        private async Task EnviarAsync(JsonRpcMessage message, CancellationToken cancellationToken)
        {
            if (!IsConnected || _cierre.IsCancellationRequested)
                return;

            using (CancellationTokenSource espera = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _tope.Token))
                try
                {
                    await _candadoEscritura.WaitAsync(espera.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Flujo normal del cierre: se agotó TopeCierre esperando su turno (otra escritura no termina); no se responde.
                    DepuracionInterna.Escribir($"mensaje sin enviar: se agotó el tope del cierre antes de su turno para escribir ({ex.Message})");
                    return;
                }

            Task escritura;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_tope.IsCancellationRequested)
                {
                    _ = _candadoEscritura.Release();
                    return;
                }

                using (Utf8JsonWriter json = new(_escritor))
                    JsonSerializer.Serialize(json, message, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)));
                _escritor.Write(SaltoLinea);
                escritura = Task.Run(EscribirSalida, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _escritor.Clear();
                _ = _candadoEscritura.Release();
                if (ex is OperationCanceledException)
                    throw;

                DepuracionInterna.Escribir($"no se pudo enviar el mensaje por stdout: {ex.GetType().Name}: {ex.Message}");
                throw new IOException("No se pudo enviar el mensaje por stdout.", ex);
            }

            try
            {
                await escritura.WaitAsync(_tope.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (_tope.IsCancellationRequested)
            {
                // Flujo normal del cierre: nadie lee stdout y se agotó TopeCierre. La escritura sigue en su hilo, con el candado; si
                // falla después (la tubería se rompe), su fallo se observa.
                DepuracionInterna.Escribir($"se deja de esperar una escritura en stdout que no termina tras el cierre ({ex.Message})");
                TareasAbandonadas.Observar(escritura, "la escritura en stdout que se dejó al cerrar", _logger);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DepuracionInterna.Escribir($"no se pudo enviar el mensaje por stdout: {ex.GetType().Name}: {ex.Message}");
                throw new IOException("No se pudo enviar el mensaje por stdout.", ex);
            }
        }

        // Lo serializado en _escritor, a stdout; al terminar (o fallar), _escritor a cero y el candado libre.
        private void EscribirSalida()
        {
            try
            {
                _salida.Write(_escritor.WrittenSpan);
                _salida.Flush();
            }
            finally
            {
                _escritor.Clear();
                _ = _candadoEscritura.Release();
            }
        }

        // Al agotarse TopeCierre: el host se para (cancela las llamadas en curso). En el hilo del temporizador: no lanza nunca (una
        // excepción ahí tumbaría el proceso).
        private void PararHost()
        {
            try
            {
                _vida?.StopApplication();
            }
            catch (ObjectDisposedException ex)
            {
                // Flujo normal: el host ya se liberó; no queda nada que parar.
                DepuracionInterna.Escribir($"tope del cierre con el host ya liberado: {ex.Message}");
            }
        }

        // Empieza el cierre (una vez): no se pide escribir nada más y, TopeCierre después, se deja de esperar lo pedido antes y
        // se para el host. Al cerrarse stdin (LeerAsync), al pararse el servidor (ApplicationStopping) y al liberarse.
        private void Cerrar()
        {
            if (Interlocked.Exchange(ref _isCerrando, 1) != 0)
                return;

            DepuracionInterna.Escribir("cierre del transporte: no se pide escribir nada más; lo pedido antes tiene TopeCierre");
            _cierre.Cancel();
            _tope.CancelAfter(TopeCierre);
        }

        // Una lectura de stdin que deja de esperarse al cancelarse el token aunque el flujo no lo atienda (la de la consola no lo
        // hace): si se deja y falla después (al cerrar stdin), su fallo se observa.
        private async Task<int> LeerDeStdinAsync(Memory<byte> destino, CancellationToken token)
        {
            Task<int> lectura = _entrada.ReadAsync(destino, token).AsTask();
            try
            {
                return await lectura.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!lectura.IsCompleted)
            {
                DepuracionInterna.Escribir($"se deja de esperar la lectura de stdin ({ex.Message})");
                TareasAbandonadas.Observar(lectura, "la lectura de stdin que se dejó al cerrar", _logger);
                throw;
            }
        }

        private async Task LeerAsync()
        {
            CancellationToken token = _fin.Token;
            Exception? error = null;
            int lleno = 0;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (lleno == _bufer.Length && _bufer.Length >= MaxBytesLinea)
                    {
                        lleno = await DescartarLineaAsync(lleno, token).ConfigureAwait(false);
                        if (lleno < 0)
                            break;

                        // Lo que siguió a la línea descartada ya está en el búfer, fechado con la última lectura del descarte
                        // (DescartarLineaAsync): la lectura siguiente podría no llegar nunca.
                        lleno = await EntregarLineasAsync(0, lleno, token).ConfigureAwait(false);
                        continue;
                    }

                    if (lleno == _bufer.Length)
                        Crecer(lleno);

                    bool isLineaPorEmpezar = lleno == 0;
                    int leidos = await LeerDeStdinAsync(_bufer.AsMemory(lleno), token).ConfigureAwait(false);
                    _instanteLectura = InstantesLlamadas.Siguiente();
                    if (isLineaPorEmpezar)
                        _instanteInicioLinea = _instanteLectura;
                    if (leidos == 0)
                    {
                        // Al cerrarse stdin, lo que quedara sin '\n' es una última línea.
                        if (lleno > 0)
                            await EntregarAsync(0, lleno, token).ConfigureAwait(false);
                        break;
                    }

                    lleno = await EntregarLineasAsync(lleno, lleno + leidos, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex)
            {
                // Flujo normal: el transporte se cierra (DisposeAsync cancela _fin) y la lectura pendiente se abandona.
                DepuracionInterna.Escribir($"lectura de stdin cancelada al cerrar: {ex.Message}");
            }
            catch (Exception ex)
            {
                // Como el del SDK: cualquier fallo de la lectura desconecta el transporte con ese error.
                DepuracionInterna.Escribir($"la lectura de stdin falló y el transporte se desconecta: {ex.GetType().Name}: {ex.Message}");
                error = ex;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(_bufer);
                Cerrar();
                await EsperarRespuestasDelLectorAsync().ConfigureAwait(false);
                SetDisconnected(error);
            }
        }

        // Las respuestas de error del lector (las de líneas rechazadas antes del cierre) salen antes de dar por cerrada la entrada,
        // como mucho hasta que se agota TopeCierre: el canal se completa con ellas ya escritas, como cuando el lector esperaba cada
        // una. Basta la última: salen en orden, y cada una suelta el candado al terminar (o se rinde con el tope).
        private async Task EsperarRespuestasDelLectorAsync()
        {
            try
            {
                await _respuestaLector.WaitAsync(_tope.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                // Flujo normal del cierre: nadie lee stdout y se agotó el tope.
                DepuracionInterna.Escribir($"entrada cerrada con respuestas de error sin escribir: {ex.Message}");
            }
        }

        // Entrega las líneas completas del búfer buscando sus '\n' desde 'inicio' (lo de antes ya se miró) y devuelve lo que
        // queda sin formar una línea.
        private async Task<int> EntregarLineasAsync(int inicio, int lleno, CancellationToken token)
        {
            int consumidos = 0;
            int salto;
            while ((salto = _bufer.AsSpan(inicio, lleno - inicio).IndexOf((byte)'\n')) >= 0)
            {
                int fin = inicio + salto;
                await EntregarAsync(consumidos, fin - consumidos, token).ConfigureAwait(false);
                // La línea de detrás empieza en la última lectura (la que trajo este '\n').
                _instanteInicioLinea = _instanteLectura;
                consumidos = fin + 1;
                inicio = consumidos;
            }

            return Compactar(consumidos, lleno);
        }

        // Lo que no forma aún una línea pasa al principio y lo demás queda a cero; si el búfer creció de más y queda vacío,
        // vuelve a su tamaño inicial.
        private int Compactar(int consumidos, int lleno)
        {
            if (consumidos == 0)
                return lleno;

            int resto = lleno - consumidos;
            _bufer.AsSpan(consumidos, resto).CopyTo(_bufer);
            CryptographicOperations.ZeroMemory(_bufer.AsSpan(resto, lleno - resto));
            if (resto == 0 && _bufer.Length > MaxBytesRetenidos)
            {
                CryptographicOperations.ZeroMemory(_bufer);
                _bufer = GC.AllocateArray<byte>(TamanoInicial, pinned: true);
            }

            return resto;
        }

        // Una línea de más de MaxBytesLinea: lo que hay (el búfer lleno, sin '\n') y lo que llegue hasta el siguiente '\n' se
        // descarta sin procesarlo; si su principio deja leer el 'id', se responde un error con él (el cliente no espera para
        // siempre). Devuelve lo que queda detrás del '\n' (ya al principio de un búfer de tamaño inicial, si cabe), o -1 si
        // stdin se cerró antes.
        private async Task<int> DescartarLineaAsync(int lleno, CancellationToken token)
        {
            DepuracionInterna.Escribir($"línea de más de {MaxBytesLinea} bytes: se descarta");
            RequestId? id = TryRecuperarIdParcial(_bufer.AsSpan(0, lleno), out RequestId leido) ? leido : null;
            CryptographicOperations.ZeroMemory(_bufer);
            _logger.LineaStdinDemasiadoLarga(MaxBytesLinea);
            int resto;
            while (true)
            {
                int leidos = await LeerDeStdinAsync(_bufer.AsMemory(), token).ConfigureAwait(false);
                if (leidos == 0)
                    return -1;

                int salto = _bufer.AsSpan(0, leidos).IndexOf((byte)'\n');
                if (salto < 0)
                {
                    CryptographicOperations.ZeroMemory(_bufer.AsSpan(0, leidos));
                    continue;
                }

                resto = leidos - salto - 1;
                _bufer.AsSpan(salto + 1, resto).CopyTo(_bufer);
                CryptographicOperations.ZeroMemory(_bufer.AsSpan(resto, leidos - resto));
                break;
            }

            // Lo que siguió a la línea descartada llegó en la última lectura del descarte: se fecha con ella, antes de rechazar la
            // línea, como la de detrás de cualquier otra rechazada. Y como cualquier otra rechazada, una llegada desconocida que
            // termina aquí (LlegadasPeticiones.AnotarRechazada): lo que depende del directorio y empezó a llegar con ella en curso
            // falla sin enviar nada. Antes se fechaba después del rechazo, como si hubiera llegado después.
            _instanteLectura = InstantesLlamadas.Siguiente();
            _instanteInicioLinea = _instanteLectura;
            _llegadas?.AnotarRechazada();
            if (resto <= TamanoInicial)
            {
                byte[] inicial = GC.AllocateArray<byte>(TamanoInicial, pinned: true);
                _bufer.AsSpan(0, resto).CopyTo(inicial);
                CryptographicOperations.ZeroMemory(_bufer);
                _bufer = inicial;
            }

            if (id is { } conId)
                await PedirRespuestaDelLectorAsync(conId, (McpErrorCode.InvalidRequest, MensajeDemasiadoGrande), token).ConfigureAwait(false);

            return resto;
        }

        private void Crecer(int lleno)
        {
            byte[] mayor = GC.AllocateArray<byte>((int)Math.Min(2L * _bufer.Length, Array.MaxLength), pinned: true);
            _bufer.AsSpan(0, lleno).CopyTo(mayor);
            CryptographicOperations.ZeroMemory(_bufer);
            _bufer = mayor;
        }

        // Una línea completa (sin el '\n'): se examina, se deserializa, se anota su llegada, se pone a cero y se entrega. Lo que
        // el detector no deja pasar (DetectorClavesRepetidas: un nombre repetido, uno que no se puede decodificar, o que no es
        // JSON) se rechaza sin deserializarlo ni anotarlo, con su error y su id si se puede recuperar (si lo repetido es el
        // propio 'id', el primero).
        private async Task EntregarAsync(int inicio, int longitud, CancellationToken token)
        {
            JsonRpcMessage? mensaje = null;
            RequestId? idRecuperado = null;
            (McpErrorCode Codigo, string Texto)? sinIdLegible = null;
            (McpErrorCode Codigo, string Texto)? errorForma = null;
            // Rechazada ya leída, por el id de otra en vuelo (sin leer, cualquier otro rechazo): lo que fue, si era un tools/call.
            bool isRechazadaLeida = false;
            LectorLlamada.Llamada? llamadaRechazada = null;
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.ResultadoEnum.Valido;
            Memory<byte> linea = _bufer.AsMemory(inicio, longitud);
            try
            {
                if (linea.Span.Trim(" \t\r"u8).IsEmpty)
                    return;

                // Sin el BOM de UTF-8, si lo trae (como por HTTP); lo que se pone a cero es la línea entera.
                Span<byte> json = linea.Span[LongitudBom(linea.Span)..];
                FijarPeticionDeLaLinea(json);
                DepuracionInterna.Escribir($"línea de {longitud} bytes");
                examen = DetectorClavesRepetidas.Examinar(json);
                // Lo que el apartado del secreto no sabe mirar (SecretosEntrantes.MotivoRechazo) no llega al SDK: ni se vuelca, ni
                // se aparta, ni se deserializa ni se anota su llegada; la línea la pone a cero el finally. Lo que no se puede leer
                // con las opciones del SDK cambia 'examen' (NoEsJson o FalloInterno) y sigue como un rechazo del examen.
                errorForma = examen == DetectorClavesRepetidas.ResultadoEnum.Valido ? RechazoPorForma(json, ref examen, ref idRecuperado, ref sinIdLegible) : null;
                bool isSigue = examen == DetectorClavesRepetidas.ResultadoEnum.Valido && errorForma is null;
                // El 'contenido' grande de un ssh_write_file sale de la línea a la bandeja antes de que el SDK la lea
                // (ContenidosEntrantes): la línea se acorta (lo de detrás lo pone a cero el finally, que borra la línea entera).
                ContenidoVolcado? volcado = isSigue ? Volcar(ref json, ref examen) : null;
                // El secreto de un ssh_input sale de la línea antes de que el SDK la lea (SecretosEntrantes); se anota por id solo
                // si el mensaje resulta ser una petición tools/call (abajo).
                SecretoRetenido? retenido = isSigue && examen == DetectorClavesRepetidas.ResultadoEnum.Valido ? ExtraerSecreto(json, ref examen) : null;
                if (examen != DetectorClavesRepetidas.ResultadoEnum.Valido && volcado is not null)
                    _contenidos!.Soltar(volcado);
                if (errorForma is null && examen == DetectorClavesRepetidas.ResultadoEnum.Valido)
                {
                    mensaje = Deserializar(json, out idRecuperado, out bool isIdEnVuelo);
                    if (mensaje is null && idRecuperado is null && MotivoSinIdLegible(json) is { } motivo)
                        sinIdLegible = (McpErrorCode.InvalidRequest, motivo);
                    // Una petición con el id de otra aún en vuelo (sin su respuesta) no se entrega: -32600 con su id (abajo, por
                    // EnviarAsync).
                    // Su contenido volcado sale de la bandeja; su secreto se anota para que el de la primera quede
                    // rechazado (no se sabe de cuál era cada texto) y después se suelta solo su propia anotación (a cero).
                    if (isIdEnVuelo && mensaje is JsonRpcRequest repetida)
                    {
                        DepuracionInterna.Escribir($"petición con el id de otra en vuelo ({repetida.Id}): se rechaza sin entregarla");
                        _logger.LineaStdinIdEnVuelo();
                        idRecuperado = repetida.Id;
                        errorForma = (McpErrorCode.InvalidRequest, MensajeIdEnVuelo);
                        isRechazadaLeida = true;
                        if (repetida.Method == RequestMethods.ToolsCall)
                            llamadaRechazada = LlegadasPeticiones.LlamadaDe(repetida);
                        mensaje = null;
                        if (volcado is not null)
                        {
                            _contenidos!.Soltar(volcado);
                            volcado = null;
                        }

                        if (retenido is not null)
                        {
                            if (_secretos!.Anotar(retenido) is { } anotado)
                                _secretos.Soltar(anotado);
                            retenido = null;
                        }
                    }
                    if (volcado is not null)
                        _contenidos!.Atar(mensaje, volcado);
                    // Atado a ESTE mensaje (sus Items los comparte el SDK con MessageContext.Items), y solo si es un tools/call:
                    // es lo único que lo toma (FiltroSecretos), y solo entonces se anota por id. Cualquier otra cosa (una
                    // respuesta o un error del cliente, que el SDK no responde; otra petición; algo que no es un mensaje) lo deja
                    // a cero ya, sin anotarlo: no toca la anotación de una llamada en vuelo con el mismo id.
                    Debug.Assert(retenido is null || _secretos is not null, "solo hay apartado si hay SecretosEntrantes");
                    if (retenido is not null)
                        if (mensaje is JsonRpcRequest { Method: RequestMethods.ToolsCall } && _secretos!.Anotar(retenido) is { } anotado)
                            ((mensaje.Context ??= new JsonRpcMessageContext()).Items ??= new Dictionary<string, object?>(StringComparer.Ordinal))[SecretosEntrantes.ClaveItems] = anotado;
                        else if (mensaje is not JsonRpcRequest { Method: RequestMethods.ToolsCall })
                            _secretos!.Soltar(retenido);
                }
                else if (errorForma is null)
                {
                    Registrar(examen);
                    if (TryRecuperarId(json, out RequestId id))
                        idRecuperado = id;
                    else if (MotivoSinIdLegible(json) is not null)
                        // Con el id ilegible, el error del examen (p. ej. {"id":18.0,"id":5} es un nombre repetido), con id null.
                        sinIdLegible = ErrorDe(examen);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(linea.Span);
            }

            // Una línea rechazada (aquí no llega la que está en blanco) deja su llegada, ya terminada: sin leer, una desconocida
            // (podía ser un ssh_set_cwd, y lo de detrás que depende del directorio y empezó a llegar con ella en curso falla
            // cerrado); leída, la de su herramienta si era un tools/call (LlegadasPeticiones.AnotarRechazada).
            if (mensaje is null && (!isRechazadaLeida || llamadaRechazada is not null))
                _llegadas?.AnotarRechazada(llamadaRechazada);
            if (mensaje is not null)
                await WriteMessageAsync(mensaje, token).ConfigureAwait(false);
            else if (idRecuperado is { } id)
                await PedirRespuestaDelLectorAsync(id, errorForma ?? ErrorDe(examen), token).ConfigureAwait(false);
            else if (sinIdLegible is { } error)
                await PedirRespuestaDelLectorAsync(default, error, token).ConfigureAwait(false);
        }

        // Si la línea (JSON válido) no tiene la forma que el apartado del secreto sabe mirar (SecretosEntrantes.MotivoRechazo),
        // su error, y a quién responderlo: su id si se puede leer; id null si no se puede (un lote, una raíz que no es un objeto,
        // un id no válido); a nadie si no tiene (una notificación). null si la forma es buena o si la línea no se pudo leer
        // (entonces 'examen' dice por qué). Todo rechazo queda en el log, con el motivo y el byte donde se decidió: el de una
        // notificación no tiene otro rastro.
        private (McpErrorCode Codigo, string Texto)? RechazoPorForma(ReadOnlySpan<byte> json, ref DetectorClavesRepetidas.ResultadoEnum examen, ref RequestId? idRecuperado, ref (McpErrorCode Codigo, string Texto)? sinIdLegible)
        {
            if (SecretosEntrantes.MotivoRechazo(json, ref examen, out long posicion) is not { } motivo)
                return null;

            DepuracionInterna.Escribir("mensaje rechazado por su forma (un secreto fuera de su sitio, o 'params'/'arguments' que no son objetos)");
            _logger.MensajeStdinRechazadoPorForma(posicion, motivo);
            (McpErrorCode, string) error = (McpErrorCode.InvalidRequest, motivo);
            if (TryRecuperarId(json, out RequestId id))
                idRecuperado = id;
            else if (motivo is MensajeLote or SecretosEntrantes.MensajeNoEsObjeto || MotivoSinIdLegible(json) is not null)
                sinIdLegible = error;
            return error;
        }

        // Una línea rechazada sin id que recuperar: si es un lote (un array JSON, que MCP no admite) o un objeto con un 'id'
        // que TryRecuperarId no puede leer (null, un texto que no se puede desescapar, como un sustituto UTF-16 suelto, o algo
        // que no es texto ni un entero de 64 bits: 18.0, 1e3, true, un objeto), el texto del error que se responde con id null
        // (JSON-RPC 2.0, §5: el id no se pudo saber); antes se descartaba sin respuesta y el cliente esperaba para siempre (el
        // transporte del SDK 2.2.0 hace lo mismo). null si no tiene 'id' (una notificación no se responde) o no es JSON: se
        // queda en el log.
        internal static string? MotivoSinIdLegible(ReadOnlySpan<byte> linea)
        {
            try
            {
                Utf8JsonReader lector = new(linea, OpcionesRecuperacion);
                if (!lector.Read())
                    return null;
                if (lector.TokenType == JsonTokenType.StartArray)
                    return MensajeLote;
                if (lector.TokenType != JsonTokenType.StartObject)
                    return null;

                while (lector.Read() && lector.TokenType == JsonTokenType.PropertyName)
                {
                    bool isId = IsNombreId(ref lector);
                    if (!lector.Read())
                        return null;
                    if (!isId)
                    {
                        lector.Skip();
                        continue;
                    }

                    // Lo mismo que TryRecuperarId: un texto que se puede desescapar o un entero de 64 bits.
                    bool isLegible = lector.TokenType == JsonTokenType.String ? IsTextoLegible(ref lector) : lector.TokenType == JsonTokenType.Number && lector.TryGetInt64(out _);
                    DepuracionInterna.Escribir($"id de la línea rechazada: {lector.TokenType}{(lector.TokenType == JsonTokenType.Number ? " " + System.Text.Encoding.UTF8.GetString(lector.ValueSpan) : string.Empty)}");
                    return isLegible ? null : MensajeIdNoValido;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Flujo normal: no es JSON (o se corta antes del id); no hay a quién responder y queda en el log.
                DepuracionInterna.Escribir($"sin id que recuperar: {ex.GetType().Name}: {ex.Message}");
            }

            return null;
        }

        // Si el texto en el que está el lector se puede desescapar (GetString lanza con un sustituto UTF-16 suelto, \ud800).
        private static bool IsTextoLegible(ref Utf8JsonReader lector)
        {
            try
            {
                _ = lector.GetString();
                return true;
            }
            catch (InvalidOperationException ex)
            {
                DepuracionInterna.Escribir($"id de texto que no se puede desescapar: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        // Si el nombre de propiedad en el que está el lector es "id". Un nombre con un sustituto UTF-16 suelto (\ud800) no lo es,
        // pero ValueTextEquals lanza al desescaparlo: antes eso cortaba la búsqueda del id de detrás y la petición rechazada se
        // quedaba sin respuesta.
        private static bool IsNombreId(ref Utf8JsonReader lector)
        {
            try
            {
                return lector.ValueTextEquals("id"u8);
            }
            catch (InvalidOperationException ex)
            {
                DepuracionInterna.Escribir($"nombre de propiedad que no se puede desescapar (no es 'id'): {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        // El volcado del 'contenido' grande (si lo hay): 'json' pasa a ser la línea acortada. Un fallo inesperado del volcado
        // es un rechazo del mensaje (FalloInterno), nunca una caída del transporte ni un mensaje que sigue a medias.
        private ContenidoVolcado? Volcar(ref Span<byte> json, ref DetectorClavesRepetidas.ResultadoEnum examen)
        {
            if (_contenidos is null)
                return null;

            try
            {
                int longitud = json.Length;
                ContenidoVolcado? volcado = _contenidos.Volcar(json, ref longitud);
                json = json[..longitud];
                return volcado;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DepuracionInterna.Escribir($"fallo inesperado al volcar el contenido: {ex.GetType().Name}: {ex.Message}");
                examen = DetectorClavesRepetidas.ResultadoEnum.FalloInterno;
                return null;
            }
        }

        // El secreto de un ssh_input (si lo hay). Un fallo inesperado al apartarlo es un rechazo del mensaje (FalloInterno), como
        // uno del volcado: nunca una caída del transporte (que se llevaba todas las sesiones) ni un mensaje que sigue con el
        // secreto. La línea entera la pone a cero el finally de EntregarAsync.
        private SecretoRetenido? ExtraerSecreto(Span<byte> json, ref DetectorClavesRepetidas.ResultadoEnum examen)
        {
            if (_secretos is null)
                return null;

            try
            {
                return SecretosEntrantes.Extraer(json);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DepuracionInterna.Escribir($"fallo inesperado al apartar el secreto: {ex.GetType().Name}: {ex.Message}");
                examen = DetectorClavesRepetidas.ResultadoEnum.FalloInterno;
                return null;
            }
        }

        // Con la traza interna: el id de la línea (si se puede leer) para las líneas de la traza de lo que el transporte hace con
        // ella (EntregarAsync es async: no se escapa a la línea siguiente). Lo que hace el SDK lo marca su filtro de mensaje.
        [Conditional("DEBUG_INTERNAL_LOG")]
        internal static void FijarPeticionDeLaLinea(ReadOnlySpan<byte> json)
        {
            if (TryRecuperarId(json, out RequestId id))
                ContextoDepuracionInterna.FijarPeticion(id);
        }

        // 3 si el mensaje empieza por el BOM de UTF-8 (EF BB BF); si no, 0.
        internal static int LongitudBom(ReadOnlySpan<byte> mensaje) => mensaje.StartsWith("\uFEFF"u8) ? 3 : 0;

        private void Registrar(DetectorClavesRepetidas.ResultadoEnum examen)
        {
            if (examen == DetectorClavesRepetidas.ResultadoEnum.NombreRepetido)
                _logger.LineaStdinConNombreRepetido();
            else if (examen is DetectorClavesRepetidas.ResultadoEnum.NoVerificable or DetectorClavesRepetidas.ResultadoEnum.FalloInterno)
                _logger.LineaStdinNoVerificable();
            else
                _logger.LineaStdinNoEsMensaje(0);
        }

        // Los errores de lo que no pasa el examen (los mismos por HTTP: FiltroEntradaHttp).
        public const string MensajeNombreRepetido = "Invalid Request: duplicate JSON property name.";

        public const string MensajeFalloInterno = "Internal error: the message could not be checked because of an unexpected server error, so it was not processed.";

        public const string MensajeNoVerificable = "Invalid Request: the message could not be checked (a property name or a string value is not valid UTF-8 or has a lone UTF-16 surrogate escape).";

        public const string MensajeNoEsJson = "Failed to parse the JSON-RPC request.";

        public const string MensajeLote = "Invalid Request: JSON-RPC batches (a JSON array) are not supported; send each message as a single JSON object on its own line.";

        public const string MensajeIdNoValido = "Invalid Request: the 'id' must be a string (valid Unicode, without lone surrogates) or an integer number (without a fractional part or an exponent, and within 64 bits), so this request could not be answered with its id and was not processed.";

        public const string MensajeDemasiadoGrande = "Invalid Request: the message is larger than the maximum of 67108864 bytes (64 MiB), so it was discarded without processing it.";

        public const string MensajeIdEnVuelo = "Invalid Request: another request with the same id is still in progress, so this one was discarded without processing it.";

        // El código y el texto del error (Valido: un mensaje que el SDK no pudo deserializar, como NoEsJson).
        internal static (McpErrorCode Codigo, string Texto) ErrorDe(DetectorClavesRepetidas.ResultadoEnum examen) => examen switch
        {
            DetectorClavesRepetidas.ResultadoEnum.NombreRepetido => (McpErrorCode.InvalidRequest, MensajeNombreRepetido),
            DetectorClavesRepetidas.ResultadoEnum.NoVerificable => (McpErrorCode.InvalidRequest, MensajeNoVerificable),
            DetectorClavesRepetidas.ResultadoEnum.FalloInterno => (McpErrorCode.InternalError, MensajeFalloInterno),
            DetectorClavesRepetidas.ResultadoEnum.NoEsJson or DetectorClavesRepetidas.ResultadoEnum.Valido => (McpErrorCode.ParseError, MensajeNoEsJson),
            _ => (McpErrorCode.InvalidRequest, MensajeNoVerificable)
        };

        // El mensaje de la línea, o null si no lo es (con el id recuperado, si lo hay). Su llegada se anota solo si es una
        // petición, justo después de deserializarla y antes de entregarla (el orden no cambia: la lectura es secuencial y
        // entre las dos cosas no se cede el hilo). Una línea que el SDK rechaza dejaba una llegada que nunca empezaba y lo que
        // dependía de ella esperaba PlazoSinEmpezar (10 s). Una petición con el id de otra aún en vuelo (sin su respuesta) no se
        // anota: EntregarAsync la rechaza.
        // isIdEnVuelo: es una petición con el id de otra entregada que sigue en vuelo (se mira una sola vez, aquí).
        private JsonRpcMessage? Deserializar(ReadOnlySpan<byte> linea, out RequestId? idRecuperado, out bool isIdEnVuelo)
        {
            idRecuperado = null;
            isIdEnVuelo = false;
            JsonRpcMessage? mensaje;
            try
            {
                mensaje = (JsonRpcMessage?)JsonSerializer.Deserialize(linea, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)));
            }
            catch (JsonException ex)
            {
                DepuracionInterna.Escribir($"la línea no es un mensaje JSON-RPC (posición {ex.BytePositionInLine}): {ex.Message}");
                _logger.LineaStdinNoEsMensaje(ex.BytePositionInLine ?? 0);
                if (TryRecuperarId(linea, out RequestId id))
                    idRecuperado = id;
                return null;
            }

            if (mensaje is null)
                _logger.LineaStdinNoEsMensaje(0);
            else if (_llegadas is not null && mensaje is JsonRpcRequest recibida && IsEnVuelo(recibida.Id))
                isIdEnVuelo = true;
            else if (_llegadas is not null && mensaje is JsonRpcRequest peticion)
            {
                // Solo una petición deja su llegada: a una notificación, una respuesta o un error del cliente no los suelta
                // ninguna respuesta ni empiezan nunca, y lo de detrás los esperaría sin fin (las llegadas no caducan). Con el SDK
                // 2.2.0, lo que el lector toma por un tools/call con id llega siempre como petición; la guarda no depende de ello.
                _lector.Anadir(linea);
                LectorLlamada.Llamada llamada = _lector.Terminar();
                // Un tools/call que el SDK acepta y el lector no entendió: se lee del mensaje (LlegadasPeticiones.LlamadaDe).
                if (!llamada.IsLlamada)
                    llamada = LlegadasPeticiones.LlamadaDe(peticion);
                _llegadas.Anotar(llamada, _instanteInicioLinea);
                AnotarEnVuelo(peticion.Id, peticion.Method == RequestMethods.ToolsCall);
            }

            return mensaje;
        }

        private bool IsEnVuelo(RequestId id)
        {
            lock (_candadoEnVuelo)
                return _enVuelo.ContainsKey(id);
        }

        // Una petición entregada que no es un tools/call y sigue en vuelo (sin respuesta).
        private bool IsOtraEnVuelo(RequestId id)
        {
            lock (_candadoEnVuelo)
                return _enVuelo.TryGetValue(id, out bool isLlamada) && !isLlamada;
        }

        private void AnotarEnVuelo(RequestId id, bool isLlamada)
        {
            lock (_candadoEnVuelo)
                _enVuelo[id] = isLlamada;
        }

        private void QuitarEnVuelo(RequestId id)
        {
            lock (_candadoEnVuelo)
                _ = _enVuelo.Remove(id);
        }

        // La respuesta de error de una línea rechazada, sin esperarla (_respuestaLector), salvo que lo que el lector tiene pendiente
        // pase de TopeRespuestasLector: entonces espera antes a que salga lo de antes (o a que se rinda con el tope del cierre).
        private async Task PedirRespuestaDelLectorAsync(RequestId id, (McpErrorCode Codigo, string Texto) error, CancellationToken token)
        {
            if (Interlocked.Read(ref _bytesRespuestasLector) > TopeRespuestasLector)
            {
                AlPararLaLecturaPrueba?.Invoke();
                await _respuestaLector.ConfigureAwait(false);
            }

            _respuestaLector = ResponderErrorAsync(id, error, token);
        }

        // id: default (null en JSON) si no se pudo saber. El lector no la espera al pedirla (_respuestaLector): con stdout lleno y
        // nadie leyéndolo, esperar a escribirla le impedía ver el cierre de stdin, y el servidor no terminaba. Salen en el orden en
        // que se piden: cada una pide su turno para escribir antes de volver (el candado da los turnos por orden de llegada). Lo que
        // ocupa (el id y el texto, en caracteres de dos bytes, más el mensaje) cuenta para TopeRespuestasLector hasta que sale.
        private async Task ResponderErrorAsync(RequestId id, (McpErrorCode Codigo, string Texto) error, CancellationToken token)
        {
            (McpErrorCode codigo, string texto) = error;
            long ocupa = (2L * ((id.ToString()?.Length ?? 0) + texto.Length)) + 256;
            _ = Interlocked.Add(ref _bytesRespuestasLector, ocupa);
            try
            {
                await EnviarAsync(new JsonRpcError { Id = id, Error = new JsonRpcErrorDetail { Code = (int)codigo, Message = texto } }, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // Como el del SDK: un fallo al responder no corta la lectura; y al liberarse el transporte se deja sin responder.
                DepuracionInterna.Escribir($"no se pudo responder el error {codigo} a {id}: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _ = Interlocked.Add(ref _bytesRespuestasLector, -ocupa);
            }
        }

        // El 'id' de primer nivel de una línea que no se pudo deserializar entera (como el del SDK: solo el objeto de primer
        // nivel, saltando todo lo demás, con la profundidad máxima para que unos 'params' demasiado anidados no lo impidan).
        // Solo se crea un string si el id es de texto.
        internal static bool TryRecuperarId(ReadOnlySpan<byte> linea, out RequestId id)
        {
            id = default;
            try
            {
                Utf8JsonReader lector = new(linea, OpcionesRecuperacion);
                if (!lector.Read() || lector.TokenType != JsonTokenType.StartObject)
                    return false;

                while (lector.Read() && lector.TokenType != JsonTokenType.EndObject)
                {
                    if (lector.TokenType != JsonTokenType.PropertyName)
                        continue;

                    bool isId = IsNombreId(ref lector);
                    if (!lector.Read())
                        return false;

                    if (!isId)
                    {
                        lector.Skip();
                        continue;
                    }

                    if (lector.TokenType == JsonTokenType.String)
                    {
                        id = new RequestId(lector.GetString()!);
                        return true;
                    }

                    if (lector.TokenType == JsonTokenType.Number && lector.TryGetInt64(out long numero))
                    {
                        id = new RequestId(numero);
                        return true;
                    }

                    return false;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Flujo normal: la línea ya es un rechazo (no se pudo deserializar o no pasó el examen); sin id no se responde.
                DepuracionInterna.Escribir($"sin id que recuperar: {ex.GetType().Name}: {ex.Message}");
            }

            return false;
        }

        // El 'id' de primer nivel del principio de una línea que no ha llegado entera (la de más de MaxBytesLinea): como
        // TryRecuperarId, pero sin exigir que el JSON termine.
        internal static bool TryRecuperarIdParcial(ReadOnlySpan<byte> principio, out RequestId id)
        {
            id = default;
            try
            {
                Utf8JsonReader lector = new(principio, isFinalBlock: false, new JsonReaderState(OpcionesRecuperacion));
                if (!lector.Read() || lector.TokenType != JsonTokenType.StartObject)
                    return false;

                while (lector.Read() && lector.TokenType == JsonTokenType.PropertyName)
                {
                    bool isId = IsNombreId(ref lector);
                    if (!lector.Read())
                        return false;

                    if (!isId)
                    {
                        if (!lector.TrySkip())
                            return false;
                        continue;
                    }

                    if (lector.TokenType == JsonTokenType.String)
                    {
                        id = new RequestId(lector.GetString()!);
                        return true;
                    }

                    if (lector.TokenType == JsonTokenType.Number && lector.TryGetInt64(out long numero))
                    {
                        id = new RequestId(numero);
                        return true;
                    }

                    return false;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                DepuracionInterna.Escribir($"sin id en el principio de la línea demasiado larga: {ex.Message}");
            }

            return false;
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _isDispuesto, 1) != 0)
                return;

            // Liberándose (el host ya se para, y lo que respondía ya terminó o se dejó con el tope), no se espera más a ninguna
            // escritura, y el tope no vuelve a parar el host.
            _alPararse.Dispose();
            _alAgotarseElTope.Dispose();
            Cerrar();
            await _tope.CancelAsync().ConfigureAwait(false);
            await _fin.CancelAsync().ConfigureAwait(false);
            // La lectura de la consola no atiende el token: cerrar stdin la despierta.
            _entrada.Dispose();
            try
            {
                await _lectura.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Flujo normal: la lectura termina así al cerrar stdin y cancelar (LeerAsync ya la registró).
                DepuracionInterna.Escribir($"la lectura terminó al cerrar: {ex.GetType().Name}: {ex.Message}");
            }

            // La lectura abandonada pudo terminar después de que LeerAsync pusiera el búfer a cero, escribiendo en él: con la
            // entrada ya cerrada, ya no escribe nadie.
            CryptographicOperations.ZeroMemory(_bufer);
            _secretos?.Vaciar();
            _contenidos?.Vaciar();
            // Con una escritura abandonada aún dentro, el descriptor se cierra cuando ella termina (lo tiene tomado).
            await _salida.DisposeAsync().ConfigureAwait(false);
            _fin.Dispose();
            SetDisconnected();
        }
    }
}

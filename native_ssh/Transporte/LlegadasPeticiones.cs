using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;

namespace NativeSsh.Transporte
{
    // Por stdio, el orden en que llegan las llamadas. El SDK de MCP (2.2.0) atiende cada mensaje en su propia tarea y cede
    // el hilo antes de llamar a la herramienta, así que dos llamadas del mismo turno (ssh_set_cwd y una lectura relativa)
    // empiezan en cualquier orden: con el registro dentro de ssh_set_cwd (CambiosDirectorioPendientes) seguían saliendo
    // lecturas en el directorio anterior (medido con el binario: 1 de 20 lecturas, 4 de 10 ssh_exec). El único punto con
    // orden es la lectura de stdin: EntradaConLlegadasStream anota aquí cada línea (un mensaje JSON-RPC) antes de entregarla al
    // transporte, y el filtro de tools/call hace que lo que depende del directorio de trabajo espere a los ssh_set_cwd del
    // mismo destino (el mismo texto) que llegaron antes, hasta que respondan.
    // - Cada línea se lee en streaming (LectorLlamada), sin guardarla: también una de más de 64 KiB (un ssh_write_file o un
    //   ssh_exec grandes) tiene su llegada.
    // - Una llamada sin llegada propia (su línea no se entendió, o tenía un id, una herramienta o un destino de más de
    //   LectorLlamada.MaxPendiente bytes) espera a todos los ssh_set_cwd en curso de su destino, pero un ssh_set_cwd que
    //   llegó después no la espera a ella: en un sándwich 'set_cwd a; X; set_cwd b' X puede caer en b.
    // - Una llegada que no pasa por el filtro la suelta su respuesta (el SDK la rechazó antes: Responder) o su cancelación por
    //   el cliente (Cancelar, desde el manejador de notifications/cancelled de Arranque), no el tiempo: si el SDK tarda en
    //   llevarla al filtro, lo de detrás la sigue esperando, y la llamada cuya llegada soltó su cancelación no corre si llega
    //   después al filtro. Antes caducaba a los 10 s y lo de detrás seguía sin ella: una escritura pasaba antes que el
    //   ssh_set_readonly de delante, la cola se invertía, una lectura fallaba por un ssh_set_cwd que después se fijaba, y la
    //   llamada entregada tarde corría sin su llegada (con un instante nuevo y esperando a lo que llegó después).
    // - El «¿se fijó?» de un ssh_set_cwd nace en su llegada: lo que depende del directorio y esperaba a uno que terminó sin
    //   fijarse antes de registrar su cambio en su herramienta (lo rechazó el validador, falló antes de registrarlo, se
    //   canceló o agotó su tope aquí, o el SDK lo rechazó antes del filtro) falla aquí sin llamar a su herramienta (SinFijar).
    //   Antes, sin rastro del cambio, corría en el directorio anterior. Si ya lo había registrado, lo decide la herramienta de
    //   lo de detrás con su rastro y su texto (HerramientasSsh.EsperarCambiosDirectorioAsync). Igual detrás de una llegada
    //   desconocida que no llegó al filtro (podía ser un ssh_set_cwd): falla cerrado. Si llegó, cuenta lo que su filtro vio.
    // - Por HTTP no hay orden de llegada (cada llamada es una petición aparte): queda el registro dentro de ssh_set_cwd.
    // - La secuencia de cada llegada es su instante (InstantesLlamadas), y el filtro lo pasa a la herramienta: lo retenido aquí
    //   entra en ella cuando el ssh_set_cwd que esperaba ya terminó, o después de un ssh_reset_shell que llegó más tarde, y lo
    //   que cuenta para saber si dependía de un ssh_set_cwd que no se fijó, o si llegó antes del reset, es cuándo llegó.
    // - Lo que llega después de un ssh_reset_shell al mismo destino (el mismo texto), sea la herramienta que sea, espera a que
    //   el reset responda: es para el shell de después del reset. Sin esto, con el shell libre, un ssh_exec lanzado detrás del
    //   reset en el mismo turno podía salir de la cola antes de que el reset decidiera, y el reset lo cortaba con el shell
    //   viejo; una escritura igual; y con MaxSessions 1 una lectura chocaba con el shell que el reset aún no había cerrado.
    // - Igual tras un ssh_disconnect: lo que llega después con su mismo texto espera a que responda, porque es para la conexión
    //   nueva (sin esto, un ssh_exec lanzado detrás en el mismo turno entraba en la sesión que se cerraba y el cierre lo
    //   cancelaba). Otro ssh_disconnect y ssh_set_readonly no lo esperan: no esperan a lo que llegó antes, salvo a un
    //   ssh_reset_shell de su texto (y ssh_disconnect, además, a un ssh_set_readonly).
    // - Tras un ssh_set_readonly, con cualquier destino (el modo protege el servidor, no el texto) y también sin destino, espera
    //   lo que hace en el servidor algo que depende de la marca (IsAfectadaPorSoloLectura; también ssh_set_cwd, que fuera del
    //   modo abre el shell de login). La marca se añade cuando el nombre de la entrada se resuelve, y mientras el conjunto
    //   sigue vacío nadie comprueba nada: sin esto, un ssh_exec o una escritura lanzados detrás en el mismo turno llegaban al
    //   servidor si la resolución tardaba más que su camino hasta el envío. ssh_reset_shell no lo espera (decisión del
    //   usuario): su borrado de los temporales puede ir antes de la marca. Quien espera a una de estas llamadas que cambian el
    //   estado lo hace con el tope corto, también un ssh_set_cwd (el largo es el de la barrera, para las dependientes).
    // - Lo que espera a una de estas llamadas que cambian el estado (ssh_reset_shell, ssh_disconnect, ssh_set_readonly) y que
    //   seguía en curso cuando empezó a llegar no sigue si esa no se completó (respondió con error, la canceló el cliente o no
    //   llegó a su herramienta): falla sin llamar a la suya y lo dice (CambioNoCompletado), como lo que espera a un ssh_set_cwd
    //   que no se fijó. Un ssh_disconnect que ya sacó sus sesiones del gestor cuenta como hecho (lo de detrás tiene la conexión
    //   nueva), aunque después lo cancele el cliente o falle su cierre. Antes la esperaba y seguía: una escritura llegaba al servidor sin la marca, o un ssh_exec corría en la
    //   conexión o en el shell que no se cerraron (medido con el binario). Igual detrás de una llamada que pide una herramienta
    //   que native_ssh no tiene (una errata en el nombre) o de una línea que el transporte rechaza sin leerla (un nombre
    //   repetido): podía ser cualquiera de ellas y no se completa nunca, así que lo de detrás no tiene que esperarla. Salvo lo
    //   que no envía nada al servidor ni corre en una conexión (ssh_status, ssh_set_readonly: IsSinServidor), que espera igual
    //   y sigue: ssh_status da el estado de ese momento y ssh_set_readonly marca.
    // - La cola del shell, en el orden de llegada (ILlegadaLlamada.TurnoEnLaCola): la orden de un ssh_exec, ssh_write_file,
    //   ssh_replace_file_content o ssh_set_cwd (y la colocación de ssh_upload_file) entra en la cola cuando los de esas
    //   cuatro que llegaron antes con su mismo texto de destino (o una llegada desconocida) han dejado allí su último paso o
    //   han terminado (FinEncolado). Solo se aplaza esa entrada, no la respuesta: lo de detrás responde en su propia espera,
    //   con su id. Su tope, TopeEspera, solo corre mientras la de delante no espera a la cola ni a una transferencia (una
    //   cadena legítima, un reemplazo detrás de una compilación larga, no lo agota); si se agota, no se envía y su aviso lo
    //   dice (MensajeTurno). Nadie espera a una subida (puede durar mucho): la descripción de ssh_upload_file lo dice.
    // - ssh_reset_shell y ssh_cancel no esperan a nada: cortan al momento lo que había. Una llegada desconocida que llega al SDK
    //   (un tools/call sin un 'name' que se pueda leer) no cuenta como reset, ssh_disconnect ni ssh_set_readonly: lo que no
    //   depende del directorio no la espera (sin nombre, no es ninguna de ellas).
    public sealed class LlegadasPeticiones(TimeProvider reloj)
    {
        // Más que lo que puede durar un ssh_set_cwd (dos peticiones de 30 s con su margen): solo salta si algo se atasca.
        public static readonly TimeSpan PlazoEspera = TimeSpan.FromSeconds(HerramientasSsh.MaxSegundosEspera);

        // Lo que un ssh_set_cwd espera, como barrera, a las llamadas dependientes que llegaron antes: más que lo que puede
        // tardar en responder la más lenta (un ssh_exec: su propia espera a un ssh_set_cwd anterior y esperarSegundos).
        public static readonly TimeSpan PlazoBarrera = TimeSpan.FromSeconds(4 * HerramientasSsh.MaxSegundosEspera);

        // Los dos topes (solo las pruebas los cambian). Cuentan desde que la llamada esperada empieza a ejecutarse (pasa sus
        // propias esperas), no desde que llegó: una cadena legítima ('ssh_exec sleep 140;
        // set_cwd b; ssh_exec') no agota el tope de la tercera mientras set_cwd b espera, como barrera, a la primera.
        internal TimeSpan TopeEspera { get; init; } = PlazoEspera;
        internal TimeSpan TopeBarrera { get; init; } = PlazoBarrera;

        // Solo para pruebas: se llama al agotarse el tope del turno a una de delante que sigue sin dejar su último paso, antes de
        // que su espera termine con el error (EsperarEncoladaAsync).
        internal Action? TopeAgotadoPrueba { get; init; }

        // Solo para pruebas: las ventanas del tope que vence, que en producción solo coinciden con el final de lo de delante por
        // una carrera. En el turno, ya decidido que alguien sigue sin dejar su último paso y antes de componer el aviso
        // (EsperarTurnoAsync); en el filtro, al agotarse la espera a las anteriores y antes de decidir nada con ellas, y ya
        // decidido que alguna sigue en curso y antes de componer el error.
        internal Action? TrasDecidirTopeTurnoPrueba { get; init; }

        internal Action? TopeAgotadoFiltroPrueba { get; init; }

        internal Action? TrasDecidirTopeFiltroPrueba { get; init; }

        private readonly Lock _candado = new();
        private readonly Dictionary<string, Llegada> _porId = new(StringComparer.Ordinal);

        // Los ids cuya llegada soltó su cancelación antes de que llegaran al filtro (Cancelar), bajo _candado: si el SDK la lleva
        // después, no corre. Sale al llegar al filtro o al responderse. Crece solo con las canceladas que el SDK ni lleva al filtro
        // ni responde: con el SDK 2.2.0 llegan siempre al filtro, con su token cancelado (ni el SDK ni los filtros de delante
        // —los de mensaje, FiltroTapado, el de la traza— miran el token antes de pasarla).
        private readonly HashSet<string> _canceladas = new(StringComparer.Ordinal);

        // Por texto de destino, las llegadas (Secuencia) de los ssh_disconnect que cortaron (su herramienta respondió sin error o
        // sacó sus sesiones del gestor), bajo _candado: las MaxCortesPorDestino últimas. Lo que dependía de un ssh_set_cwd que no
        // se fijó no falla si entre los dos llegó uno de estos con su mismo texto (IsCortadoEntre): tras el corte, su directorio
        // es el $HOME de la conexión nueva, no el anterior. Si el que cuenta ya no está entre los guardados, falla como antes (de
        // más, nunca de menos).
        private readonly Dictionary<string, Queue<long>> _cortes = new(StringComparer.Ordinal);

        private const int MaxCortesPorDestino = 64;

        // isDependiente: una herramienta que puede depender del directorio de trabajo (por su nombre, sin mirar si su ruta
        // es absoluta: lo que espera un ssh_set_cwd, de más nunca de menos).
        private sealed class Llegada(LlegadasPeticiones llegadas, long secuencia, string? destino, string? herramienta, bool isDependiente, bool isDesconocida = false) : ILlegadaLlamada
        {
            // Un tools/call cuya herramienta o destino no se pudieron leer: puede ser un ssh_set_cwd de cualquier destino, así
            // que es una barrera para todos (de más, nunca de menos).
            public bool IsDesconocida { get; } = isDesconocida;

            public long Secuencia { get; } = secuencia;

            // La lectura de stdin que trajo el primer byte de su línea (TransporteStdio): anterior a su anotación.
            public long InstanteLectura { get; init; }

            public string? Destino { get; } = destino;
            public string? Herramienta { get; } = herramienta;
            public bool IsSetCwd { get; } = herramienta == "ssh_set_cwd";
            public bool IsReset { get; } = herramienta == "ssh_reset_shell";
            public bool IsDesconexion { get; } = herramienta == "ssh_disconnect";
            public bool IsSoloLectura { get; } = herramienta == "ssh_set_readonly";

            // Cambia el estado de la sesión o del destino: quien la espera lo hace con el tope corto (también un ssh_set_cwd).
            public bool IsCambioDeEstado => IsReset || IsDesconexion || IsSoloLectura;

            // Pide una herramienta que native_ssh no tiene (una errata en su nombre): no llega a ninguna (el SDK la rechaza) y
            // podía ser cualquiera de las que cambian el estado.
            public bool IsInexistente { get; } = herramienta is not null && !IsHerramientaDeNativeSsh(herramienta);

            // El transporte la rechazó sin leerla (AnotarRechazada: un nombre repetido, no es JSON, su forma…): una desconocida
            // que no llegó a ninguna herramienta.
            public bool IsRechazadaSinLeer { get; init; }

            // Podía ser cualquier herramienta y no se completa: lo que espera a una que cambia el estado no sigue detrás de ella.
            public bool IsCualquieraSinHacer => IsInexistente || IsRechazadaSinLeer;

            // Va en la foto de lo que seguía en curso cuando llegó otra (CambiosAnteriores): puede decidir el directorio de lo de
            // detrás (un ssh_set_cwd, una desconocida) o si sigue (una que cambia el estado, o una que podía serlo).
            public bool IsDeLaFoto => IsSetCwd || IsDesconocida || IsCambioDeEstado || IsInexistente;
            public bool IsDependiente { get; } = isDependiente;
            public TaskCompletionSource Fin { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Ha pasado sus propias esperas y se ejecuta (o ya no se ejecutará): desde aquí cuenta el tope de quien la espera.
            public TaskCompletionSource Empezo { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool IsEmpezada { get; set; }

            // Las de la foto (IsDeLaFoto) que seguían en curso cuando llegó esta (Anotar): entre ellas, el ssh_set_cwd que decide
            // en qué directorio queda lo que esta haga (SinFijar) y las que cambian el estado, o podían hacerlo, de cuyo final
            // depende que esta siga (CambioNoCompletado). Solo lo lee su filtro, que lo suelta al terminar.
            public Llegada[] CambiosAnteriores { get; set; } = [];

            // Cuándo terminó (InstantesLlamadas.Siguiente, bajo _candado al salir de _porId; 0 mientras sigue). Solo para las de
            // la foto (AnotarFin).
            public long FinInstante { get; set; }

            // Su llamada respondió sin error (ni el validador ni su herramienta la rechazaron): un ssh_set_cwd, fijado. Se
            // escribe antes de Fin, y quien lo lee ya vio Fin.
            private volatile bool _isSinError;

            public bool IsSinError
            {
                get => _isSinError;
                set => _isSinError = value;
            }

            // El cliente canceló su llamada (notifications/cancelled) mientras su filtro o su herramienta la atendían: el SDK no
            // le responde (MensajeSinFijar no remite a su respuesta). Se escribe antes de Fin, como IsSinError.
            private volatile bool _isCanceladaPorElCliente;

            public bool IsCanceladaPorElCliente
            {
                get => _isCanceladaPorElCliente;
                set => _isCanceladaPorElCliente = value;
            }

            private volatile bool _isCambioRegistrado;

            public bool IsCambioRegistrado => _isCambioRegistrado;

            public void MarcarCambioRegistrado() => _isCambioRegistrado = true;

            public bool IsCortadoDesde(long desde, string? texto) => Destino is { } destino && DestinoSsh.IsMismoTexto(destino, texto) && llegadas.IsCortadoEntre(destino, desde, Secuencia);

            // Lo que vio su filtro (una llegada desconocida que sí llegó a él): su herramienta y su destino.
            private volatile bool _isVista;

            public bool IsVista => _isVista;

            public string? HerramientaVista { get; private set; }

            public string? DestinoVisto { get; private set; }

            public void Ver(string? herramientaVista, string? destinoVisto)
            {
                (HerramientaVista, DestinoVisto) = (herramientaVista, destinoVisto);
                _isVista = true;
            }

            // La cola del shell. IsOrdenadaEnCola: lo que llega detrás con su texto espera a que deje en la cola su último paso
            // (una desconocida, de más: podía ser una de esas). IsConTurno: sus órdenes esperan su turno.
            public bool IsOrdenadaEnCola => IsDesconocida || Herramienta is "ssh_exec" or "ssh_write_file" or "ssh_replace_file_content" or "ssh_set_cwd";

            public bool IsConTurno => IsConTurnoEnLaCola(Herramienta);

            // Ya dejó en la cola su último paso, o terminó sin dejarlo (y sin ninguna orden esperando su turno).
            public TaskCompletionSource FinEncolado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly Lock _candadoCola = new();
            private int _pasosAplazados;
            private bool _isUltimoEnCola;
            private bool _isTerminadaCola;

            // Peticiones suyas sin terminar (AnotarPeticion), y la señal de que pasa de esperar a no esperar o al revés: espera
            // mientras tiene alguna o alguna orden suya espera su turno (_pasosAplazados), que es esperar a la cola de delante.
            // Antes contaba solo las peticiones, y una llamada que terminó con su orden aún esperando turno agotaba el tope de
            // la de detrás mientras la de delante seguía en marcha.
            private int _peticionesEnCurso;
            private TaskCompletionSource _cambioEspera = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task? TurnoEnLaCola() => llegadas.Turno(this);

            public void AnotarPasoAplazado()
            {
                lock (_candadoCola)
                    if (_pasosAplazados++ == 0 && _peticionesEnCurso == 0)
                        CambiarEspera();
            }

            public void PasoEnLaCola(bool isUltimoPaso, bool isAplazada)
            {
                bool isCompleta;
                lock (_candadoCola)
                {
                    if (isAplazada && --_pasosAplazados == 0 && _peticionesEnCurso == 0)
                        CambiarEspera();
                    _isUltimoEnCola |= isUltimoPaso;
                    isCompleta = _isUltimoEnCola || (_isTerminadaCola && _pasosAplazados == 0);
                }

                if (isCompleta)
                    llegadas.CompletarEncolado(this);
            }

            // Su llamada terminó (o no llegará al filtro): si no le queda ninguna orden esperando su turno, lo de detrás ya
            // puede entrar.
            public void TerminarCola()
            {
                bool isCompleta;
                lock (_candadoCola)
                {
                    _isTerminadaCola = true;
                    isCompleta = _isUltimoEnCola || _pasosAplazados == 0;
                }

                if (isCompleta)
                    llegadas.CompletarEncolado(this);
            }

            public void AnotarPeticion(Peticion peticion)
            {
                lock (_candadoCola)
                    if (_peticionesEnCurso++ == 0 && _pasosAplazados == 0)
                        CambiarEspera();
                _ = peticion.Finalizacion.ContinueWith(static (_, llegada) => ((Llegada)llegada!).PeticionTerminada(), this, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }

            private void PeticionTerminada()
            {
                lock (_candadoCola)
                    if (--_peticionesEnCurso == 0 && _pasosAplazados == 0)
                        CambiarEspera();
            }

            // Bajo _candadoCola.
            private void CambiarEspera()
            {
                TaskCompletionSource anterior = _cambioEspera;
                _cambioEspera = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = anterior.TrySetResult();
            }

            // Si ahora espera (tiene alguna petición sin terminar o alguna orden esperando su turno) y la señal de su próximo
            // cambio.
            public (bool IsEsperando, Task Cambio) EstadoEspera()
            {
                lock (_candadoCola)
                    return (_peticionesEnCurso > 0 || _pasosAplazados > 0, _cambioEspera.Task);
            }
        }

        // Las llegadas ordenadas en la cola (Llegada.IsOrdenadaEnCola) que aún no han dejado en ella su último paso, en orden de
        // llegada. Bajo _candado, como su FinEncolado (CompletarEncolado): en la lista solo hay las que no lo tienen completado.
        private readonly List<Llegada> _pendientesCola = [];

        // Llegadas pendientes (solo para pruebas).
        internal int Pendientes
        {
            get
            {
                lock (_candado)
                    return _porId.Count;
            }
        }

        // Una línea completa de stdin, sin el '\n' (para pruebas: EntradaConLlegadasStream la lee en streaming).
        internal void AnotarLinea(ReadOnlySpan<byte> linea) => AnotarLinea(linea, InstantesLlamadas.Siguiente());

        // Como la de arriba, con el instante de la lectura que trajo la línea (para pruebas).
        internal void AnotarLinea(ReadOnlySpan<byte> linea, long instanteLectura)
        {
            LectorLlamada lector = new();
            lector.Anadir(linea);
            Anotar(lector.Terminar(), instanteLectura);
        }

        // Lo leído de una línea completa de stdin. Solo interesan las llamadas a herramientas (tools/call con id).
        internal void Anotar(LectorLlamada.Llamada llamada) => Anotar(llamada, InstantesLlamadas.Siguiente());

        // Una línea que el transporte rechaza antes de anotarla deja la llegada que le toca, ya terminada sin fijar nada (nadie
        // la espera en la cola):
        // - sin leerla (no es JSON, un nombre repetido, su forma, más de MaxBytesLinea): podía ser un ssh_set_cwd, y cuenta como
        //   una llegada desconocida, como una que llega al SDK y este rechaza. Lo que depende del directorio y empezó a llegar con
        //   ella en curso falla cerrado (SinFijar); lo que empieza a llegar cuando ya se rechazó, no. Antes no dejaba rastro
        //   y lo de detrás corría en el directorio anterior (medido con el binario, una con 'name' numérico: 20 de 20);
        // - leída, por el id de otra petición en vuelo (llamada): la de su herramienta, que no se ejecutó (un ssh_set_cwd, sin
        //   fijarse; lo demás no decide el directorio de nadie).
        internal void AnotarRechazada(LectorLlamada.Llamada? llamada = null)
        {
            bool isDesconocida = llamada is not { IsLlamada: true, IsDesconocida: false };
            string? herramienta = isDesconocida ? null : llamada!.Value.Herramienta;
            Llegada llegada = new(this, InstantesLlamadas.Siguiente(), isDesconocida ? null : llamada!.Value.Destino, herramienta, isDesconocida || IsHerramientaDependiente(herramienta), isDesconocida) { IsRechazadaSinLeer = isDesconocida };
            lock (_candado)
                AnotarFin(llegada);
            _ = llegada.Empezo.TrySetResult();
            _ = llegada.Fin.TrySetResult();
            _ = llegada.FinEncolado.TrySetResult();
        }

        // instanteLectura: el de la lectura de stdin que trajo el primer byte de la línea (TransporteStdio), anterior a la
        // anotación. Las líneas de un mismo trozo se anotan una tras otra, y un ssh_set_cwd rechazado sin E/S (el validador) puede
        // terminar entre la suya y la de detrás; y una línea de varios MiB termina de llegar mucho después de empezar: lo que
        // terminó después de esa lectura seguía en curso cuando empezó a llegar la de detrás.
        internal void Anotar(LectorLlamada.Llamada llamada, long instanteLectura)
        {
            long secuencia = InstantesLlamadas.Siguiente();
            if (!llamada.IsLlamada || llamada.Id is not { } id)
                return;

            string? herramienta = llamada.Herramienta;
            string? destino = llamada.Destino;

            Llegada llegada = new(this, secuencia, destino, herramienta, llamada.IsDesconocida || IsHerramientaDependiente(herramienta), llamada.IsDesconocida) { InstanteLectura = instanteLectura };
            lock (_candado)
            {
                if (_porId.ContainsKey(id))
                    return;

                llegada.CambiosAnteriores = CambiosEnCurso(instanteLectura);
                DepuracionInterna.Escribir($"llegada {id} ({herramienta ?? "desconocida"}): secuencia={secuencia} lectura={instanteLectura} cambios anteriores={llegada.CambiosAnteriores.Length}");
                _porId[id] = llegada;
                if (llegada.IsOrdenadaEnCola)
                    _pendientesCola.Add(llegada);
            }
        }

        // La clave de una petición: "n:" y el número o "s:" y el texto (1 y "1" son distintas, como para RequestId); null sin id.
        internal static string? Clave(RequestId id) => id.Id switch
        {
            long numero => "n:" + numero.ToString(System.Globalization.CultureInfo.InvariantCulture),
            string texto => "s:" + texto,
            _ => null
        };

        // Lo que se sabe de un tools/call ya deserializado, cuando el lector no lo entendió (un id o un número de más de
        // MaxPendiente bytes, p. ej.): su id, su herramienta y su destino, leídos del mensaje como los lee el SDK ('name' y
        // 'arguments' sin distinguir mayúsculas; 'destino', tal cual). Si no se pueden leer, una llegada desconocida.
        internal static LectorLlamada.Llamada LlamadaDe(JsonRpcRequest peticion)
        {
            if (peticion.Method != RequestMethods.ToolsCall || Clave(peticion.Id) is not { } id)
                return default;

            try
            {
                if (peticion.Params is not JsonObject parametros || !parametros.TryGetPropertyValue("name", out JsonNode? nombre) || nombre is not JsonValue valorNombre || valorNombre.GetValueKind() != JsonValueKind.String)
                    return new LectorLlamada.Llamada(true, id, null, null, IsDesconocida: true);

                string? destino = null;
                if (parametros.TryGetPropertyValue("arguments", out JsonNode? nodo) && nodo is JsonObject argumentos)
                    foreach (KeyValuePair<string, JsonNode?> argumento in argumentos)
                        if (argumento.Key == "destino" && argumento.Value is JsonValue valor && valor.GetValueKind() == JsonValueKind.String)
                            destino = valor.GetValue<string>();

                return new LectorLlamada.Llamada(true, id, valorNombre.GetValue<string>(), destino);
            }
            catch (Exception ex)
            {
                DepuracionInterna.Escribir($"llegada desconocida de {id}: {ex.GetType().Name}: {ex.Message}");
                return new LectorLlamada.Llamada(true, id, null, null, IsDesconocida: true);
            }
        }

        // Se ha respondido a la petición 'id' (stdio): si su llegada no empezó (el SDK la rechazó antes del filtro: un '_meta' o
        // un 'task' que no entiende, p. ej.), termina ya: lo que dependa de ella deja de esperarla.
        public void Responder(RequestId id)
        {
            if (Clave(id) is not { } clave)
                return;

            Llegada? llegada;
            lock (_candado)
            {
                _ = _canceladas.Remove(clave);
                if (!_porId.TryGetValue(clave, out llegada) || llegada.IsEmpezada)
                    return;

                _ = _porId.Remove(clave);
                AnotarFin(llegada);
            }

            DepuracionInterna.Escribir($"llegada de {clave} terminada al responder sin haber empezado");
            llegada.CambiosAnteriores = [];
            _ = llegada.Empezo.TrySetResult();
            _ = llegada.Fin.TrySetResult();
            llegada.TerminarCola();
        }

        // El cliente canceló la petición 'id' (notifications/cancelled; el SDK avisa después de cancelar su token): si su llegada
        // aún no empezó (el SDK no la ha llevado al filtro), termina ya, como al responder, y queda dicho que la canceló el cliente
        // (lo que la esperaba lo cuenta así: no tiene respuesta). Si el SDK la lleva después al filtro, no corre (_canceladas). Ya
        // empezada, la suelta su filtro.
        public void Cancelar(RequestId id)
        {
            if (Clave(id) is not { } clave)
                return;

            Llegada? llegada;
            lock (_candado)
            {
                if (!_porId.TryGetValue(clave, out llegada) || llegada.IsEmpezada)
                    return;

                _ = _porId.Remove(clave);
                llegada.IsCanceladaPorElCliente = true;
                AnotarFin(llegada);
                _ = _canceladas.Add(clave);
            }

            DepuracionInterna.Escribir($"llegada de {clave} terminada al cancelarla el cliente sin haber empezado");
            llegada.CambiosAnteriores = [];
            _ = llegada.Empezo.TrySetResult();
            _ = llegada.Fin.TrySetResult();
            llegada.TerminarCola();
        }

        // El manejador de notifications/cancelled del servidor (Arranque). Una notificación que no se entiende (sin requestId, o
        // con uno que no es un id) se ignora, como manda MCP.
        public void AlCancelar(JsonRpcNotification notificacion)
        {
            CancelledNotificationParams? cancelacion;
            try
            {
                cancelacion = notificacion.Params is JsonObject parametros ? (CancelledNotificationParams?)JsonSerializer.Deserialize(parametros, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(CancelledNotificationParams))) : null;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                // Flujo normal: una cancelación que no se entiende no se atiende.
                DepuracionInterna.Escribir($"cancelación que no se entiende: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            if (cancelacion is not null)
                Cancelar(cancelacion.RequestId);
        }

        // Filtro de tools/call (va el primero: también las llamadas que rechaza ValidadorArgumentos terminan su llegada).
        public McpRequestHandler<CallToolRequestParams, CallToolResult> Filtro(McpRequestHandler<CallToolRequestParams, CallToolResult> siguiente) =>
            async (contexto, token) =>
            {
                string? id = contexto.JsonRpcRequest is { } peticion ? Clave(peticion.Id) : null;
                Llegada? propia = null;
                bool isCanceladaAntes = false;
                if (id is not null)
                    lock (_candado)
                        if (_porId.TryGetValue(id, out Llegada? candidata) && !candidata.IsEmpezada)
                        {
                            // Solo una que no haya empezado: otra petición con el mismo id no se apropia de la de una en curso.
                            propia = candidata;
                            propia.IsEmpezada = true;
                        }
                        else
                            isCanceladaAntes = _canceladas.Remove(id);

                // Su llegada la soltó su cancelación: correría fuera de su sitio (sin su llegada, detrás de lo que llegó después).
                if (isCanceladaAntes)
                {
                    DepuracionInterna.Escribir($"llamada {id} cancelada por el cliente antes de llegar al filtro: no corre");
                    throw new OperationCanceledException("El cliente canceló la llamada antes de que empezara: no se ha ejecutado.", token);
                }

                try
                {
                    string? herramienta = contexto.Params?.Name;
                    IDictionary<string, JsonElement>? argumentos = contexto.Params?.Arguments;
                    // ssh_reset_shell y ssh_cancel no esperan a nada (ssh_cancel no lleva destino; con uno de más, el validador
                    // lo rechaza después, sin hacerle esperar antes). Lo demás pasa aunque no lleve destino (ssh_input): lo que
                    // depende de la marca espera a un ssh_set_readonly de cualquier destino.
                    string? destino = Texto(argumentos, "destino");
                    propia?.Ver(herramienta, destino);
                    if (herramienta is not null and not ("ssh_reset_shell" or "ssh_cancel"))
                    {
                        bool isDependiente = destino is not null && DependeDelDirectorio(herramienta, argumentos);
                        // Un ssh_set_cwd es una barrera: espera también a las dependientes que llegaron antes (sándwich
                        // 'set_cwd a; X; set_cwd b': sin esto, b podía empezar antes que X y X caía en b). Y espera a los
                        // ssh_reset_shell del destino que llegaron antes; salvo que también cambie el estado (otro
                        // ssh_disconnect o ssh_set_readonly), a sus ssh_disconnect; y, si depende de la marca, a los
                        // ssh_set_readonly de cualquier destino (IsAnterior).
                        bool isBarrera = herramienta == "ssh_set_cwd";
                        bool isTrasDesconexion = herramienta is not ("ssh_disconnect" or "ssh_set_readonly");
                        bool isTrasSoloLectura = IsAfectadaPorSoloLectura(herramienta, argumentos);
                        Llegada[] anteriores = Anteriores(destino, propia, isBarrera, isDependiente, isTrasDesconexion, isTrasSoloLectura);
                        if (anteriores.Length > 0)
                        {
                            // La barrera espera a las llamadas dependientes que llegaron antes con su tope largo; a una que cambia
                            // el estado (reset, ssh_disconnect, ssh_set_readonly), como cualquier otra llamada, con el corto:
                            // responde en cuanto cierra o marca.
                            Task[] esperas = new Task[anteriores.Length];
                            for (int i = 0; i < anteriores.Length; i++)
                                esperas[i] = EsperarAsync(anteriores[i], isBarrera && !anteriores[i].IsCambioDeEstado ? TopeBarrera : TopeEspera, reloj, token);
                            try
                            {
                                await Task.WhenAll(esperas).ConfigureAwait(false);
                            }
                            catch (TimeoutException ex)
                            {
                                TopeAgotadoFiltroPrueba?.Invoke();
                                // Flujo normal: una llamada anterior no terminó en su tope. Se decide con una sola foto de las que
                                // siguen en curso, tomada con todas las esperas ya terminadas, y el error se compone con esa misma
                                // foto: vacía (lo de delante terminó al vencer), la llamada sigue; si no, el error las nombra. Antes no
                                // se volvía a mirar y el error releía el estado: con lo de delante ya terminado, nombraba un
                                // ssh_reset_shell que no existía.
                                Llegada[] pendientes = Array.FindAll(anteriores, static anterior => !anterior.Fin.Task.IsCompleted);
                                if (pendientes.Length > 0)
                                {
                                    TrasDecidirTopeFiltroPrueba?.Invoke();
                                    DepuracionInterna.Escribir($"tope agotado (corto {TopeEspera}, barrera {TopeBarrera}) esperando a {pendientes.Length} de {anteriores.Length} anteriores en {destino} (barrera={isBarrera}): {ex.Message}");
                                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = MensajeTope(destino, isBarrera, pendientes, TopeEspera, TopeBarrera) }] };
                                }

                                DepuracionInterna.Escribir($"tope agotado esperando a {anteriores.Length} anteriores en {destino}, pero al decidir ya no queda ninguna en curso: sigue; {ex.Message}");
                            }
                        }

                        // Lo que parte del directorio que deja el último ssh_set_cwd que llegó antes (o de una llegada que no se
                        // pudo leer) no sigue si ese terminó sin fijarse antes de registrar su cambio: el directorio sería el
                        // anterior. Sin llegada propia, entre los que acaba de esperar.
                        if (isDependiente && DependeDelAnterior(herramienta, argumentos) && SinFijar(propia?.CambiosAnteriores ?? anteriores, destino!, propia) is { } sinFijar)
                        {
                            DepuracionInterna.Escribir($"{herramienta} de {destino}: la llamada anterior que decide su directorio ({sinFijar.HerramientaVista ?? sinFijar.Herramienta ?? "desconocida"}) terminó sin fijarlo antes de su herramienta");
                            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = MensajeSinFijar(sinFijar, herramienta, argumentos, destino!) }] };
                        }

                        // Lo que esperaba a una llamada que cambia el estado y que no se completó tampoco sigue: correría sin la
                        // marca, o en la conexión o el shell que no se cerraron. Sin llegada propia, entre las que acaba de esperar.
                        // Lo que no envía nada al servidor ni corre en una conexión sí sigue (IsSinServidor).
                        if (!IsSinServidor(herramienta) && CambioNoCompletado(propia?.CambiosAnteriores ?? anteriores, destino, isTrasDesconexion, isTrasSoloLectura) is { } noCompletado)
                        {
                            DepuracionInterna.Escribir($"{herramienta} de {destino}: la llamada anterior que cambia el estado ({noCompletado.Herramienta ?? "desconocida"}) no se completó");
                            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = MensajeCambioNoCompletado(noCompletado, herramienta, destino) }] };
                        }
                    }

                    _ = propia?.Empezo.TrySetResult();
                    if (propia is not null)
                        InstantesLlamadas.FijarLlegada(propia);
                    CallToolResult resultado = await siguiente(contexto, token).ConfigureAwait(false);
                    if (propia is not null && resultado.IsError != true)
                        propia.IsSinError = true;
                    return resultado;
                }
                catch (OperationCanceledException) when (propia is not null && token.IsCancellationRequested)
                {
                    // Flujo normal: el cliente canceló la llamada (en el filtro o en su herramienta); queda dicho para lo que la
                    // esperaba, y se relanza.
                    propia.IsCanceladaPorElCliente = true;
                    throw;
                }
                finally
                {
                    if (propia is not null)
                    {
                        propia.CambiosAnteriores = [];
                        lock (_candado)
                        {
                            if (id is not null && _porId.TryGetValue(id, out Llegada? actual) && ReferenceEquals(actual, propia))
                                _ = _porId.Remove(id);
                            AnotarFin(propia);
                            // Antes de Fin: lo que lo esperaba ya lo ve.
                            if (propia is { IsDesconexion: true, Destino: { } cortado } && (propia.IsSinError || propia.IsCambioRegistrado))
                                AnotarCorte(cortado, propia.Secuencia);
                        }
                        _ = propia.Empezo.TrySetResult();
                        _ = propia.Fin.TrySetResult();
                        propia.TerminarCola();
                    }
                }
            };

        // Espera a que la llamada anterior empiece a ejecutarse (sin tope propio: sus esperas tienen el suyo) y, desde ahí,
        // a que termine, como mucho 'tope'.
        // El tope corre con el reloj de la clase, como el del turno y la caducidad (antes, con el del sistema: ninguna prueba
        // podía ver que es de 120 s).
        private static async Task EsperarAsync(Llegada llegada, TimeSpan tope, TimeProvider reloj, CancellationToken token)
        {
            await llegada.Empezo.Task.WaitAsync(token).ConfigureAwait(false);
            await llegada.Fin.Task.WaitAsync(tope, reloj, token).ConfigureAwait(false);
        }

        // El error cuando se agota el tope: el plazo de verdad (120 s esperando a un ssh_set_cwd, a un ssh_reset_shell, a un
        // ssh_disconnect o a un ssh_set_readonly, también un ssh_set_cwd; 480 s un ssh_set_cwd, como barrera, esperando a las
        // llamadas dependientes que llegaron antes) y qué sigue en curso. destino: el de la llamada (null sin él: entonces solo
        // puede esperar a un ssh_set_readonly). enCurso: la foto de las anteriores que seguían en curso al decidir (nunca vacía):
        // el mensaje no vuelve a leer su estado. Con solo llamadas que cambian el estado en curso, la espera agotada es la suya,
        // también la de un ssh_set_cwd, y el mensaje lo dice; si no, el de la barrera o el del ssh_set_cwd anterior.
        private static string MensajeTope(string? destino, bool isBarrera, Llegada[] enCurso, TimeSpan topeEspera, TimeSpan topeBarrera)
        {
            System.Text.StringBuilder pendientes = new();
            bool isSoloResets = true;
            bool isSoloCierres = true;
            bool isSoloEstado = true;
            foreach (Llegada llegada in enCurso)
            {
                isSoloResets &= llegada.IsReset;
                isSoloCierres &= llegada.IsReset || llegada.IsDesconexion;
                isSoloEstado &= llegada.IsReset || llegada.IsDesconexion || llegada.IsSoloLectura;
                if (llegada.Herramienta is { } nombre && !pendientes.ToString().Contains(nombre, StringComparison.Ordinal))
                    _ = pendientes.Append(pendientes.Length > 0 ? ", " : string.Empty).Append(nombre);
            }

            string segundos = topeEspera.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
            string segundosBarrera = topeBarrera.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
            return isBarrera && !isSoloEstado
                ? $"Este ssh_set_cwd espera a que respondan las llamadas de {destino} que llegaron antes que él (para no cambiarles el directorio a medias), y una sigue en curso {segundosBarrera} s después de empezar a ejecutarse ({pendientes}). No se ha cambiado el directorio: espera a que responda (ssh_status la muestra) y repite ssh_set_cwd."
                : isSoloResets
                ? $"Hay un ssh_reset_shell de {destino} lanzado antes que esta llamada que sigue en curso {segundos} s después de empezar a ejecutarse: esta llamada es para el shell de después del reset. No se ha ejecutado nada: espera a que ssh_reset_shell responda y repite la llamada."
                : isSoloCierres
                ? $"Hay un ssh_disconnect de {destino} lanzado antes que esta llamada que sigue en curso {segundos} s después de empezar a ejecutarse: esta llamada es para la conexión nueva de después. No se ha ejecutado nada: espera a que ssh_disconnect responda y repite la llamada."
                : isSoloEstado
                ? $"Hay un ssh_set_readonly lanzado antes que esta llamada que sigue en curso {segundos} s después de empezar a ejecutarse: lo que esta llamada haga en el servidor depende de si su destino queda en solo lectura. No se ha ejecutado nada: espera a que ssh_set_readonly responda y repite la llamada."
                : $"Hay un ssh_set_cwd de {destino} lanzado antes que esta llamada que sigue en curso {segundos} s después de empezar a ejecutarse: esta llamada depende del directorio de trabajo y se resolvería contra el anterior. No se ha ejecutado nada: espera a que ssh_set_cwd responda (ssh_status lo muestra) y repite la llamada, o usa una ruta absoluta.";
        }

        // El turno de una orden de 'llegada' en la cola del shell (ILlegadaLlamada.TurnoEnLaCola): null si no espera (no es una
        // llamada con turno, o no queda ninguna anterior de su texto sin dejar su último paso); si no, la espera a todas ellas.
        private Task? Turno(Llegada llegada)
        {
            if (!llegada.IsConTurno)
                return null;

            Llegada[] anteriores;
            lock (_candado)
            {
                int cuantos = 0;
                foreach (Llegada anterior in _pendientesCola)
                    if (IsAnteriorEnCola(anterior, llegada))
                        cuantos++;

                if (cuantos == 0)
                    return null;

                anteriores = new Llegada[cuantos];
                int i = 0;
                foreach (Llegada anterior in _pendientesCola)
                    if (IsAnteriorEnCola(anterior, llegada))
                        anteriores[i++] = anterior;
            }

            llegada.AnotarPasoAplazado();
            return EsperarTurnoAsync(anteriores, llegada.Destino);
        }

        private static bool IsAnteriorEnCola(Llegada anterior, Llegada llegada) =>
            anterior.Secuencia < llegada.Secuencia && !anterior.FinEncolado.Task.IsCompleted && (anterior.IsDesconocida || IsMismoDestino(anterior, llegada.Destino));

        // Espera a que cada anterior deje en la cola su último paso; si una no lo hace en su tope, TimeoutException con el aviso
        // para la petición.
        private async Task EsperarTurnoAsync(Llegada[] anteriores, string? destino)
        {
            Task[] esperas = new Task[anteriores.Length];
            for (int i = 0; i < anteriores.Length; i++)
                esperas[i] = EsperarEncoladaAsync(anteriores[i]);
            try
            {
                await Task.WhenAll(esperas).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                // Flujo normal: una anterior agotó su tope sin dejar su último paso. Se decide y se compone el aviso con una sola
                // foto de las que siguen sin dejarlo, tomada con las demás esperas ya terminadas: vacía, no queda nada delante y la
                // orden entra; si no, no se envía y el aviso nombra las de la foto. Antes se decidía con una lectura y se componía
                // con otra: la de delante podía dejar su paso entre las dos, y el aviso salía con la lista vacía.
                Llegada[] pendientes = Array.FindAll(anteriores, static anterior => !anterior.FinEncolado.Task.IsCompleted);
                if (pendientes.Length == 0)
                {
                    DepuracionInterna.Escribir($"turno en la cola de {destino}: el tope se agotó, pero al terminar las demás esperas ya no queda nada delante: {ex.Message}");
                    return;
                }

                TrasDecidirTopeTurnoPrueba?.Invoke();
                DepuracionInterna.Escribir($"turno en la cola de {destino} sin llegar ({TopeEspera} en marcha sin esperar): {ex.Message}");
                throw new TimeoutException(MensajeTurno(destino, pendientes, TopeEspera), ex);
            }
        }

        // Desde que la anterior empieza a ejecutarse (pasa sus propias esperas), hasta que deja su último paso en la cola; el
        // tope solo corre mientras no espera a la cola ni a una transferencia (no tiene ninguna petición sin terminar): lo que
        // espera ahí lo acotan los plazos de lo que tiene delante y los suyos. Su empiezo lo da su filtro o, si no llega a él, su
        // respuesta o su cancelación (antes, también su caducidad a los 10 s).
        private async Task EsperarEncoladaAsync(Llegada llegada)
        {
            await llegada.Empezo.Task.ConfigureAwait(false);
            while (!llegada.FinEncolado.Task.IsCompleted)
            {
                (bool isEsperando, Task cambio) = llegada.EstadoEspera();
                Task<Task> algo = Task.WhenAny(llegada.FinEncolado.Task, cambio);
                if (isEsperando)
                {
                    _ = await algo.ConfigureAwait(false);
                    continue;
                }

                try
                {
                    _ = await algo.WaitAsync(TopeEspera, reloj).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Flujo normal: sigue en marcha sin esperar a nada y sin dejar su último paso; si no cambió entretanto, el
                    // tope se agotó.
                    if (!llegada.FinEncolado.Task.IsCompleted && !cambio.IsCompleted)
                    {
                        TopeAgotadoPrueba?.Invoke();
                        throw;
                    }
                }
            }
        }

        // Ya dejó su último paso en la cola, o terminó: deja de ser una anterior para lo que llega detrás. Se completa y sale de
        // la lista bajo el mismo candado con que Turno la recorre dos veces (contar y rellenar): si no, una que terminara entre
        // las dos dejaba un hueco en la foto. Las continuaciones de FinEncolado son asíncronas: bajo el candado no corre nada.
        private void CompletarEncolado(Llegada llegada)
        {
            lock (_candado)
                if (llegada.FinEncolado.TrySetResult())
                    _ = _pendientesCola.Remove(llegada);
        }

        // El aviso de la orden que no entra en la cola porque una anterior de su texto no dejó la suya a tiempo: cuáles seguían
        // sin dejarla al decidir (sinDejarla, la foto: el aviso no vuelve a leer su estado) y el plazo. Empieza como el de una
        // encolada cancelada: no se envió nada.
        private static string MensajeTurno(string? destino, Llegada[] sinDejarla, TimeSpan tope)
        {
            System.Text.StringBuilder pendientes = new();
            foreach (Llegada anterior in sinDejarla)
            {
                string nombre = anterior.Herramienta ?? "una llamada que no se pudo leer";
                if (!pendientes.ToString().Contains(nombre, StringComparison.Ordinal))
                    _ = pendientes.Append(pendientes.Length > 0 ? ", " : string.Empty).Append(nombre);
            }

            string segundos = tope.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
            return $"Cancelada antes de empezar: una llamada a {destino} lanzada antes que esta ({pendientes}) lleva {segundos} s en marcha sin dejar su orden en la cola del shell (sin contar lo que esperó a la cola o a una transferencia), y esta va detrás de ella. No se ha enviado nada al servidor: espera a que esa llamada responda (ssh_status la muestra) y repite esta.";
        }

        // Los ssh_set_cwd y las llegadas desconocidas ya terminados que aún pueden contar para una línea leída antes de su fin y
        // sin anotar (CambiosEnCurso): los que terminaron después de la última lectura cuyas líneas se anotan. Bajo _candado.
        private readonly List<Llegada> _terminadasCambio = [];

        // Bajo _candado, al salir de _porId (filtro, Responder, Cancelar): su instante de fin, y a la lista si es de la foto: puede
        // decidir el directorio de lo que llegó con ella, o si sigue.
        private void AnotarFin(Llegada llegada)
        {
            if (!llegada.IsDeLaFoto)
                return;

            llegada.FinInstante = InstantesLlamadas.Siguiente();
            _terminadasCambio.Add(llegada);
        }

        // Bajo _candado: las de la foto (Llegada.IsDeLaFoto) que seguían en curso cuando se leyó la línea que llega ahora
        // (instanteLectura), que pueden decidir su directorio o si sigue (Llegada.CambiosAnteriores): las que siguen en _porId y
        // las que terminaron después de esa lectura. Las que terminaron antes ya no cuentan para nadie (las líneas se anotan en el
        // orden de sus lecturas: su respuesta pudo verse) y salen de la lista.
        private Llegada[] CambiosEnCurso(long instanteLectura)
        {
            _ = _terminadasCambio.RemoveAll(terminada => terminada.FinInstante < instanteLectura);
            int cuantos = _terminadasCambio.Count;
            foreach (Llegada llegada in _porId.Values)
                if (llegada.IsDeLaFoto && !llegada.Fin.Task.IsCompleted)
                    cuantos++;

            if (cuantos == 0)
                return [];

            Llegada[] enCurso = new Llegada[cuantos];
            int i = 0;
            foreach (Llegada terminada in _terminadasCambio)
                enCurso[i++] = terminada;
            foreach (Llegada llegada in _porId.Values)
                if (llegada.IsDeLaFoto && !llegada.Fin.Task.IsCompleted)
                    enCurso[i++] = llegada;
            return enCurso;
        }

        // Entre 'candidatas' (ya terminadas: se esperó a las que seguían en curso), la última que pudo cambiar el directorio de
        // 'destino', si terminó sin fijarlo antes de registrar su cambio; null si no hay ninguna, si se fijó (o lo registró: lo
        // decide la herramienta) o si entre ella y 'propia' cortó un ssh_disconnect de su texto (el directorio es entonces el $HOME
        // de la conexión nueva). Sin llegada propia no se sabe qué llegó antes: cuenta siempre.
        private Llegada? SinFijar(Llegada[] candidatas, string destino, Llegada? propia)
        {
            Llegada? ultima = null;
            foreach (Llegada candidata in candidatas)
                if (IsCambioPosible(candidata, destino) && (ultima is null || candidata.Secuencia > ultima.Secuencia))
                    ultima = candidata;
            return ultima is { IsSinError: false, IsCambioRegistrado: false } && !(propia is not null && IsCortadoEntre(destino, ultima.Secuencia, propia.Secuencia)) ? ultima : null;
        }

        // Bajo _candado: el corte de un ssh_disconnect de ese texto, con su llegada (por su texto normalizado: ClaveDeTexto).
        private void AnotarCorte(string destino, long secuencia)
        {
            string clave = ClaveDeTexto(destino);
            if (!_cortes.TryGetValue(clave, out Queue<long>? cortes))
                _cortes[clave] = cortes = new Queue<long>();
            if (cortes.Count == MaxCortesPorDestino)
                _ = cortes.Dequeue();
            cortes.Enqueue(secuencia);
        }

        // ¿Cortó un ssh_disconnect de ese texto que llegó entre 'desde' y 'hasta' (sin contarlas)?
        private bool IsCortadoEntre(string destino, long desde, long hasta)
        {
            lock (_candado)
            {
                if (!_cortes.TryGetValue(ClaveDeTexto(destino), out Queue<long>? cortes))
                    return false;

                foreach (long corte in cortes)
                    if (corte > desde && corte < hasta)
                        return true;

                return false;
            }
        }

        // Si la llegada pudo cambiar el directorio de 'destino': un ssh_set_cwd de ese destino; una desconocida, si su filtro la
        // vio como un ssh_set_cwd de ese destino o si no llegó a verla (el SDK la rechazó antes: no se sabe qué era).
        private static bool IsCambioPosible(Llegada llegada, string destino) =>
            llegada.IsDesconocida
                ? !llegada.IsVista || (llegada.HerramientaVista == "ssh_set_cwd" && DestinoSsh.IsMismoTexto(llegada.DestinoVisto, destino))
                : llegada.IsSetCwd && IsMismoDestino(llegada, destino);

        // Entre 'candidatas' (las de la foto de la llamada o, sin llegada propia, las que acaba de esperar), una que cambia el
        // estado y que la llamada esperaba, que terminó sin completarse (respondió con error, la canceló el cliente o no llegó a su
        // herramienta): un ssh_set_readonly, si lo que hace depende de la marca; un ssh_disconnect de su destino, si espera a los
        // ssh_disconnect; un ssh_reset_shell de su destino. Salvo si ya había registrado su cambio (un ssh_disconnect que sacó sus
        // sesiones del gestor: lo de detrás tiene la conexión nueva para la que era). O una que podía ser cualquiera de ellas y no se completa nunca (una
        // herramienta que no existe, una línea rechazada sin leer), si la llamada espera a alguna (lleva destino o depende de la
        // marca): esa no hace falta que haya terminado. null si no hay ninguna.
        private static Llegada? CambioNoCompletado(Llegada[] candidatas, string? destino, bool isTrasDesconexion, bool isTrasSoloLectura)
        {
            foreach (Llegada candidata in candidatas)
            {
                bool isLaEsperaba = candidata.IsCualquieraSinHacer
                    ? destino is not null || isTrasSoloLectura
                    : (candidata.IsSoloLectura && isTrasSoloLectura)
                        || (candidata.IsDesconexion && isTrasDesconexion && IsMismoDestino(candidata, destino))
                        || (candidata.IsReset && IsMismoDestino(candidata, destino));
                if (isLaEsperaba && (candidata.IsCualquieraSinHacer || (candidata.Fin.Task.IsCompleted && !candidata.IsSinError && !(candidata.IsDesconexion && candidata.IsCambioRegistrado))))
                    return candidata;
            }

            return null;
        }

        // El error de lo que no sigue porque la llamada que cambiaba el estado no se completó (herramienta: la de la llamada;
        // destino: el suyo, el mismo texto que el de un ssh_disconnect o un ssh_reset_shell que esperaba). Detrás de un reset,
        // según lo que haga la llamada con el shell: lo que va por él (sus órdenes entran en la cola: IsConTurnoEnLaCola) era para
        // el de después del reset y espera a que se complete; ssh_disconnect no corre en él (lo cierra) y lo demás va por canales
        // aparte: no dependen del reset y basta con repetirlas. Antes las tres recibían el texto del shell. No dicen cómo quedó el
        // shell: un reset que no se completó porque un ssh_disconnect lanzado después cortó su destino (con otro texto, que esto
        // no espera) no lo cerró, pero ese ssh_disconnect sí, y decían que seguía como estaba.
        private static string MensajeCambioNoCompletado(Llegada noCompletado, string herramienta, string? destino)
        {
            // «Si llegó»: el cliente pudo cancelarla justo cuando fallaba por otra causa, y el SDK no responde a lo cancelado (como en
            // HerramientasSsh.MensajeSetCwdNoFijado).
            string porque = noCompletado.IsCanceladaPorElCliente ? ": el cliente lo canceló, sin respuesta," : " (su respuesta, si llegó, dice por qué),";
            return noCompletado.IsInexistente
                ? "No se ha enviado nada: una llamada lanzada antes que esta pide una herramienta que native_ssh no tiene (¿una errata en su nombre?) y podía ser un ssh_set_cwd, un ssh_set_readonly, un ssh_disconnect o un ssh_reset_shell, de los que depende lo que hace esta. Corrígela y repite esta llamada."
                : noCompletado.IsRechazadaSinLeer
                ? "No se ha enviado nada: una llamada lanzada antes que esta no se pudo leer y podía ser un ssh_set_cwd, un ssh_set_readonly, un ssh_disconnect o un ssh_reset_shell, de los que depende lo que hace esta. Repite la llamada."
                : noCompletado.IsSoloLectura
                ? $"No se ha enviado nada: el ssh_set_readonly lanzado antes que esta llamada no marcó nada{porque} y lo que esta llamada haga en el servidor depende de si su destino queda en solo lectura. Cuando ssh_set_readonly responda sin error, repite esta llamada."
                : noCompletado.IsDesconexion
                ? $"No se ha enviado nada: el ssh_disconnect de {destino} lanzado antes que esta llamada no se completó{porque} y esta llamada era para la conexión nueva de después: correría en la que no se cerró. Cuando ssh_disconnect responda sin error, repite esta llamada."
                : IsConTurnoEnLaCola(herramienta)
                ? $"No se ha enviado nada: el ssh_reset_shell de {destino} lanzado antes que esta llamada no se completó{porque} y esta llamada era para el shell de después del reset. Cuando ssh_reset_shell responda sin error, repite esta llamada."
                : herramienta == "ssh_disconnect"
                ? $"No se ha enviado nada: el ssh_reset_shell de {destino} lanzado antes que esta llamada no se completó{porque} y esta llamada lo esperaba, así que no ha cerrado nada. ssh_disconnect no depende del reset: repite esta llamada."
                : $"No se ha enviado nada: el ssh_reset_shell de {destino} lanzado antes que esta llamada no se completó{porque} y esta llamada lo esperaba. Esta llamada va por un canal aparte, no por el shell, y no depende del reset: repítela.";
        }

        // Las herramientas cuyas órdenes entran en la cola del shell persistente (la colocación, en ssh_upload_file): lo que hacen
        // corre en el shell. Lo demás que lleva destino va por canales aparte (sftp o exec) o, ssh_disconnect, lo cierra.
        private static bool IsConTurnoEnLaCola(string? herramienta) =>
            herramienta is "ssh_exec" or "ssh_write_file" or "ssh_replace_file_content" or "ssh_set_cwd" or "ssh_upload_file";

        // Si lo que hace la llamada parte del directorio que deja un ssh_set_cwd anterior: un ssh_set_cwd, solo con una ruta
        // relativa ('' y '~' vuelven a $HOME y una absoluta no parte de ninguno, así que se fijan aunque el anterior no lo
        // hiciera); lo demás que depende del directorio, siempre.
        private static bool DependeDelAnterior(string herramienta, IDictionary<string, JsonElement>? argumentos) =>
            herramienta != "ssh_set_cwd" || (Texto(argumentos, "ruta") is { Length: > 0 } ruta && IsRelativa(ruta));

        // El error de lo que no sigue: el de una llegada que no se pudo leer, o el de un ssh_set_cwd que no se fijó
        // (HerramientasSsh.MensajeSetCwdNoFijado), con lo que usaría el directorio anterior.
        private static string MensajeSinFijar(Llegada sinFijar, string herramienta, IDictionary<string, JsonElement>? argumentos, string destino)
        {
            bool isInfo = herramienta == "ssh_info";
            string? ruta = herramienta is "ssh_exec" or "ssh_info" ? null : RutaRelativa(argumentos);
            return sinFijar.IsDesconocida && !sinFijar.IsVista
                ? HerramientasSsh.MensajeLlegadaIlegible(destino, ruta, isInfo)
                : HerramientasSsh.MensajeSetCwdNoFijado(destino, ruta, isInfo, isParadaPorReset: false, sinFijar.IsCanceladaPorElCliente);
        }

        // La primera ruta relativa de la llamada ('rutas' o 'ruta'; sin ella, '.'), para el error.
        private static string RutaRelativa(IDictionary<string, JsonElement>? argumentos)
        {
            if (argumentos is not null && argumentos.TryGetValue("rutas", out JsonElement rutas) && rutas.ValueKind == JsonValueKind.Array)
                foreach (JsonElement elemento in rutas.EnumerateArray())
                    if (elemento.ValueKind == JsonValueKind.String && TextoDe(elemento) is { } texto && IsRelativa(texto))
                        return texto.Length == 0 ? "." : texto;

            string? ruta = Texto(argumentos, "ruta");
            return string.IsNullOrEmpty(ruta) ? "." : ruta;
        }

        // Lo que llegó antes que 'propia' y sigue sin terminar: del mismo destino, si depende del directorio (isDependiente), los
        // ssh_set_cwd y, con isBarrera (un ssh_set_cwd), también las llamadas dependientes; los ssh_reset_shell; y, con
        // isTrasDesconexion, los ssh_disconnect; de cualquier destino, con isTrasSoloLectura, los ssh_set_readonly. Sin llegada
        // propia, todo eso que siga en curso.
        private Llegada[] Anteriores(string? destino, Llegada? propia, bool isBarrera, bool isDependiente, bool isTrasDesconexion, bool isTrasSoloLectura)
        {
            lock (_candado)
            {
                int cuantos = 0;
                foreach (Llegada llegada in _porId.Values)
                    if (IsAnterior(llegada, destino, propia, isBarrera, isDependiente, isTrasDesconexion, isTrasSoloLectura))
                        cuantos++;

                Llegada[] anteriores = new Llegada[cuantos];
                int i = 0;
                foreach (Llegada llegada in _porId.Values)
                    if (IsAnterior(llegada, destino, propia, isBarrera, isDependiente, isTrasDesconexion, isTrasSoloLectura))
                        anteriores[i++] = llegada;
                return anteriores;
            }
        }

        private static bool IsAnterior(Llegada llegada, string? destino, Llegada? propia, bool isBarrera, bool isDependiente, bool isTrasDesconexion, bool isTrasSoloLectura) =>
            !ReferenceEquals(llegada, propia) && !llegada.Fin.Task.IsCompleted && (propia is null || llegada.Secuencia < propia.Secuencia)
            && ((isDependiente && (llegada.IsSetCwd || llegada.IsDesconocida || (isBarrera && llegada.IsDependiente)) && (llegada.IsDesconocida || IsMismoDestino(llegada, destino)))
                || (llegada.IsReset && IsMismoDestino(llegada, destino))
                || (isTrasDesconexion && llegada.IsDesconexion && IsMismoDestino(llegada, destino))
                || (isTrasSoloLectura && llegada.IsSoloLectura));

        // El mismo texto de destino, normalizado como lo lee DestinoSsh.TryParse (sin los blancos de alrededor): un blanco de más
        // no es otro texto. Antes se comparaba tal cual, y un ssh_exec con "x" no esperaba al ssh_set_cwd de "x " que había
        // llegado antes (si este no se fijaba, el comando corría en el directorio anterior: medido con el binario, 20 de 20).
        // Dos alias distintos de la misma sesión siguen siendo otro texto (herramientas.md).
        private static bool IsMismoDestino(Llegada llegada, string? destino) => DestinoSsh.IsMismoTexto(llegada.Destino, destino);

        // La clave de los cortes de un texto de destino (_cortes): el texto normalizado (IsMismoDestino).
        private static string ClaveDeTexto(string destino) => DestinoSsh.SinBlancosAlrededor(destino).ToString();

        // Lo que espera a un ssh_set_readonly anterior, de cualquier destino: lo que hace en el servidor algo que depende de la
        // marca. Lo que el modo rechaza (ExigirEscrituraPermitidaAsync): ssh_exec, ssh_write_file, ssh_replace_file_content,
        // ssh_upload_file y ssh_input; ssh_logs de podman (se rechaza) y de docker (se rechaza si es podman, y fuera del modo va
        // como escritura), o de cualquier fuente que no sea systemd ni pm2 (de más, nunca de menos). ssh_disconnect: en solo
        // lectura no borra lo que native_ssh dejó en el servidor (ExigirConexionParaBorrarAsync al cerrar). ssh_info: su sondeo
        // prueba el candado de las escrituras (un temporal) solo fuera de solo lectura. ssh_set_cwd: fuera del modo abre el
        // shell de login si aún no lo está, y en solo lectura no se abre; espera siempre, porque ese estado puede cambiar
        // entre la llegada y la ejecución. Lo demás no cambia con el modo y no espera: las lecturas, ssh_download_file,
        // ssh_status, ssh_output, ssh_guide y otro ssh_set_readonly.
        private static bool IsAfectadaPorSoloLectura(string herramienta, IDictionary<string, JsonElement>? argumentos) => herramienta switch
        {
            "ssh_exec" or "ssh_write_file" or "ssh_replace_file_content" or "ssh_upload_file" or "ssh_input" or "ssh_disconnect" or "ssh_info" or "ssh_set_cwd" => true,
            "ssh_logs" => Texto(argumentos, "fuente") is not ("systemd" or "pm2"),
            _ => false
        };

        // Las que no envían nada al servidor ni corren en una conexión, de las que pueden esperar a una llamada que cambia el
        // estado: ssh_status (lee el estado que guarda native_ssh) y ssh_set_readonly (marca aquí; resuelve su nombre con ssh -G
        // y el DNS, no con el servidor). Detrás de una que no se completó, fallar cerradas no protegería nada (ssh_set_readonly
        // dejaría además el destino sin marcar) y el texto de MensajeCambioNoCompletado no sería cierto para ellas: siguen, con el
        // estado de ese momento. ssh_output y ssh_guide tampoco envían nada, pero no llegan aquí con nada que esperar (no llevan
        // destino ni dependen de la marca), y ssh_cancel no espera a nada.
        private static bool IsSinServidor(string herramienta) => herramienta is "ssh_status" or "ssh_set_readonly";

        // Las herramientas de native_ssh, las de tools/list (lo comprueba una prueba contra las registradas): una llamada con otro
        // nombre no llega a ninguna (el SDK la rechaza).
        internal static readonly string[] HerramientasDeNativeSsh =
        [
            "ssh_exec", "ssh_input", "ssh_output", "ssh_cancel", "ssh_status", "ssh_set_cwd", "ssh_reset_shell", "ssh_disconnect", "ssh_set_readonly",
            "ssh_read_file", "ssh_write_file", "ssh_replace_file_content", "ssh_search", "ssh_find", "ssh_list_dir", "ssh_stat",
            "ssh_upload_file", "ssh_download_file", "ssh_logs", "ssh_info", "ssh_guide"
        ];

        internal static bool IsHerramientaDeNativeSsh(string herramienta) => Array.IndexOf(HerramientasDeNativeSsh, herramienta) >= 0;

        // Las herramientas que pueden depender del directorio de trabajo (DependeDelDirectorio sin mirar la ruta).
        private static bool IsHerramientaDependiente(string? herramienta) =>
            herramienta is "ssh_exec" or "ssh_set_cwd" or "ssh_info" or "ssh_read_file" or "ssh_write_file" or "ssh_replace_file_content" or "ssh_search" or "ssh_list_dir" or "ssh_find" or "ssh_stat" or "ssh_upload_file" or "ssh_download_file";

        // Si la llamada depende del directorio de trabajo: ssh_exec, ssh_set_cwd y ssh_info (dice el directorio de trabajo y su
        // sondeo corre en él) siempre; las de 'ruta' (o 'rutas') si
        // alguna es relativa (sin ruta, '.'); '~' y '~/…' no (se expanden al $HOME del usuario remoto).
        internal static bool DependeDelDirectorio(string herramienta, IDictionary<string, JsonElement>? argumentos)
        {
            switch (herramienta)
            {
                case "ssh_exec" or "ssh_set_cwd" or "ssh_info":
                    return true;
                case "ssh_read_file" or "ssh_write_file" or "ssh_replace_file_content" or "ssh_search" or "ssh_list_dir" or "ssh_find" or "ssh_stat" or "ssh_upload_file" or "ssh_download_file":
                    break;
                default:
                    return false;
            }

            if (argumentos is not null && argumentos.TryGetValue("rutas", out JsonElement rutas) && rutas.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement ruta in rutas.EnumerateArray())
                    if (ruta.ValueKind != JsonValueKind.String || IsRelativa(TextoDe(ruta)))
                        return true;
                return false;
            }

            return IsRelativa(Texto(argumentos, "ruta"));
        }

        private static bool IsRelativa(string? ruta) =>
            string.IsNullOrEmpty(ruta) || !(ruta.StartsWith('/') || HerramientasSsh.IsConTilde(ruta));

        private static string? Texto(IDictionary<string, JsonElement>? argumentos, string nombre) =>
            argumentos is not null && argumentos.TryGetValue(nombre, out JsonElement valor) && valor.ValueKind == JsonValueKind.String ? TextoDe(valor) : null;

        // El texto, o null si no se puede decodificar (un escape \ud800 suelto o UTF-8 no válido; el transporte ya rechaza esos
        // mensajes): una ruta así se toma como relativa (espera; de más, nunca de menos) y la llamada la rechaza el validador.
        private static string? TextoDe(JsonElement valor)
        {
            try
            {
                return valor.GetString();
            }
            catch (InvalidOperationException ex)
            {
                DepuracionInterna.Escribir($"texto que no se puede decodificar: {ex.Message}");
                return null;
            }
        }

        // id (como lo da RequestId.ToString: el texto o el número), herramienta y destino de una línea 'tools/call'.
        internal static bool TryLeerLlamada(ReadOnlySpan<byte> linea, out string? id, out string? herramienta, out string? destino)
        {
            LectorLlamada lector = new();
            lector.Anadir(linea);
            LectorLlamada.Llamada llamada = lector.Terminar();
            (id, herramienta, destino) = (llamada.Id, llamada.Herramienta, llamada.Destino);
            return llamada.IsLlamada;
        }
    }
}

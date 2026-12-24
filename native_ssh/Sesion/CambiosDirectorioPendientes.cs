using NativeSsh.Comun;

namespace NativeSsh.Sesion
{
    // ssh_set_cwd en curso por sesión (DestinoSsh.ClaveSesion), en el orden en que empezaron. ssh_set_cwd valida el
    // directorio y lo exporta en dos peticiones del shell y solo al final lo fija en C# (SesionShell.DirectorioTrabajo), que
    // es lo que leen los canales exec al construir su comando: una herramienta que dependa del directorio de trabajo
    // (una ruta relativa, o cualquier comando de ssh_exec) lanzada en el mismo turno que un ssh_set_cwd se resolvía
    // contra el directorio anterior (medido: 20 de 20 lecturas). Quien depende del directorio espera a los cambios
    // que empezaron antes (Pendientes); un ssh_set_cwd espera a los anteriores a él (CambioDirectorio.Anteriores), porque
    // una ruta relativa suya parte del directorio que dejen ellos.
    // Cada cambio termina siempre (Terminar en un finally de ssh_set_cwd), y ssh_set_cwd tiene plazo, así que la espera
    // está acotada.
    // Del último de cada sesión queda su rastro (RastroCambio: cuándo llegó su llamada, cuándo terminó y si se fijó) también
    // después de terminar: por stdio, el transporte retiene lo que depende del directorio hasta que el ssh_set_cwd responde, y
    // lo que llegó mientras estaba en curso tiene que ver si se fijó aunque ya no esté pendiente.
    public sealed class CambiosDirectorioPendientes
    {
        private readonly Lock _candado = new();
        // Por sesión: la tarea que termina cuando terminan todos los cambios en curso, cuántos son y el último que empezó.
        private readonly Dictionary<string, (Task Ultimo, int EnCurso, CambioDirectorio Cambio)> _cambios = new(StringComparer.Ordinal);

        // Por sesión, el rastro del último ssh_set_cwd que empezó (en curso o ya terminado): uno por clave de sesión, sin
        // cadenas (un rastro no apunta a otros).
        private readonly Dictionary<string, RastroCambio> _ultimos = new(StringComparer.Ordinal);

        // Por texto de destino (DestinoSsh.SinBlancosAlrededor, con el que ordena el transporte), el rastro del último ssh_set_cwd que
        // empezó con él, sea cual sea la sesión a la que llevaba. El orden de llegada va por el texto y el rastro iba solo por la
        // sesión: si el destino pasaba a llevar a otra (cambió la configuración de ssh) entre un ssh_set_cwd y lo lanzado detrás, lo
        // de detrás no encontraba en la nueva nada que esperar y corría en ella, en su $HOME (EnOtraSesion).
        private readonly Dictionary<string, RastroCambio> _ultimosPorTexto = new(StringComparer.Ordinal);

        // Registra un ssh_set_cwd que empieza: los que dependan del directorio de esa sesión y lleguen después lo esperan.
        // instante: cuándo llegó su llamada; lectura: la lectura de stdin que trajo el primer byte de su línea
        // (InstantesLlamadas.DeEstaLlamadaConSuLectura).
        // texto: el destino tal como lo pidió su llamada (RastroCambio.Texto).
        public CambioDirectorio Iniciar(string claveSesion, long instante, long lectura, string? texto = null)
        {
            // Por stdio, desde aquí el «¿se fijó?» de este ssh_set_cwd lo dice su rastro: el transporte ya no hace fallar lo que
            // lo esperaba (LlegadasPeticiones.SinFijar), lo hace su herramienta con el texto que corresponda (también el del
            // reset con vaciarCola=true).
            InstantesLlamadas.Llegada?.MarcarCambioRegistrado();
            TaskCompletionSource fin = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_candado)
            {
                (Task ultimo, int enCurso, CambioDirectorio? enCursoAnterior) = _cambios.TryGetValue(claveSesion, out (Task Ultimo, int EnCurso, CambioDirectorio Cambio) cambios) ? cambios : (Task.CompletedTask, 0, null);
                // El del que parte: el último en curso o, si ya terminó, el último si estaba en curso cuando llegó esta llamada
                // (por stdio, el transporte la retuvo hasta que ese respondió).
                RastroCambio? anterior = enCursoAnterior?.Rastro ?? (_ultimos.GetValueOrDefault(claveSesion) is { } previo && previo.IsEnCursoAl(instante, lectura) ? previo : null);
                RastroCambio rastro = new(instante) { Texto = texto, ClaveSesion = claveSesion };
                CambioDirectorio cambio = new(this, claveSesion, fin, ultimo, anterior, rastro) { AnteriorEnOtraSesion = BuscarEnOtraSesion(texto, claveSesion, instante, lectura) };
                if (texto is not null)
                    _ultimosPorTexto.GetAlternateLookup<ReadOnlySpan<char>>()[DestinoSsh.SinBlancosAlrededor(texto)] = rastro;
                _cambios[claveSesion] = (enCurso == 0 ? fin.Task : Task.WhenAll(ultimo, fin.Task), enCurso + 1, cambio);
                _ultimos[claveSesion] = rastro;
                return cambio;
            }
        }

        // Lo mismo, leído al llegar (las pruebas).
        public CambioDirectorio Iniciar(string claveSesion, long instante) => Iniciar(claveSesion, instante, instante);

        // Para las pruebas, que simulan un ssh_set_cwd en curso: llega ahora.
        public CambioDirectorio Iniciar(string claveSesion) => Iniciar(claveSesion, InstantesLlamadas.Siguiente());

        // Lo que hay que esperar antes de usar el directorio de trabajo de esa sesión: los ssh_set_cwd que siguen en curso
        // (una tarea completada si no hay ninguno).
        public Task Pendientes(string claveSesion) => PendientesConUltimo(claveSesion).Espera;

        // Lo mismo, y el rastro del último que empezó, el que decide en qué directorio queda: el último en curso o, si no hay
        // ninguno, el último que terminó (null si la sesión no ha tenido ninguno).
        public (Task Espera, RastroCambio? Ultimo) PendientesConUltimo(string claveSesion)
        {
            lock (_candado)
                return _cambios.TryGetValue(claveSesion, out (Task Ultimo, int EnCurso, CambioDirectorio Cambio) cambios) ? (cambios.Ultimo, cambios.Cambio.Rastro) : (Task.CompletedTask, _ultimos.GetValueOrDefault(claveSesion));
        }

        // El último ssh_set_cwd de ese texto de destino, si seguía en curso cuando llegó la llamada (RastroCambio.IsEnCursoAl) y fue en
        // otra sesión que la de la llamada; null si no. Se fijara allí o no, el directorio que pedía no es el de esta sesión: lo que
        // dependía de él no se envía. Si hubo otro después con ese texto, ya en la sesión de la llamada, el último es ese.
        public RastroCambio? EnOtraSesion(string texto, string claveSesion, long instante, long lectura)
        {
            lock (_candado)
                return BuscarEnOtraSesion(texto, claveSesion, instante, lectura);
        }

        // Con el candado tomado.
        private RastroCambio? BuscarEnOtraSesion(string? texto, string claveSesion, long instante, long lectura) =>
            texto is not null && _ultimosPorTexto.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(DestinoSsh.SinBlancosAlrededor(texto), out RastroCambio? rastro)
                && !string.Equals(rastro.ClaveSesion, claveSesion, StringComparison.Ordinal) && rastro.IsEnCursoAl(instante, lectura) ? rastro : null;

        // Cuántas herramientas esperan ahora a los ssh_set_cwd en curso (HerramientasSsh.EsperarCambiosDirectorioAsync), para
        // que las pruebas sepan, sin esperas fijas, que una llamada ya está esperando.
        private int _esperando;

        internal int Esperando => Volatile.Read(ref _esperando);

        internal void AnotarEspera(int cambio) => _ = Interlocked.Add(ref _esperando, cambio);

        // Cuántas sesiones tienen la cadena de cambios guardada (solo para pruebas: se borra al terminar el último).
        internal int SesionesConCambios
        {
            get
            {
                lock (_candado)
                    return _cambios.Count;
            }
        }

        internal void Terminar(string claveSesion, TaskCompletionSource fin)
        {
            if (!fin.TrySetResult())
                return;

            lock (_candado)
            {
                if (!_cambios.TryGetValue(claveSesion, out (Task Ultimo, int EnCurso, CambioDirectorio Cambio) cambios))
                    return;

                if (cambios.EnCurso <= 1)
                    _ = _cambios.Remove(claveSesion);
                else
                    _cambios[claveSesion] = (cambios.Ultimo, cambios.EnCurso - 1, cambios.Cambio);
            }
        }
    }

    // Un ssh_set_cwd en curso (CambiosDirectorioPendientes.Iniciar). Anteriores: los que empezaron antes en la misma sesión;
    // Anterior, el rastro del último de ellos (el último en curso, o el último ya terminado si seguía en curso cuando llegó
    // esta llamada; null si ninguno), el que deja el directorio del que parte este.
    public sealed class CambioDirectorio(CambiosDirectorioPendientes cambios, string claveSesion, TaskCompletionSource fin, Task anteriores, RastroCambio? anterior, RastroCambio rastro) : IDisposable
    {
        public Task Anteriores { get; } = anteriores;

        public RastroCambio? Anterior { get; } = anterior;

        // El ssh_set_cwd anterior del mismo texto de destino, si estaba en curso cuando llegó este y fue en otra sesión
        // (CambiosDirectorioPendientes.EnOtraSesion): una ruta relativa de este no puede partir del directorio que pedía aquel.
        public RastroCambio? AnteriorEnOtraSesion { get; init; }

        public RastroCambio Rastro { get; } = rastro;

        // ssh_set_cwd respondió sin error: el directorio quedó fijado. Se marca antes de terminar (Dispose), así que quien
        // esperó a este cambio lo ve; sin la marca (falló, se canceló, lo cortó ssh_reset_shell), lo que dependía de él no se
        // envía (HerramientasSsh.EsperarCambiosDirectorioAsync).
        public bool IsFijado => Rastro.IsFijado;

        public void MarcarFijado() => Rastro.MarcarFijado();

        // El cliente canceló la llamada de este ssh_set_cwd (sin respuesta del SDK): lo que lo esperaba lo dice así.
        public void MarcarCanceladoPorElCliente() => Rastro.MarcarCanceladoPorElCliente();

        // ssh_reset_shell con vaciarCola=true paró una orden de este ssh_set_cwd (Peticion.IsParadaPorVaciarCola): lo que lo
        // esperaba da esa causa, la de este cambio. Antes salía de otra lectura (SesionShell.VaciadaEn: algún reset posterior a
        // la llamada que esperaba), y la daba también si este ssh_set_cwd había fallado por su cuenta antes de ese reset.
        public void MarcarParadoPorElReset() => Rastro.MarcarParadoPorElReset();

        // La sesión de la llamada dejó de ser la del destino antes de fijarlo (la cortó o cerró ssh_disconnect, o el destino lleva
        // ahora a otra conexión): lo que lo esperaba da esa causa, no que empezaría en el directorio anterior.
        public void MarcarSinSesion() => Rastro.MarcarSinSesion();

        // El fin se anota antes de despertar a quien espera: lo que llegue después ya no depende de este cambio.
        public void Dispose()
        {
            Rastro.MarcarFin();
            cambios.Terminar(claveSesion, fin);
        }
    }

    // Lo que queda de un ssh_set_cwd para quien llegó mientras estaba en curso (InstantesLlamadas): cuándo llegó su llamada,
    // cuándo terminó (0 mientras sigue) y si fijó el directorio.
    public sealed class RastroCambio(long llegada)
    {
        private long _fin;
        private volatile bool _isFijado;
        private volatile bool _isCanceladoPorElCliente;
        private volatile bool _isParadoPorElReset;
        private volatile bool _isSinSesion;

        public long Llegada { get; } = llegada;

        // El texto de destino de su llamada (null en las pruebas que lo simulan): lo que lo esperaba solo deja de depender de él
        // tras un ssh_disconnect de ese mismo texto (ILlegadaLlamada.IsCortadoDesde).
        public string? Texto { get; init; }

        // La sesión a la que llevaba su destino (DestinoSsh.ClaveSesion).
        public string? ClaveSesion { get; init; }

        // Cuándo terminó (InstantesLlamadas.Siguiente; 0 mientras sigue): para la traza.
        public long Fin => Interlocked.Read(ref _fin);

        public bool IsFijado => _isFijado;

        internal void MarcarFijado() => _isFijado = true;

        // Se marca antes del fin (MarcarFin, en Dispose), así que quien vio el fin lo ve.
        public bool IsCanceladoPorElCliente => _isCanceladoPorElCliente;

        internal void MarcarCanceladoPorElCliente() => _isCanceladoPorElCliente = true;

        // Como la cancelación del cliente: se marca antes del fin, así que quien vio el fin lo ve.
        public bool IsParadoPorElReset => _isParadoPorElReset;

        internal void MarcarParadoPorElReset() => _isParadoPorElReset = true;

        // Como la cancelación del cliente: se marca antes del fin, así que quien vio el fin lo ve.
        public bool IsSinSesion => _isSinSesion;

        internal void MarcarSinSesion() => _isSinSesion = true;

        internal void MarcarFin() => _ = Interlocked.CompareExchange(ref _fin, InstantesLlamadas.Siguiente(), 0);

        // ¿Seguía en curso cuando llegó la llamada del instante 'instante', cuya línea empezó a leerse en 'lectura'? Llegó
        // antes que ella (por el orden de llegada) y no había terminado cuando empezó a llegar su línea: la misma regla que el
        // filtro del transporte (LlegadasPeticiones.CambiosEnCurso). Lo que empieza a llegar cuando ya terminó (su respuesta,
        // con su error, ya salió) no depende de él. Antes miraba el fin contra el instante de la anotación, y un ssh_set_cwd que
        // fallaba entre la lectura de la línea de detrás y su anotación (un mensaje de varios MiB) no contaba.
        public bool IsEnCursoAl(long instante, long lectura)
        {
            long terminado = Interlocked.Read(ref _fin);
            return Llegada < instante && (terminado == 0 || terminado > lectura);
        }
    }
}

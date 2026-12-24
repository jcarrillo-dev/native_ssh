namespace NativeSsh.Sesion
{
    // El orden en que llegan las llamadas, para lo que depende de qué pasó antes que ellas: un ssh_set_cwd que no se fijó
    // (lo que llegó mientras estaba en curso no corre) y un ssh_reset_shell con vaciarCola=true (lo que llegó antes que él no
    // llega al shell). Un número que solo crece, común al transporte y a las herramientas.
    // - Por stdio, el de la lectura de su línea (LlegadasPeticiones, que lo fija aquí antes de pasar la llamada a la
    //   herramienta). El transporte retiene lo que depende del directorio hasta que responde el ssh_set_cwd que llegó antes, y
    //   un ssh_set_cwd hasta que responde lo que llegó antes que él: cuando entran en la herramienta, ese cambio ya terminó o
    //   el reset ya pasó, así que el momento de la entrada llegaba tarde (lo que dependía de un ssh_set_cwd fallido corría en
    //   el directorio anterior, y lo retenido corría en el shell nuevo tras el reset: medido con el binario).
    // - Sin él (HTTP, que no tiene orden de llegada, o una llamada sin llegada propia), el de su entrada en la herramienta, que
    //   fija una vez el último filtro de las llamadas, antes de que la herramienta resuelva el destino (FiltroInstanteDeEntrada):
    //   el mismo para todas. Antes cada herramienta lo tomaba en un sitio distinto (ssh_reset_shell al empezar; ssh_disconnect y
    //   las demás después de resolver el destino, que con un alias es 'ssh -G' y puede tardar), y una llamada que empezó después
    //   podía recibir un instante anterior (medido por HTTP con el binario). Sin ninguno de los dos (una llamada que no pasa por
    //   los filtros: las pruebas), uno nuevo.
    // Solo lo leen las entradas de una llamada (GestorSesiones.Entrar y Atar, ssh_reset_shell), que lo copian en ella, y
    // CambiosDirectorioPendientes.Iniciar, que marca la llegada: el AsyncLocal pasa también a las tareas que lance la llamada
    // (el bucle de comandos de la sesión que cree), que no lo leen.
    public static class InstantesLlamadas
    {
        private static readonly AsyncLocal<ILlegadaLlamada?> LlegadaLocal = new();

        // El instante de la entrada en la herramienta de la llamada en curso, sin llegada (0: ninguno).
        private static readonly AsyncLocal<long> EntradaLocal = new();
        private static long s_ultimo;

        public static long Siguiente() => Interlocked.Increment(ref s_ultimo);

        // El instante de la llamada en curso: el de su llegada por el transporte o, sin él, el de su entrada en la herramienta (o,
        // sin ninguno, uno nuevo).
        public static long DeEstaLlamada() => LlegadaLocal.Value?.Secuencia ?? DeLaEntrada();

        private static long DeLaEntrada() => EntradaLocal.Value is > 0 and long entrada ? entrada : Siguiente();

        // El instante de la llamada en curso y el de la lectura de stdin que trajo el primer byte de su línea (por stdio; sin
        // llegada, los dos el mismo, nuevo): lo que depende de un ssh_set_cwd ordena por el primero y mira con el segundo si ese
        // ssh_set_cwd seguía en curso (RastroCambio.IsEnCursoAl), la misma regla que el filtro del transporte
        // (LlegadasPeticiones.CambiosEnCurso).
        public static (long Instante, long Lectura) DeEstaLlamadaConSuLectura()
        {
            if (LlegadaLocal.Value is { } llegada)
                return (llegada.Secuencia, llegada.InstanteLectura);

            long instante = DeLaEntrada();
            return (instante, instante);
        }

        // La llegada por stdio de la llamada en curso (null por HTTP, o en una llamada sin llegada propia).
        internal static ILlegadaLlamada? Llegada => LlegadaLocal.Value;

        // Lo fija el filtro del transporte en su propio flujo asíncrono, antes de llamar a la herramienta (un método async
        // restaura su contexto al volver: no sale de esa llamada).
        internal static void FijarLlegada(ILlegadaLlamada llegada) => LlegadaLocal.Value = llegada;

        // La llamada entra en su herramienta (FiltroInstanteDeEntrada, en su propio flujo asíncrono): sin llegada por el transporte,
        // su instante es este, una vez. Con llegada no cambia nada: manda la llegada.
        internal static void FijarEntrada()
        {
            if (LlegadaLocal.Value is null && EntradaLocal.Value == 0)
                EntradaLocal.Value = Siguiente();
        }
    }

    // La llegada por stdio de una llamada (LlegadasPeticiones), tal como la ve su herramienta.
    internal interface ILlegadaLlamada
    {
        // Su instante: el de la anotación de su línea, en el orden en que llegan.
        long Secuencia { get; }

        // El de la lectura de stdin que trajo el primer byte de su línea, anterior a Secuencia (InstantesLlamadas.
        // DeEstaLlamadaConSuLectura).
        long InstanteLectura { get; }

        // ssh_set_cwd: su cambio quedó registrado (CambiosDirectorioPendientes.Iniciar). Desde ahí, si no se fija, lo que
        // dependía de él lo sabe por su rastro (HerramientasSsh.EsperarCambiosDirectorioAsync), no por el transporte.
        // ssh_disconnect: sus sesiones salieron del gestor (GestorSesiones.DesconectarConLimpiezaAsync); lo que lo esperaba
        // sigue aunque su llamada no termine bien (LlegadasPeticiones.CambioNoCompletado).
        void MarcarCambioRegistrado();

        // ¿Cortó un ssh_disconnect de su mismo texto de destino que llegó después de 'desde' (la llegada de un ssh_set_cwd) y
        // antes que esta llamada? Entonces el directorio de esta llamada es el $HOME de la conexión nueva, haga lo que haga ese
        // ssh_set_cwd: que no se fijara no la hace correr en el directorio anterior (HerramientasSsh.EsperarCambiosDirectorioAsync).
        // texto: el del destino de ese ssh_set_cwd; con otro texto (otro alias de la misma sesión) no cuenta.
        bool IsCortadoDesde(long desde, string? texto) => false;

        // Cuándo puede entrar en la cola del shell una orden de esta llamada (GestorSesiones): null, ya; si no, una tarea que
        // termina cuando las llamadas ordenadas que llegaron antes con su mismo texto de destino han dejado en la cola su
        // último paso (o han terminado sin dejarlo), o que falla con TimeoutException y el aviso para la petición si una no lo
        // hace a tiempo. Quien la recibe llama después a PasoEnLaCola con isAplazada=true, una sola vez.
        Task? TurnoEnLaCola();

        // Una orden de esta llamada ya entró en la cola, o se descartó sin entrar: isUltimoPaso, la última de la llamada
        // (desde aquí lo que llegó detrás puede entrar); isAplazada, esperó su turno (TurnoEnLaCola no fue null).
        void PasoEnLaCola(bool isUltimoPaso, bool isAplazada);

        // Una petición suya (en la cola, en marcha, esperando su turno o una transferencia) hasta que termine: mientras tenga
        // alguna, la llamada espera, y el tope de quien espera su turno detrás de ella no corre.
        void AnotarPeticion(Peticion peticion);
    }
}

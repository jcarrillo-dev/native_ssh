namespace NativeSsh.Buffers
{
    // Lo de una llamada a una herramienta para el tapado de los secretos de ssh_input (TapadoSecretos): las sesiones que toca
    // (sus secretos se tapan en toda su respuesta, también en los errores). Lo crea el filtro de las llamadas (FiltroTapado) en
    // el flujo asíncrono de cada una (DeLaLlamada); fuera de una llamada (las pruebas que usan las herramientas directamente) no
    // hay y nada se anota. Mientras la llamada no responde, cuenta como en curso en las sesiones que anota
    // (SecretosSesion.EntrarLlamada): su cierre la espera antes de liberar los secretos con que se tapa su respuesta.
    public sealed class ContextoTapado
    {
        private static readonly AsyncLocal<ContextoTapado?> ActualLocal = new();

        private readonly Lock _candado = new();
        private readonly List<SecretosSesion> _sesiones = [];
        // Las sesiones en que esta llamada cuenta como en curso, hasta que responde (Terminar).
        private readonly List<SecretosSesion> _enCurso = [];
        private readonly bool _isLlamada;
        private bool _isTerminada;

        // Sin contar como llamada en curso: el de la cola (DeLaCola) y el de las pruebas que tapan un texto directamente.
        public ContextoTapado()
        {
        }

        private ContextoTapado(bool isLlamada) => _isLlamada = isLlamada;

        public static ContextoTapado? Actual
        {
            get => ActualLocal.Value;
            set => ActualLocal.Value = value;
        }

        // El de una llamada a una herramienta (FiltroTapado): cuenta como en curso en las sesiones que anota hasta Terminar.
        public static ContextoTapado DeLaLlamada() => new(isLlamada: true);

        // Para lo que la cola del shell compone de una petición (Peticion.TapadoDeLaCola): la cola corre fuera de toda llamada
        // (SesionShell, ExecutionContext.SuppressFlow), y sin contexto lo que cita del servidor (Citar, DirectorioVisible) no se
        // taparía antes de recortarlo o de quitarle las «». Lleva la sesión de la petición, no una copia de sus secretos: tapa
        // también los que lleguen con ssh_input mientras la petición espera en la cola.
        internal static ContextoTapado DeLaCola(SecretosSesion sesion)
        {
            ContextoTapado cola = new(isLlamada: false);
            cola._sesiones.Add(sesion);
            return cola;
        }

        // La llamada en curso toca esta sesión (GestorSesiones, al darle una sesión o una petición). Una que ya se cerró
        // (ssh_disconnect) no se anota: lo que guardaban sus peticiones se tapó con sus secretos al cerrarla (Peticion.Sellar), y lo
        // que se cita de una que quedó sin sellar lo tapa su sesión al citarlo, como la marca (Peticion.SesionParaCitar). Si
        // se anotara, la frontera, que ya no puede buscar en ella, taparía entero cada bloque (también el de control) de
        // ssh_output, ssh_cancel y ssh_status de sus peticiones durante los 30 min que se conservan. Si se cierra después de
        // anotarla, el cierre espera a que la llamada responda (con su tope); si no responde en él, su respuesta sale entera como
        // la marca (TapadoSecretos.ATexto).
        public static void Anotar(SecretosSesion? sesion)
        {
            if (sesion is not null && !sesion.IsLiberado && Actual is { } actual)
                actual.AnotarSesion(sesion);
        }

        private void AnotarSesion(SecretosSesion sesion)
        {
            lock (_candado)
            {
                if (_sesiones.Contains(sesion))
                    return;

                _sesiones.Add(sesion);
                // Lo que la llamada lanzó y sigue después de que respondiera (hereda este contexto) no la hace contar otra vez:
                // nadie la bajaría y el cierre de la sesión esperaría su tope entero.
                if (!_isLlamada || _isTerminada)
                    return;

                sesion.EntrarLlamada();
                _enCurso.Add(sesion);
            }
        }

        // La llamada respondió, con su respuesta ya tapada (FiltroTapado): deja de contar como en curso en sus sesiones.
        public void Terminar()
        {
            SecretosSesion[] enCurso;
            lock (_candado)
            {
                _isTerminada = true;
                enCurso = [.. _enCurso];
                _enCurso.Clear();
            }

            foreach (SecretosSesion sesion in enCurso)
                sesion.SalirLlamada();
        }

        internal SecretosSesion[] Sesiones()
        {
            lock (_candado)
                return [.. _sesiones];
        }
    }
}

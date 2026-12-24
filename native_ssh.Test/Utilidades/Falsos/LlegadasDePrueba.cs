using NativeSsh.Sesion;

namespace NativeSsh.Test.Utilidades.Falsos
{
    // Una llegada de prueba (ILlegadaLlamada) sin nada delante: anota en orden cada paso que la herramienta deja en la cola
    // (isUltimoPaso) y cuántas peticiones le abre (también las transferencias).
    internal sealed class LlegadaQueAnota : ILlegadaLlamada
    {
        private readonly List<bool> _pasos = [];
        private int _peticiones;

        public long Secuencia { get; } = InstantesLlamadas.Siguiente();

        // Sin línea que leer: la lectura, la de su instante.
        public long InstanteLectura => Secuencia;

        public bool[] Pasos
        {
            get
            {
                lock (_pasos)
                    return [.. _pasos];
            }
        }

        public int Peticiones => Volatile.Read(ref _peticiones);

        public void MarcarCambioRegistrado()
        {
        }

        public Task? TurnoEnLaCola() => null;

        public void PasoEnLaCola(bool isUltimoPaso, bool isAplazada)
        {
            lock (_pasos)
                _pasos.Add(isUltimoPaso);
        }

        public void AnotarPeticion(Peticion peticion) => _ = Interlocked.Increment(ref _peticiones);
    }

    // Una llegada de prueba con el turno en la mano de la prueba: su orden espera hasta que la prueba lo cumpla (o lo agote
    // con una TimeoutException, como el tope). Cuenta las veces que se le avisa de un paso que esperó su turno.
    internal sealed class LlegadaConTurno : ILlegadaLlamada
    {
        private int _pasosAplazados;

        public TaskCompletionSource Turno { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Secuencia { get; } = InstantesLlamadas.Siguiente();

        public long InstanteLectura => Secuencia;

        public int PasosAplazados => Volatile.Read(ref _pasosAplazados);

        public void MarcarCambioRegistrado()
        {
        }

        public Task? TurnoEnLaCola() => Turno.Task;

        public void PasoEnLaCola(bool isUltimoPaso, bool isAplazada)
        {
            if (isAplazada)
                _ = Interlocked.Increment(ref _pasosAplazados);
        }

        public void AnotarPeticion(Peticion peticion)
        {
        }
    }
}

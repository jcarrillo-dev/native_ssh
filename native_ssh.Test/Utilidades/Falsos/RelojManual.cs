namespace NativeSsh.Test.Utilidades.Falsos
{
    // Reloj con temporizadores para las pruebas de plazos: el tiempo solo avanza con Avanzar, y cada temporizador vence (su
    // acción corre en el hilo de quien avanza, fuera del candado) cuando el reloj llega a su plazo, sin hilos ni esperas reales.
    // Un CancellationTokenSource creado con él (new(plazo, reloj)) se cancela así. Anota el plazo de cada temporizador que se
    // programa (Plazos), para que una prueba vea qué tope usa una espera con su valor y no con la constante. Solo temporizadores
    // de una vez (el periodo infinito, como los de CancellationTokenSource y Task.Delay).
    public sealed class RelojManual : TimeProvider
    {
        private static readonly DateTimeOffset Origen = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        private readonly Lock _candado = new();
        private readonly List<Temporizador> _temporizadores = [];
        private readonly List<TimeSpan> _plazos = [];

        // En ticks de TimeSpan, bajo _candado.
        private long _ahora = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_candado)
                return _ahora;
        }

        public override DateTimeOffset GetUtcNow() => Origen + TimeSpan.FromTicks(GetTimestamp());

        // Los plazos programados hasta ahora, en orden.
        public TimeSpan[] Plazos
        {
            get
            {
                lock (_candado)
                    return [.. _plazos];
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Temporizador temporizador = new(this, callback, state);
            lock (_candado)
                _temporizadores.Add(temporizador);
            _ = temporizador.Change(dueTime, period);
            return temporizador;
        }

        // Avanza el reloj y dispara, en orden de plazo, los temporizadores que vencen.
        public void Avanzar(TimeSpan intervalo)
        {
            List<Temporizador> vencidos = [];
            lock (_candado)
            {
                _ahora += intervalo.Ticks;
                foreach (Temporizador temporizador in _temporizadores)
                    if (temporizador.Vence is long vence && vence <= _ahora)
                        vencidos.Add(temporizador);
                vencidos.Sort(static (a, b) => a.Vence!.Value.CompareTo(b.Vence!.Value));
                foreach (Temporizador vencido in vencidos)
                    vencido.Vence = null;
            }

            foreach (Temporizador vencido in vencidos)
                vencido.Disparar();
        }

        private sealed class Temporizador(RelojManual reloj, TimerCallback accion, object? estado) : ITimer
        {
            // Bajo el candado del reloj: cuándo vence (en ticks del reloj), o null si no está programado.
            public long? Vence { get; set; }

            public void Disparar() => accion(estado);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan)
                    throw new NotSupportedException("RelojManual solo tiene temporizadores de una vez.");

                bool isYa;
                lock (reloj._candado)
                {
                    if (!reloj._temporizadores.Contains(this))
                        return false;

                    if (dueTime == Timeout.InfiniteTimeSpan)
                    {
                        Vence = null;
                        return true;
                    }

                    reloj._plazos.Add(dueTime);
                    isYa = dueTime <= TimeSpan.Zero;
                    Vence = isYa ? null : reloj._ahora + dueTime.Ticks;
                }

                if (isYa)
                    Disparar();
                return true;
            }

            public void Dispose()
            {
                lock (reloj._candado)
                {
                    _ = reloj._temporizadores.Remove(this);
                    Vence = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}

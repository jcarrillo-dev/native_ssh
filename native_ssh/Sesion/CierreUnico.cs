namespace NativeSsh.Sesion
{
    // Un cierre que se hace una sola vez aunque lo pidan varios a la vez (el canal sftp de una transferencia: la cancelación,
    // con token.Register, y el final de SesionShell.UsarSftpAsync). Todos reciben la misma tarea, que termina cuando el
    // cierre ha terminado (con su fallo, si lo tuvo): quien la espera no sigue mientras el canal aún se está cerrando. El
    // cierre corre en un hilo propio (cerrar un canal espera la confirmación del servidor). Sin
    // esto, el segundo cierre volvía en seguida (SftpClient.Dispose libera el cliente una sola vez y la segunda llamada no
    // espera a que termine la primera) y soltaba la plaza sin esperar al trabajo.
    public sealed class CierreUnico(Action cerrar)
    {
        private Task? _cierre;

        public Task CerrarAsync()
        {
            Task? actual = Volatile.Read(ref _cierre);
            if (actual is not null)
                return actual;

            TaskCompletionSource inicio = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task nuevo = inicio.Task.ContinueWith(_ => cerrar(), CancellationToken.None, TaskContinuationOptions.LongRunning, TaskScheduler.Default);
            Task ganador = Interlocked.CompareExchange(ref _cierre, nuevo, null) ?? nuevo;
            if (ReferenceEquals(ganador, nuevo))
                _ = inicio.TrySetResult();
            return ganador;
        }
    }
}

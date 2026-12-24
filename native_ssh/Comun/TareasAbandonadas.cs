using NativeSsh.Configuracion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Comun
{
    // Las tareas que quien las lanzó deja de esperar (un WaitAsync que vence o se cancela) y que pueden fallar después, cuando ya
    // nadie las mira.
    internal static class TareasAbandonadas
    {
        // Solo para las pruebas (interno, nulo en producción y sin nada que lo active): cada fallo de una tarea abandonada que
        // se observa, con lo que la abandonó y la excepción, para que una prueba vea por su instancia que el fallo tuvo quien lo
        // observara sin depender del recolector (TaskScheduler.UnobservedTaskException solo salta al recoger la tarea).
        internal static event Action<string, Exception>? OnFalloObservadoPruebaEvent;

        internal static void AvisarPrueba(string que, Exception ex) => OnFalloObservadoPruebaEvent?.Invoke(que, ex);

        // Solo para las pruebas (interno, nulo en producción y sin nada que lo active): cada tarea que se deja de esperar y se
        // pasa a Observar, con lo que la abandonó, para que una prueba vea que quedó observada aunque no llegue a fallar (una
        // lectura abandonada que termina bien no avisa por OnFalloObservadoPruebaEvent).
        internal static event Action<string, Task>? OnObservadaPruebaEvent;

        // Donde se registra el fallo de una tarea abandonada cuyo dueño no tiene logger propio (la resolución de nombres de las
        // entradas de solo lectura, las lecturas de los programas de permisos): Program lo fija al arrancar; sin él, solo la traza
        // interna.
        internal static ILogger? Registro { get; set; }

        // La tarea que se deja de esperar: si falla después, su fallo se observa (se lee su excepción) y va al log de Debug con solo
        // sus tipos (EventId 17), nunca su mensaje, que puede llevar texto del servidor. Sin bloquear a quien la dejó. Antes ese
        // fallo quedaba como una excepción de tarea sin observar, sin rastro en ningún log. 'que': qué tarea es (para el log);
        // 'logger': el de su dueño, o null si no tiene, y entonces el de reserva (Registro).
        internal static void Observar(Task tarea, string que, ILogger? logger)
        {
            OnObservadaPruebaEvent?.Invoke(que, tarea);
            _ = tarea.ContinueWith(static (terminada, estado) =>
            {
                (string que, ILogger? logger) = ((string, ILogger?))estado!;
                AggregateException fallo = terminada.Exception!;
                Exception causa = fallo.InnerExceptions.Count == 1 ? fallo.InnerExceptions[0] : fallo;
                DepuracionInterna.Escribir($"{que}: la tarea que se dejó de esperar falló después: {causa.GetType().Name}: {causa.Message}");
                (logger ?? Registro)?.TareaAbandonadaFallida(que, new SesionShell.TiposExcepcion(causa));
                AvisarPrueba(que, fallo);
            }, (que, logger), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}

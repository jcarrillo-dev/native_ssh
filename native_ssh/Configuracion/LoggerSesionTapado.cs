using NativeSsh.Buffers;
using NativeSsh.Sesion;
using NativeSsh.Transporte;

namespace NativeSsh.Configuracion
{
    // El log de una sesión (SesionShell y lo que registra en su nombre, GestorSesiones.RegistroDe): lo que escribe una tarea
    // suya después de que su cierre liberó los secretos (la limpieza de guardarSalida que pasa del tope del cierre del proceso,
    // un canal exec abandonado que solo termina cuando el servidor contesta) ya no lo puede tapar el proveedor de logs, que solo
    // conoce los de las sesiones abiertas (SecretosVivos): la excepción de una línea así (los argumentos de los mensajes son de
    // native_ssh: el destino, recuentos; el texto del servidor que cita alguno, como el motivo de PathLoginDescartado, llega
    // ya tapado y acotado) sale como su tipo y la marca. Antes salía tal cual, y un DISCONNECT que repetía el secreto lo dejaba
    // en claro en stderr, también con el nivel por defecto. Con la sesión abierta, si la línea lleva uno de sus secretos se
    // tapa aquí, con los suyos y los de las demás abiertas en una sola búsqueda sobre el texto original
    // (FiltroTapado.TaparTexto), sin que esta ni ninguna otra se libere a mitad (SecretosVivos.ConLasAbiertas): una liberada
    // antes, con su tipo y la marca. Si no lleva ninguno, pasa tal cual, con su excepción, y la tapa el proveedor con todos,
    // como cualquier otra línea; salvo si alguna excepción de su cadena compone su texto al leerlo (ITextoLibreServidor, el
    // texto libre del servidor tapado con las sesiones abiertas de ese momento): esa línea se compone aquí una vez, se tapa con
    // los de esta sesión y los de las demás abiertas, en la misma búsqueda, y pasa como texto, sin la excepción. Antes pasaba
    // viva, el proveedor y la consola la volvían a componer, y si la sesión se liberaba entre medias el texto del servidor
    // salía en claro: se decidía sobre un Message ya tapado, que no lleva el secreto. Y se tapaba solo con los de esta sesión:
    // lo de otra abierta que llevara en claro (una excepción que no lo compone al leerse, alrededor de una que sí) salía en
    // claro si la otra se liberaba antes de que el proveedor lo buscara.
    // Por qué así y no conservando los secretos hasta que acaben esas tareas: un canal abandonado no tiene un final acotado (el
    // de un servidor congelado termina cuando vuelve), y tras ssh_disconnect no queda ninguna copia del secreto en memoria.
    // Frente a quién no protege: lo que registra otro log sin pasar por la sesión. El SDK de MCP registra el error de una
    // llamada: si la llamada tocó una sesión con secretos, sin la excepción de dentro y, si no es de native_ssh, como un texto
    // tapado al responder (FiltroTapado).
    internal sealed class LoggerSesionTapado(ILogger interno, SecretosSesion secretos) : ILogger
    {
        // Lo más hondo que se recorre la cadena de una excepción buscando texto que se compone al leerse: una cadena más honda
        // se trata como si lo llevara (ante la duda, como texto tapado).
        private const int MaxProfundidad = 64;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => interno.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => interno.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is null || !secretos.HasRegistrado || !interno.IsEnabled(logLevel))
            {
                interno.Log(logLevel, eventId, state, exception, formatter);
                return;
            }

            string mensaje = formatter(state, exception) ?? string.Empty;
            // Se decide, se compone y se tapa sin que esta sesión ni ninguna otra abierta se libere a mitad
            // (SecretosVivos.ConLasAbiertas); se escribe después, fuera.
            string? linea = SecretosVivos.ConLasAbiertas((this, mensaje, exception), static (vivos, l) => l.Item1.Linea(l.mensaje, l.exception, vivos));
            if (linea is null)
                interno.Log(logLevel, eventId, state, exception, formatter);
            else
                interno.Log(logLevel, eventId, linea, null, static (texto, _) => texto);
        }

        // La línea compuesta y tapada, o null si pasa tal cual, con su excepción, a lo de debajo.
        private string? Linea(string mensaje, Exception exception, SecretosSesion[] vivos)
        {
            if (secretos.IsLiberado)
                return $"{mensaje}{Environment.NewLine}{exception.GetType().FullName}: {TapadoSecretos.Marca}";

            // Las dos búsquedas ven el secreto a través de un control o de una secuencia de escape (isAntesDeTransformar), como
            // el proveedor: la línea se escapa después, y si la sesión se libera antes de que el proveedor la tape, un secreto
            // partido que aquí no se reconoció saldría escapado con sus dos trozos.
            string texto = $"{mensaje}{Environment.NewLine}{exception}";
            _ = FiltroTapado.TaparTexto(texto, [secretos], out int suyos, isAntesDeTransformar: true);
            if (suyos == 0 && !IsRecomponible(exception))
                return null;

            SecretosSesion[] con = Array.IndexOf(vivos, secretos) >= 0 ? vivos : [.. vivos, secretos];
            return FiltroTapado.TaparTexto(texto, con, out _, isAntesDeTransformar: true);
        }

        // Si alguna excepción de la cadena (las de dentro y las de una AggregateException) compone su texto al leerlo.
        internal static bool IsRecomponible(Exception exception)
        {
            Stack<(Exception Excepcion, int Profundidad)> pendientes = new();
            pendientes.Push((exception, 0));
            while (pendientes.TryPop(out (Exception Excepcion, int Profundidad) actual))
            {
                if (actual.Excepcion is ITextoLibreServidor || actual.Profundidad >= MaxProfundidad)
                    return true;

                if (actual.Excepcion is AggregateException agregada)
                    foreach (Exception dentro in agregada.InnerExceptions)
                        pendientes.Push((dentro, actual.Profundidad + 1));
                else if (actual.Excepcion.InnerException is { } dentro)
                    pendientes.Push((dentro, actual.Profundidad + 1));
            }

            return false;
        }
    }
}

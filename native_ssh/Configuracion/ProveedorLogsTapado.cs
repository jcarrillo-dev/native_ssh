using NativeSsh.Buffers;
using NativeSsh.Transporte;

namespace NativeSsh.Configuracion
{
    // El único proveedor de logs (envuelve al de consola, Arranque.ConfigurarLogs). En cada línea, antes de escribirla, tapa los
    // secretos de ssh_input de las sesiones abiertas (SecretosVivos), con la marca de las respuestas, y después escapa los
    // caracteres de control salvo el salto de línea y el tabulador (EscapeControles.EscaparLineaDeLog, el escape del texto del
    // servidor en los errores): un retorno de carro, una secuencia ANSI o un separador de Unicode que traiga el texto del
    // servidor o una excepción no rehace la línea en un terminal ni imita otra. El salto no hace falta escaparlo: el formateador
    // de la consola sangra las líneas siguientes, pero solo tras el salto del sistema (su Environment.NewLine; aquí,
    // SaltoDelSistema, en un fichero por sistema), así que cada salto sale como ese: en Windows, un '\n' suelto pasa a '\r\n'.
    // Así ningún log lleva un secreto ni un control, venga de donde venga: el SDK de MCP registra
    // el error de una herramienta con su excepción entera (la que tapó FiltroTapado ya no lleva dentro la original, que salía
    // en claro en la «--->» de dentro; otras pueden llevar una con texto del servidor); Kestrel, ASP.NET Core y lo que llegue
    // después pasan por aquí igual. La línea se compone con su excepción y se escribe ya tapada y escapada como un texto, con la
    // excepción dentro; una sin excepción, si no hay nada que tapar ni que escapar, pasa tal cual. La que lleva una excepción
    // nunca pasa con ella viva: el texto de una que lo compone al leerse (ITextoLibreServidor, el texto libre del servidor
    // tapado con las sesiones abiertas de ese momento) ya sale tapado al componer la línea, y la consola lo volvería a componer
    // después, fuera de ConLasAbiertas: si una sesión cuyo secreto llevaba se liberaba entre medias, salía en claro (antes, sin
    // nada que tapar ni que escapar, pasaba viva). Se tapa antes de escapar: escapado, un secreto con un control o una comilla ya
    // no es ninguna de sus formas. Por lo mismo, el texto del servidor que native_ssh escapa, sanea, limpia o corta antes de que
    // llegue aquí ya viene tapado con los secretos de todas las sesiones abiertas (FiltroTapado.TaparCon y sus hermanos,
    // TapadoSecretos.CorteDelTexto): transformado, este proveedor ya no lo reconocería; aquí se tapa otra vez, por si acaso. Los
    // ámbitos (BeginScope) pasan tal cual: la consola de native_ssh no los escribe (IncludeScopes está apagado).
    internal sealed partial class ProveedorLogsTapado(ILoggerProvider interno) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new LoggerTapado(interno.CreateLogger(categoryName));

        public void Dispose() => interno.Dispose();

        private sealed class LoggerTapado(ILogger interno) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => interno.BeginScope(state);

            public bool IsEnabled(LogLevel logLevel) => interno.IsEnabled(logLevel);

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!interno.IsEnabled(logLevel))
                    return;

                // Un mensaje nulo sin excepción no se escribe (lo decide la consola, que lo recibe tal cual).
                string mensaje = formatter(state, exception) ?? string.Empty;
                // Compuesta y tapada sin que ninguna sesión abierta se libere a mitad (SecretosVivos.ConLasAbiertas); se escribe
                // después, fuera.
                string? escapada = SecretosVivos.ConLasAbiertas((mensaje, exception), static (vivos, linea) => Escapada(linea.mensaje, linea.exception, vivos));
                if (escapada is null)
                    interno.Log(logLevel, eventId, state, exception, formatter);
                else
                    interno.Log(logLevel, eventId, escapada, null, static (linea, _) => linea);
            }

            // La línea tapada con los secretos de 'vivos' y escapada, o null si sale tal cual (solo una sin excepción).
            private static string? Escapada(string mensaje, Exception? exception, SecretosSesion[] vivos)
            {
                string texto = exception is null ? mensaje : $"{mensaje}{Environment.NewLine}{exception}";
                int tapados = 0;
                string tapado = vivos.Length == 0 ? texto : FiltroTapado.TaparTexto(texto, vivos, out tapados, isAntesDeTransformar: true);
                string escapado = EscapeControles.EscaparLineaDeLog(tapados == 0 ? texto : tapado, SaltoDelSistema);
                return exception is null && ReferenceEquals(escapado, texto) ? null : escapado;
            }
        }
    }
}

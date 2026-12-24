using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using NativeSsh.Buffers;
using NativeSsh.Configuracion;

namespace NativeSsh.Test.Configuracion
{
    // El log de una sesión (LoggerSesionTapado) tapa la línea con los secretos de la sesión antes de pasarla al proveedor, que la
    // escapa: si la sesión se libera entre los dos (un ssh_disconnect a la vez), el proveedor ya no la conoce. Un secreto partido
    // por un control o por una secuencia de escape tiene que reconocerse ya en ese primer tapado, viéndolo a través; si no, la
    // línea pasaba viva con su excepción (o tapada sin verlo) y el proveedor, sin la sesión, la escribía escapada con sus dos
    // trozos. Aquí la sesión se libera justo entre los dos tapados, con un registro intermedio.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class LogPartidoAlLiberarseTests
    {
        private sealed class Captura : ILoggerProvider
        {
            public List<string> Lineas { get; } = [];

            public ILogger CreateLogger(string categoryName) => new Registro(Lineas);

            public void Dispose()
            {
            }

            private sealed class Registro(List<string> lineas) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lock (lineas)
                        lineas.Add(formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception));
                }
            }
        }

        // Libera la sesión y pasa la línea, tal cual, al de debajo: el ssh_disconnect que cae entre el log de la sesión y el proveedor.
        private sealed class LiberarAntes(ILogger interno, SecretosSesion sesion) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => interno.BeginScope(state);

            public bool IsEnabled(LogLevel logLevel) => interno.IsEnabled(logLevel);

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                sesion.Liberar();
                interno.Log(logLevel, eventId, state, exception, formatter);
            }
        }

        private static string Partidor(string nombre) => nombre switch
        {
            "csi" => "\u001b[0m",
            "osc" => "\u001b]0;t\u0007",
            "bel" => "\u0007",
            "esc" => "\u001b",
            _ => throw new ArgumentOutOfRangeException(nameof(nombre), nombre, null)
        };

        [Theory]
        [InlineData("csi")]
        [InlineData("osc")]
        [InlineData("bel")]
        [InlineData("esc")]
        public void ExcepcionConElSecretoPartido_LaSesionSeLiberaAntesDelProveedor_LaLineaNoLoLleva(string partidor)
        {
            // Arrange
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes("LogPartido-6Vq3Ns"));
            LoggerSesionTapado log = new(new LiberarAntes(proveedor.CreateLogger("prueba"), sesion), sesion);
            try
            {
                // Act
                log.Log(LogLevel.Error, new EventId(1), "la limpieza falló", new InvalidOperationException($"bye:LogPa{Partidor(partidor)}rtido-6Vq3Ns (ByApplication)."), static (texto, _) => texto);

                // Assert
                string linea;
                lock (captura.Lineas)
                    linea = string.Join("\n", captura.Lineas);
                using (new AssertionScope())
                {
                    _ = sesion.IsLiberado.Should().BeTrue("precondición: liberada entre los dos tapados");
                    _ = linea.Should().Contain("la limpieza falló", "precondición: la línea se escribe");
                    _ = linea.Should().NotContain("LogPa").And.NotContain("rtido-6Vq3Ns");
                }
            }
            finally
            {
                sesion.Liberar();
            }
        }
    }
}

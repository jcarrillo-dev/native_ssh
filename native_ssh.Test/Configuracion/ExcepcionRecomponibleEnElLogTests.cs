using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using NativeSsh.Buffers;
using NativeSsh.Configuracion;
using NativeSsh.Ssh;
using Renci.SshNet.Messages.Transport;

namespace NativeSsh.Test.Configuracion
{
    // Ninguna línea de log lleva viva una excepción cuyo texto se compone al leerse (ITextoLibreServidor: el texto libre del
    // servidor, tapado con las sesiones abiertas del momento en que se lee). Si pasa viva, lo de debajo la vuelve a componer
    // después, cuando una sesión cuyo secreto llevaba puede haberse liberado ya, y sale en claro. Aquí, la sesión que tiene el
    // secreto (otra que la de la línea, o ninguna: el log del SDK o de Kestrel) se libera justo antes de que lo de debajo
    // formatee la línea (la carrera con ssh_disconnect).
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class ExcepcionRecomponibleEnElLogTests
    {
        private const string Secreto = "Rq4Wz-Nt8Kp-3Lx";

        // Por el proveedor (cualquier log: el del SDK, Kestrel, un log sin sesión): el Message de la excepción sale ya tapado al
        // componer la línea, así que no hay nada que tapar ni que escapar; antes la línea pasaba entonces con la excepción viva.
        [Theory]
        [InlineData("desconexion")]
        [InlineData("sftp")]
        [InlineData("envuelta")]
        [InlineData("agregada")]
        public void PorElProveedor_LaSesionSeLiberaAntesDeFormatear_NoSaleEnClaro(string tipo)
        {
            // Arrange
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(Secreto));
            LiberaAlFormatear captura = new(otra);
            using ProveedorLogsTapado proveedor = new(captura);
            ILogger log = proveedor.CreateLogger("NativeSsh.Sesion.GestorSesiones");
            Exception excepcion = LogTextoRecomponibleTests.Excepcion(tipo, Secreto);
            try
            {
                // Act
                log.BucleTerminadoConError(excepcion, "ana@servidor:22");

                // Assert
                (string linea, Exception? recibida) = captura.Lineas.Should().ContainSingle().Subject;
                using (new AssertionScope())
                {
                    _ = otra.IsLiberado.Should().BeTrue("precondición: la sesión se liberó antes de formatear");
                    _ = linea.Should().Contain("ana@servidor:22", "precondición: la línea se escribe");
                    _ = recibida.Should().BeNull("la línea pasa compuesta, sin la excepción viva");
                    _ = linea.Should().NotContain(Secreto);
                }
            }
            finally
            {
                otra.Liberar();
            }
        }

        // Por el log de una sesión con secretos propios cuya línea no lleva ninguno suyo: el texto de otra sesión abierta va en una
        // excepción que no lo compone al leerse (la de fuera), con una que sí dentro. Se tapaba solo con los de esta sesión, y la otra
        // se liberaba antes de que el proveedor lo buscara: salía en claro. Lo de debajo del log de la sesión libera la otra justo
        // antes de pasar la línea al proveedor.
        [Fact]
        public void PorElLogDeLaSesion_OtraSesionSeLiberaAntesDelProveedor_NoSaleEnClaro()
        {
            // Arrange
            SecretosSesion propia = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes("Propio-Vx9Qm-2Jw"));
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(Secreto));
            LiberaAlFormatear captura = new(null);
            using ProveedorLogsTapado proveedor = new(captura);
            ILogger deLaSesion = new LoggerSesionTapado(new LiberaYPasa(proveedor.CreateLogger("NativeSsh.Sesion"), otra), propia);
            try
            {
                // Act
                deLaSesion.LimpiezaGuardadosFallida(new InvalidOperationException($"fallo en /srv/{Secreto}", new ConexionCerradaPorElServidorException("bye", DisconnectReason.ByApplication)), "ana@servidor:22", 1);

                // Assert
                (string linea, _) = captura.Lineas.Should().ContainSingle().Subject;
                using (new AssertionScope())
                {
                    _ = otra.IsLiberado.Should().BeTrue("precondición: la otra se liberó entre el log de la sesión y el proveedor");
                    _ = linea.Should().Contain("guardarSalida", "precondición: la línea se escribe");
                    _ = linea.Should().NotContain(Secreto);
                }
            }
            finally
            {
                otra.Liberar();
                propia.Liberar();
            }
        }

        // Libera 'secretos' y pasa la línea tal cual a 'interno'.
        private sealed class LiberaYPasa(ILogger interno, SecretosSesion secretos) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => interno.BeginScope(state);

            public bool IsEnabled(LogLevel logLevel) => interno.IsEnabled(logLevel);

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                secretos.Liberar();
                interno.Log(logLevel, eventId, state, exception, formatter);
            }
        }

        // Lo que recibe la consola (el texto formateado, con la excepción detrás como la escribe ella, y la excepción que le llega);
        // con 'secretos', los libera justo antes de formatear cada línea.
        private sealed class LiberaAlFormatear(SecretosSesion? secretos) : ILoggerProvider
        {
            private readonly SecretosSesion? _secretos = secretos;

            public List<(string Linea, Exception? Excepcion)> Lineas { get; } = [];

            public ILogger CreateLogger(string categoryName) => new Registrador(this);

            public void Dispose()
            {
            }

            private sealed class Registrador(LiberaAlFormatear captura) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    captura._secretos?.Liberar();
                    lock (captura.Lineas)
                        captura.Lineas.Add((formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception), exception));
                }
            }
        }
    }
}

using System.Reflection;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using NativeSsh.Buffers;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Configuracion
{
    // Una tarea de la sesión que sigue viva después de que su cierre liberó los secretos (la limpieza de guardarSalida que pasa
    // del tope del cierre del proceso, un canal exec abandonado) y registra una excepción con texto del servidor: la línea sale
    // tapada o como la marca, nunca en claro. Antes, liberada la sesión, el proveedor de logs ya no conocía sus secretos y la
    // excepción (un DISCONNECT que repite el secreto) salía tal cual. La sesión se cierra con el gestor real y la línea se
    // escribe con el log de la propia sesión, como lo haría su tarea.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class LogTrasLiberarTests
    {
        private const string Secreto = "QZLOG-tras-liberar-77c1";

        private sealed class Captura : ILoggerProvider
        {
            public List<string> Lineas { get; } = [];

            public ILogger CreateLogger(string categoryName) => new Lineas_(Lineas);

            public void Dispose()
            {
            }

            private sealed class Lineas_(List<string> lineas) : ILogger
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

        private sealed class Fabrica(ILoggerProvider proveedor) : ILoggerFactory
        {
            public void AddProvider(ILoggerProvider provider)
            {
            }

            public ILogger CreateLogger(string categoryName) => proveedor.CreateLogger(categoryName);

            public void Dispose()
            {
            }
        }

        [Fact]
        public async Task ExcepcionDeUnaTareaDeLaSesionTrasLiberarla_SaleSinElSecreto()
        {
            // Arrange
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(new FabricaFalsa(_ => new RespuestaFalsa("ok\n", 0)), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, new Fabrica(proveedor));
            SesionShell sesion = gestor.ObtenerSesion("ana@servidor");
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            ILogger deLaSesion = (ILogger)typeof(SesionShell).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sesion)!;
            _ = await gestor.DesconectarAsync("ana@servidor");

            // Act
            deLaSesion.LimpiezaGuardadosFallida(new InvalidOperationException($"The connection was closed by the server: bye:{Secreto} (ByApplication)."), "ana@servidor:22", 1);

            // Assert
            string[] lineas;
            lock (captura.Lineas)
                lineas = [.. captura.Lineas];
            string ultima = lineas.Length == 0 ? string.Empty : lineas[^1];
            using (new AssertionScope())
            {
                _ = sesion.Secretos.IsLiberado.Should().BeTrue("precondición");
                _ = ultima.Should().Contain("guardarSalida", "precondición: la línea se escribe");
                _ = ultima.Should().NotContain(Secreto);
            }
        }

        // Lo que se registra en nombre de una sesión fuera de ella (el error inesperado de una petición que espera su turno, el
        // fallo interno al terminar una transferencia) va por el log de esa sesión (GestorSesiones.RegistroDe): tras liberarla,
        // igual que el suyo.
        [Fact]
        public async Task LoQueSeRegistraEnNombreDeLaSesionTrasLiberarla_SaleSinElSecreto()
        {
            // Arrange
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(new FabricaFalsa(_ => new RespuestaFalsa("ok\n", 0)), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, new Fabrica(proveedor));
            SesionShell sesion = gestor.ObtenerSesion("ana@servidor");
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            _ = await gestor.DesconectarAsync("ana@servidor");

            // Act
            gestor.RegistroDe(sesion.Secretos).FalloInternoAlTerminarTransferencia(new InvalidOperationException($"sftp: /srv/{Secreto}/x"), "ssh_upload_file", "id");

            // Assert
            string[] lineas;
            lock (captura.Lineas)
                lineas = [.. captura.Lineas];
            string ultima = lineas.Length == 0 ? string.Empty : lineas[^1];
            using (new AssertionScope())
            {
                _ = ultima.Should().Contain("ssh_upload_file", "precondición: la línea se escribe");
                _ = ultima.Should().NotContain(Secreto);
            }
        }

        // Con la sesión abierta, una línea con excepción que no lleva ninguno de sus secretos pasa tal cual, con su excepción, al
        // proveedor de logs, que la tapa con los de todas las sesiones abiertas. Antes de este ajuste se tapaba aquí con todos y,
        // si otra sesión se liberaba a la vez, salía entera como la marca (y sin su excepción para el log de debajo).
        [Fact]
        public void LineaSinSecretosDeLaSesion_PasaConSuExcepcion()
        {
            // Arrange
            using Captura captura = new();
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            List<Exception?> excepciones = [];
            ILogger deLaSesion = new LoggerSesionTapado(new ConExcepcion(excepciones), secretos);

            // Act
            deLaSesion.LimpiezaGuardadosFallida(new InvalidOperationException("sin nada de la sesión"), "ana@servidor:22", 1);
            secretos.Liberar();

            // Assert
            _ = excepciones.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>();
        }

        // Con la sesión abierta, una línea cuya excepción lleva uno de sus secretos se tapa ya en el log de la sesión (y lo de
        // debajo la recibe como texto, sin la excepción): si la sesión se libera antes de que la escriba el proveedor, que ya no
        // lo conocería, no sale en claro.
        [Fact]
        public void LineaConUnSecretoDeLaSesionAbierta_SeTapaEnSuLog()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            List<string> lineas = [];
            ILogger deLaSesion = new LoggerSesionTapado(new ConTexto(lineas), secretos);

            // Act
            deLaSesion.LimpiezaGuardadosFallida(new InvalidOperationException($"bye:{Secreto}"), "ana@servidor:22", 1);
            secretos.Liberar();

            // Assert
            _ = lineas.Should().ContainSingle().Which.Should().Contain("guardarSalida").And.Contain("[native_ssh: secreto oculto]").And.NotContain(Secreto);
        }

        private sealed class ConTexto(List<string> lineas) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lineas.Add(formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception));
        }

        private sealed class ConExcepcion(List<Exception?> excepciones) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => excepciones.Add(exception);
        }
    }
}

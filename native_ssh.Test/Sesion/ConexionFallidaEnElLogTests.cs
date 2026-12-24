using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace NativeSsh.Test.Sesion
{
    // Un intento de conexión que falla deja en el log (nivel Debug, EventId 15) los tipos de la excepción y de las de dentro, con
    // el código de un fallo de socket o el motivo de desconexión de SSH.NET (enumeraciones, sin texto del servidor), y nunca sus
    // mensajes, que pueden llevar lo que mandó el servidor (aquí, un canario). Sin esa línea, ningún nivel del log decía
    // por qué se retenía la conexión siguiente: solo la traza interna, que el binario publicado no tiene.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class ConexionFallidaEnElLogTests : IAsyncLifetime
    {
        private const string Canario = "CANARIO-del-servidor-4f9q";
        private readonly LoggerPrueba _bitacora = new();
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
            _bitacora.Dispose();
        }

        private sealed class LogsEnUno(LoggerPrueba registro) : ILoggerFactory
        {
            public ILogger CreateLogger(string categoryName) => registro;

            public void AddProvider(ILoggerProvider provider)
            {
            }

            public void Dispose()
            {
            }
        }

        // plazo: lo que la fábrica lanza cuando vence el plazo de la conexión (una cancelación que no pidió quien la esperaba).
        [Theory]
        [InlineData("con_dentro", "InvalidOperationException ← SocketException(ConnectionRefused)")]
        [InlineData("de_native_ssh", "NativeSshException")]
        [InlineData("desconexion", "SshConnectionException(ProtocolError)")]
        [InlineData("plazo", "OperationCanceledException")]
        public async Task FalloDeConexion_ElLogDiceLosTiposSinLosMensajes(string caso, string tipos)
        {
            // Arrange
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa(string.Empty, 0))
            {
                ErrorAlConectar = caso switch
                {
                    "con_dentro" => new InvalidOperationException($"conexión rechazada por {Canario}", new SocketException((int)SocketError.ConnectionRefused)),
                    "desconexion" => new SshConnectionException($"el servidor cortó: {Canario}", DisconnectReason.ProtocolError),
                    "plazo" => new OperationCanceledException($"plazo {Canario}"),
                    _ => new NativeSshException($"el servidor dijo {Canario}")
                }
            };
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            _gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, new LogsEnUno(_bitacora));

            // Act
            ResultadoComando r = await new HerramientasSsh(_gestor, opciones).EjecutarAsync("ana@uno", "true", esperarSegundos: 10).ComoComando();

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Error, "precondición: la conexión falló");
            EntradaLog entrada = _bitacora.Entradas.Should().ContainSingle(e => e.Evento == 15).Subject;
            _ = entrada.Nivel.Should().Be(LogLevel.Debug);
            _ = entrada.Mensaje.Should().Be($"Falló la conexión con ana@uno:22: {tipos}.").And.NotContain(Canario);
            _ = _bitacora.Entradas.Should().NotContain(e => e.Evento == 16, "nadie canceló la conexión: es un fallo");
        }
    }
}

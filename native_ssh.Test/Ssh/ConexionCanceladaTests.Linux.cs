using System.Net.Sockets;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades.Falsos;
using Microsoft.Extensions.Logging;

namespace NativeSsh.Test.Ssh
{
    // Una conexión que se corta porque quien la pidió canceló es una cancelación, también si el paso que se corta lo dice con
    // otra excepción: Socket.ConnectAsync de .NET cancelado justo cuando termina el connect lanza SocketException
    // (OperationAborted), no OperationCanceledException. Antes, SesionShell la contaba como fallo del servidor (espera de 2 s,
    // «retenida localmente» la siguiente llamada) y la devolvía como «No se pudo conectar». La ventana se fuerza aquí con el
    // gancho de antes de abrir una clave, que cancela y lanza lo que lanzaría el socket. Un fallo real con el token sin
    // cancelar sigue contando.
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ConexionCanceladaTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cancelada_{Guid.NewGuid():N}")).FullName;

        public void Dispose()
        {
            foreach (string archivo in Directory.GetFiles(_directorio))
                File.Delete(archivo);
            Directory.Delete(_directorio);
        }

        [Fact]
        public async Task CanceladaConOtraExcepcion_SaleComoCancelacionYNoRetieneLaSiguiente()
        {
            // Arrange
            using CancellationTokenSource cancelacion = new();
            SocketException abortada = new((int)SocketError.OperationAborted);
            (SesionShell sesion, LimitadorConexiones limitador, DestinoSsh destino) = Crear(() =>
            {
                cancelacion.Cancel();
                throw abortada;
            });
            await using SesionShell enUso = sesion;

            // Act
            Exception? fallo = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(cancelacion.Token));
            bool isLibre = limitador.TryReservar(destino.ClaveServidor, out TimeSpan espera);

            // Assert
            _ = fallo.Should().BeAssignableTo<OperationCanceledException>("quien la pidió canceló: es una cancelación, no un fallo del servidor");
            // El de la conexión (enlazado al de quien la pidió y al plazo de la conexión), ya cancelado.
            _ = ((OperationCanceledException)fallo!).CancellationToken.IsCancellationRequested.Should().BeTrue();
            _ = fallo.InnerException.Should().BeSameAs(abortada, "la excepción con que se cortó se conserva dentro");
            _ = isLibre.Should().BeTrue($"una cancelación no retiene la conexión siguiente (espera {espera})");
        }

        // La cancelación queda en el log (nivel Debug, EventId 16) con los tipos de lo que la cortó, y no como un fallo de la
        // conexión (EventId 15).
        [Fact]
        public async Task CanceladaConOtraExcepcion_ElLogLaDiceCanceladaConSusTipos()
        {
            // Arrange
            using LoggerPrueba bitacora = new();
            using CancellationTokenSource cancelacion = new();
            (SesionShell sesion, _, DestinoSsh destino) = Crear(() =>
            {
                cancelacion.Cancel();
                throw new SocketException((int)SocketError.OperationAborted);
            }, bitacora);
            await using SesionShell enUso = sesion;

            // Act
            _ = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(cancelacion.Token));

            // Assert
            _ = bitacora.Entradas.Should().NotContain(static e => e.Evento == 15, "una cancelación no es un fallo de la conexión");
            EntradaLog entrada = bitacora.Entradas.Should().ContainSingle(static e => e.Evento == 16).Subject;
            _ = entrada.Nivel.Should().Be(LogLevel.Debug);
            _ = entrada.Mensaje.Should().Be($"Se canceló la conexión con {destino.Clave} (quien la pidió dejó de esperarla): OperationCanceledException ← SocketException(OperationAborted).");
        }

        // Lo que dice native_ssh (la clave del host, la autenticación, el texto con que cerró el servidor) es un resultado y se
        // conserva aunque quien conecta ya haya cancelado.
        [Fact]
        public async Task CanceladaConUnResultadoDeNativeSsh_SeConservaElResultado()
        {
            // Arrange
            using CancellationTokenSource cancelacion = new();
            NativeSshException resultado = new("Posible suplantación del servidor (prueba).");
            (SesionShell sesion, _, _) = Crear(() =>
            {
                cancelacion.Cancel();
                throw resultado;
            });
            await using SesionShell enUso = sesion;

            // Act
            Exception? fallo = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(cancelacion.Token));

            // Assert
            _ = fallo.Should().BeSameAs(resultado);
        }

        [Fact]
        public async Task FalloSinCancelar_SigueContando()
        {
            // Arrange
            (SesionShell sesion, LimitadorConexiones limitador, DestinoSsh destino) = Crear(static () => throw new SocketException((int)SocketError.ConnectionRefused));
            await using SesionShell enUso = sesion;

            // Act
            Exception? fallo = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(CancellationToken.None));
            bool isLibre = limitador.TryReservar(destino.ClaveServidor, out TimeSpan espera);

            // Assert
            _ = fallo.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith($"No se pudo conectar a {destino.Clave}");
            _ = isLibre.Should().BeFalse("un fallo real con el token sin cancelar cuenta y retiene la conexión siguiente");
            _ = espera.Should().BePositive();
        }

        // Una sesión con la fábrica real (FabricaConexionSsh) y una clave que existe y aún no se abrió: el gancho de antes de
        // abrirla hace lo que se le pida (sin tocar la red).
        private (SesionShell Sesion, LimitadorConexiones Limitador, DestinoSsh Destino) Crear(Action alAbrirClave, ILogger? logger = null)
        {
            string clave = Path.Combine(_directorio, "id_prueba");
            File.WriteAllText(clave, "sin abrir");
            File.SetUnixFileMode(clave, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            OpcionesNativeSsh opciones = new() { RutasIdentidad = [clave], TimeoutConexion = TimeSpan.FromSeconds(30) };
            FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([Path.Combine(_directorio, "known_hosts")]), NullLogger<FabricaConexionSsh>.Instance)
            {
                AntesDeAbrirParaPruebas = _ => alAbrirClave()
            };
            _ = DestinoSsh.TryParse("prueba@127.0.0.1:1", "x", out DestinoSsh destino);
            LimitadorConexiones limitador = new(opciones, TimeProvider.System);
            return (new SesionShell(destino, fabrica, limitador, opciones, logger ?? NullLogger.Instance), limitador, destino);
        }
    }
}

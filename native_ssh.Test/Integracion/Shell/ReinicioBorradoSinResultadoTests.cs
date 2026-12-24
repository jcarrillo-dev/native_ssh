using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.Versioning;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Renci.SshNet.Common;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // Lo que hizo el reset en la sesión que cerró un ssh_disconnect mientras se aplicaba (ResultadoReinicio.EnCerradas) junto con
    // el borrado de los guardados cuya orden se pidió y no dio resultado (LimpiezaGuardados.IsPedidaSinResultado): un
    // ssh_reset_shell toma la sesión, le aplica el reinicio (lanza el borrado de sus salidas de guardarSalida) y un ssh_disconnect
    // lanzado después la cierra en medio; el canal exec de cada borrado falla como si la conexión cayera tras pedirlo. Ninguna de
    // las dos respuestas dice que no se borraron: el reset dice que lanzó el borrado, y ssh_disconnect, que no se pudo comprobar.
    // El cierre en medio, con el gancho de las opciones (OpcionesNativeSsh.TrasAplicarReinicioPrueba), no con plazos.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ReinicioBorradoSinResultadoTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_reiniciosinres_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;
        private FabricaLimpiezaSinResultado? _fabrica;

        // Lo que hace el gancho la primera vez que se dispara.
        private Action? _cruceTrasAplicar;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private HerramientasSsh Herramientas()
        {
            _sshd = new SshdPropio(string.Empty);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with
            {
                PrefijoGuardado = Path.Combine(_directorio, "native_ssh"),
                TrasAplicarReinicioPrueba = () => Interlocked.Exchange(ref _cruceTrasAplicar, null)?.Invoke()
            };
            _fabrica = new FabricaLimpiezaSinResultado(_sshd.Sshd.Fabrica(opciones));
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        private string Destino => _sshd!.Sshd.Destino.Clave;

        [Fact]
        public async Task ElDisconnectCierraConElReinicioYaAplicadoYElBorradoSinResultado_NingunaRespuestaDiceQueNoSeBorraron()
        {
            // Arrange: la sesión con una salida guardada (lo que borran el reset y ssh_disconnect).
            HerramientasSsh h = Herramientas();
            ResultadoComando guardada = await h.EjecutarAsync(Destino, "echo guardada", esperarSegundos: 30, guardarSalida: true).ComoComando();
            _ = guardada.Estado.Should().Be(EstadoPeticionEnum.Completado);
            ResultadoAccion? desconexion = null;
            // El ssh_disconnect, en un flujo propio y con un instante posterior al del reset (el gancho corre en el flujo del reset).
            _cruceTrasAplicar = () => desconexion = Task.Run(() => h.DesconectarAsync(Destino)).GetAwaiter().GetResult();

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, sinPerfil: true);

            // Assert
            salida.WriteLine($"reset: {reinicio.Mensaje}");
            salida.WriteLine($"ssh_disconnect: {desconexion?.Mensaje}");
            using AssertionScope condiciones = new();
            _ = _cruceTrasAplicar.Should().BeNull("precondición: el cruce se disparó");
            _ = _fabrica!.Limpiezas.Should().BeGreaterThanOrEqualTo(1, "precondición: la orden de borrado se pidió");
            _ = reinicio.Mensaje.Should().Contain("lanzado después la cerró mientras se aplicaba", "precondición: el reset tomó la sesión que cerró el ssh_disconnect");
            _ = reinicio.Mensaje.Should().Contain("se lanzó, por un canal aparte, el borrado de los archivos de salida guardados con guardarSalida");
            _ = reinicio.Mensaje.Should().NotContain("NO se pudieron borrar");
            _ = desconexion.Should().NotBeNull();
            _ = desconexion!.Mensaje.Should().Contain("No se pudo comprobar si se borraron del servidor los archivos de salida guardados")
                .And.Contain("la orden de borrado se pidió y no terminó")
                .And.NotContain("NO se pudieron borrar");
        }

        // Decorador de la fábrica real (como el de GuardarSalidaTests.LIMPIEZACORTADA): el canal exec de la limpieza de guardarSalida
        // falla como si la conexión cayera tras pedirlo.
        private sealed class FabricaLimpiezaSinResultado(IFabricaConexion interna) : IFabricaConexion
        {
            private int _limpiezas;

            public int Limpiezas => Volatile.Read(ref _limpiezas);

            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new Conexion(await interna.ConectarAsync(destino, cancellationToken), this);

            private bool IsLimpieza(string comando)
            {
                if (!ScriptExec.Decodificar(comando).Contains("__ns_archivos", StringComparison.Ordinal))
                    return false;

                _ = Interlocked.Increment(ref _limpiezas);
                return true;
            }

            private sealed class Conexion(IConexionSsh interna, FabricaLimpiezaSinResultado fabrica) : IConexionSsh
            {
                public bool IsConectada => interna.IsConectada;
                public IPAddress? DireccionRemota => interna.DireccionRemota;
                public bool IsServidorWindows => interna.IsServidorWindows;
                public string? HuellaHost => interna.HuellaHost;
                public string? DescripcionSsh => interna.DescripcionSsh;

                public ICanalShell AbrirShell(bool isSinPerfil) => interna.AbrirShell(isSinPerfil);

                public ICanalShell AbrirShell(bool isSinPerfil, CancellationToken cancelacion) => interna.AbrirShell(isSinPerfil, cancelacion);

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    fabrica.IsLimpieza(comando)
                        ? Task.FromException<ResultadoCanalExec>(new SshConnectionException("Client not connected."))
                        : interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

                public ICanalSftp AbrirSftp() => interna.AbrirSftp();

                public ICanalSftp AbrirSftp(CancellationToken cancelacion) => interna.AbrirSftp(cancelacion);

                public void Dispose() => interna.Dispose();
            }
        }
    }
}

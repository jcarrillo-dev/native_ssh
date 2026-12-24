using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Sesion
{
    // Tope MaxMedidasHome = 3 en SesionShell.HomeDeLaConexionAsync: si la conexión cae y otra la sustituye mientras se mide el
    // directorio de la cuenta, se reintenta hasta tres medidas; dos sustituciones seguidas seguidas de una medida estable
    // devuelven el directorio de la tercera conexión, y tres sustituciones seguidas fallan cerrado con el mensaje explícito.
    public sealed class MaxMedidasHomeTests
    {
        private sealed class FabricaConSustitucionesEnHome(int sustituciones, Func<Task> provocarReconexion) : IFabricaConexion
        {
            private readonly FabricaFalsa _interna = new(_ => new RespuestaFalsa("ok\n", 0));

            public int MedidasHome { get; private set; }
            public int Sustituciones { get; } = sustituciones;
            public Func<Task> ProvocarReconexion { get; } = provocarReconexion;

            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new ConexionSustituible(await _interna.ConectarAsync(destino, cancellationToken), this);

            private sealed class ConexionSustituible(IConexionSsh interna, FabricaConSustitucionesEnHome duena) : IConexionSsh
            {
                private volatile bool _isCaida;

                public bool IsConectada => !_isCaida && interna.IsConectada;
                public IPAddress? DireccionRemota => interna.DireccionRemota;
                public bool IsServidorWindows => interna.IsServidorWindows;
                public string? HuellaHost => interna.HuellaHost;
                public string? DescripcionSsh => interna.DescripcionSsh;

                public ICanalShell AbrirShell(bool isSinPerfil) => interna.AbrirShell(isSinPerfil);

                public async Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    ResultadoCanalExec resultado = await interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);
                    if (FabricaFalsa.IsMedidaHome(comando))
                    {
                        int n = ++duena.MedidasHome;
                        if (n <= duena.Sustituciones)
                        {
                            _isCaida = true;
                            await duena.ProvocarReconexion();
                        }
                    }

                    return resultado;
                }

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

                public ICanalSftp AbrirSftp() => interna.AbrirSftp();

                public void Dispose() => interna.Dispose();
            }
        }

        [Fact]
        public async Task HomeDeLaConexionAsync_ConDosSustitucionesSeguidasYEstableALaTercera_DevuelveElHomeDeLaTercera()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            SesionShell? sesion = null;
            FabricaConSustitucionesEnHome fabrica = new(
                sustituciones: 2,
                provocarReconexion: async () => _ = await sesion!.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None));
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            sesion = gestor.ObtenerSesion("servidor");

            // Act
            CapturaHome captura = await sesion.HomeDeLaConexionAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

            // Assert
            _ = fabrica.MedidasHome.Should().Be(3);
            _ = captura.Directorio.Should().Be("/home/ana");
        }

        [Fact]
        public async Task HomeDeLaConexionAsync_ConTresSustitucionesSeguidas_FallaCerradoAlAgotarMaxMedidasHome()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            SesionShell? sesion = null;
            FabricaConSustitucionesEnHome fabrica = new(
                sustituciones: 3,
                provocarReconexion: async () => _ = await sesion!.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None));
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            sesion = gestor.ObtenerSesion("servidor");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.HomeDeLaConexionAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = fabrica.MedidasHome.Should().Be(3);
            _ = error.Message.Should().Contain("la conexión se sustituyó por otra mientras se medía, 3 veces seguidas");
        }
    }
}

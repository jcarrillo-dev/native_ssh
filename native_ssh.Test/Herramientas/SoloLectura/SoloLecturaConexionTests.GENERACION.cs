using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Una llamada que entra sin sesión para su destino tampoco sigue en una sesión abierta después de un ssh_disconnect que
    // cerró otra creada mientras esperaba para atarse (otra llamada la abrió y la cerró ssh_disconnect): la entrada anota
    // cuántas sesiones de esa clave se han cerrado y el atado falla sin crear nada si ese número cambió. Y ssh_set_cwd parte de
    // lo que anotó al entrar (la sesión y su directorio), no de lo que haya tras sus esperas, para decir qué quedó.
    public sealed partial class SoloLecturaConexionTests
    {
        // El $HOME remoto que lee '~' (la subida con ruta relativa sin ssh_set_cwd lo necesita).
        private void ResponderHome() =>
            _guionExtra = comando => FabricaFalsa.IdBloqueHome(comando) is { } idHome ? new RespuestaFalsa(FabricaFalsa.BloqueHome(idHome, "/home/ana", "/home/ana"), IsSinMarcaLectura: true) : null;

        // Dos ssh_set_cwd del mismo turno sin sesión: el primero la crea y fija /proyecto/a; ssh_disconnect la cierra mientras
        // el segundo comprueba el solo lectura. El segundo no abre otra en $HOME (ni fija ~/sub, ni /proyecto/b en otra, ni
        // responde «restablecido» sin haber hecho nada).
        [Theory]
        [InlineData("sub")]
        [InlineData("/proyecto/b")]
        [InlineData("")]
        public async Task SetCwdEnElMismoTurno_SinSesionAlEntrar_DisconnectDeLaQueCreoElPrimero_NoAbreOtra(string segundo)
        {
            // Arrange
            TaskCompletionSource primeroEnRechazo = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltarPrimero = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int resoluciones = 0;

            async Task<IPAddress[]> Resolver(string nombre, CancellationToken token)
            {
                if (nombre == "retraso.ejemplo")
                {
                    int n = Interlocked.Increment(ref resoluciones);
                    if (n == 1)
                    {
                        _ = primeroEnRechazo.TrySetResult();
                        await soltarPrimero.Task.WaitAsync(token).ConfigureAwait(false);
                    }
                    else if (n == 2)
                        _ = await _gestor!.DesconectarAsync("web").ConfigureAwait(false);
                }

                return [IPAddress.Parse("10.0.0.5")];
            }

            _ = DestinosSoloLectura.TryParsear("retraso.ejemplo", out DestinosSoloLectura destinos1, out _, Resolver).Should().BeTrue();
            _ = DestinosSoloLectura.TryParsear("retraso.ejemplo", out DestinosSoloLectura destinos2, out _, Resolver).Should().BeTrue();
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = destinos1, SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(), ConfiguracionSsh = Path.Combine(_directorio, "config") };
            _opciones = opciones;
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorConfiguracionSsh(opciones, NullLogger<ResolutorConfiguracionSsh>.Instance));
            HerramientasSsh h1 = new(_gestor, opciones);
            HerramientasSsh h2 = new(_gestor, opciones with { SoloLectura = destinos2 });

            // Act
            Task<ResultadoDirectorioTrabajo> t1 = h1.FijarDirectorioAsync("web", "/proyecto/a");
            await primeroEnRechazo.Task.WaitAsync(Limite);
            Task<ResultadoDirectorioTrabajo> t2 = h2.FijarDirectorioAsync("web", segundo);
            _ = soltarPrimero.TrySetResult();
            ResultadoDirectorioTrabajo r1 = await t1.WaitAsync(Limite);

            // Assert
            _ = r1.Directorio.Should().Be("/proyecto/a");
            NativeSshException error = (await FluentActions.Awaiting(() => t2.WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = _fabrica.Conexiones.Should().Be(1, "no se abre otra conexión tras ssh_disconnect");
            _ = _gestor.ListarSesiones().Should().BeEmpty("no queda ninguna sesión tras ssh_disconnect");
        }

        // Como DisconnectAntesDeAtar_NoAbreOtraSesion, sin sesión al entrar: mientras la llamada comprueba el solo lectura,
        // otra la crea (una lectura, que se ata sin esperar a nada) y ssh_disconnect la cierra. La llamada no crea otra en $HOME.
        [Theory]
        [InlineData("ssh_exec")]
        [InlineData("ssh_write_file")]
        [InlineData("ssh_replace_file_content")]
        [InlineData(HerramientaSubidaPrueba)]
        [InlineData("ssh_set_cwd")]
        [InlineData("ssh_logs")]
        [InlineData("ssh_info")]
        [Trait("Categoria", "SoloLinux")]
        public async Task SinSesionAlEntrar_OtraLaCreaYDisconnectLaCierraAntesDeAtar_NoAbreOtra(string herramienta)
        {
            // Arrange
            HerramientasSsh herramientas = await CrearConEsperaAntesDeAtarAsync();
            ResponderHome();
            _antesDeAtar = async () =>
            {
                _ = await herramientas.LeerArchivoAsync("web", "/etc/hostname");
                _ = await _gestor!.DesconectarAsync("web");
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => LlamarHerramienta(HerramientasConEsperaAntesDeAtar(), herramienta)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = Volatile.Read(ref _antesDeAtar).Should().BeNull($"ssh_set_cwd y ssh_disconnect corrieron antes del atado ({error.Message})");
            _ = error.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = error.Message.Should().Contain("No se ha hecho: al empezar la llamada no había sesión con ana@10.0.0.7:22; mientras esperaba, otra llamada abrió una y ssh_disconnect la cerró, y la llamada no sigue en ninguna sesión abierta después de ese cierre, así que no se ha enviado nada. Repite la llamada.");
            _ = _fabrica.Conexiones.Should().Be(1, "no se abre una segunda conexión tras ssh_disconnect");
            _ = _gestor!.ListarSesiones().Should().BeEmpty("la llamada no crea otra sesión");
        }

        // Una escritura entra sin sesión; mientras comprueba el solo lectura, una lectura abre la sesión y ssh_disconnect la
        // cierra: la escritura no abre otra conexión después del ssh_disconnect.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task Escritura_SinSesionAlEntrar_LecturaYDisconnectEnMedio_NoAbreOtraConexion()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = await CrearConEsperaAntesDeAtarAsync();
            _antesDeAtar = async () =>
            {
                _ = await herramientas.LeerArchivoAsync("web", "/etc/hostname");
                _ = await _gestor!.DesconectarAsync("web");
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => HerramientasConEsperaAntesDeAtar().EscribirArchivoAsync("web", "/tmp/dos.txt", "b", overwrite: true)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = Volatile.Read(ref _antesDeAtar).Should().BeNull(error.Message);
            _ = error.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _gestor!.ListarSesiones().Should().BeEmpty();
        }

        // ssh_set_cwd con una sesión al entrar: mientras espera a otro ssh_set_cwd, ssh_disconnect la cierra y otra llamada
        // abre otra (en $HOME); después no se puede comprobar si el destino es de solo lectura. El error no dice que el
        // directorio «sigue siendo $HOME»: dice que la sesión se cerró y que la nueva está en $HOME.
        [Fact]
        public async Task SetCwd_SesionCerradaYOtraAbiertaMientrasEspera_SinComprobar_DiceQueSeCerro()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            CambioDirectorio anterior = _gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("ventana.ejemplo").ClaveSesion);
            Task<ResultadoDirectorioTrabajo> segundo = herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/b");
            _ = await herramientas.DesconectarAsync("ventana.ejemplo");
            _ = _gestor.ObtenerSesion("ventana.ejemplo");
            _ = _dns.TryRemove("ventana.ejemplo", out _);

            // Act
            anterior.Dispose();
            NativeSshException error = (await FluentActions.Awaiting(() => segundo.WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().EndWith("La sesión con ana@ventana.ejemplo:22 se cerró mientras tanto (ssh_disconnect) y ya se abrió otra: el directorio de trabajo es $HOME (~), el de esa sesión nueva.")
                .And.NotContain("sigue siendo");
        }

        // ssh_set_cwd sin ninguna sesión y sin poder comprobar si el destino es de solo lectura: el error no dice que la sesión
        // se cerró (ssh_disconnect) ni que se olvidó un directorio, porque no la había.
        [Fact]
        public async Task SetCwd_SinSesion_SinComprobar_NoDiceQueSeCerro()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("fantasma");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync("web", "/srv")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().EndWith("El directorio de trabajo sigue siendo $HOME (~).").And.NotContain("ssh_disconnect");
            _ = _gestor!.ListarSesiones().Should().BeEmpty();
            _ = _fabrica.Conexiones.Should().Be(0);
        }
    }
}

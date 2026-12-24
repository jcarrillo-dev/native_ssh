using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Sistema;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // ssh_info con todo lo guardado no sondea: el estado de solo lectura que da es el de después de sus esperas (la de los
    // ssh_set_cwd en curso), no el que comprobó al entrar.
    public sealed partial class SoloLecturaConexionTests
    {
        [Fact]
        public async Task Info_ConLoGuardado_SoloLecturaActivadoMientrasEsperaAUnSetCwd_LoDice()
        {
            // Arrange
            _fabrica.HuellaHost = "ssh-ed25519 SHA256:misma-maquina";
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/viejo")).Directorio.Should().Be("/proyecto/viejo");
            _ = (await herramientas.InformarHerramientaAsync("web", detalle: true)).Should().Contain("solo lectura: no");
            Task<string> tarea;

            // Act
            using (CambioDirectorio cambio = _gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion))
            {
                tarea = herramientas.InformarHerramientaAsync("web", detalle: true);
                _ = await herramientas.ActivarSoloLectura("web");
                _gestor.ObtenerSesion("web").FijarDirectorio("/proyecto/nuevo");
                // El ssh_set_cwd simulado se fija: sin la marca, lo que lo esperaba no se enviaría.
                cambio.MarcarFijado();
            }

            string info = await tarea.WaitAsync(Limite);

            // Assert
            _ = info.Should().Contain("directorio de trabajo '/proyecto/nuevo'").And.Contain("solo lectura: sí (activado en esta sesión con ssh_set_readonly)").And.NotContain("solo lectura: no");
        }

        // No se pudo resolver una entrada por algo que no es el DNS: la causa que da es esa, como en el rechazo de las escrituras.
        [Fact]
        public async Task Info_EntradaSinResolverPorAlgoQueNoEsElDns_DiceQueFue()
        {
            // Arrange
            const string Causa = "no se pudo lanzar el proceso de resolución de prod.ejemplo";
            DestinosSoloLectura destinos = DestinosSoloLectura.ConResolutores("prod.ejemplo", (_, _) => Task.FromResult(new ResultadoResolucion([IPAddress.Parse("10.0.0.7")])), (_, _) => Task.FromResult(new DireccionesPorFamilia(null, null, Causa)), () => []);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = destinos };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);

            // Act
            string info = await herramientas.InformarHerramientaAsync("10.0.0.7", detalle: true);

            // Assert
            _ = info.Should().Contain($"solo lectura: no se pudo comprobar (no se resolvió prod.ejemplo: {Causa}; ");
        }
    }
}

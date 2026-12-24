using System.Net;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    public sealed partial class SoloLecturaConexionTests
    {
        // El error del directorio perdido (995) nombra el directorio con que se encoló el comando, el que no pudo usar, aunque
        // native_ssh tenga ya otro cuando llega su marcador (un ssh_set_cwd sin shell en medio).
        [Fact]
        public async Task DirectorioPerdido_ElErrorNombraElDirectorioDeCuandoSeEncolo()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/borrado")).Directorio.Should().Be("/proyecto/borrado");
            _alRecibir = comando =>
            {
                if (comando.Contains("touch marca_encolado", StringComparison.Ordinal))
                    _gestor!.ObtenerSesion("web").FijarDirectorio("/proyecto/otro");
            };
            _guionExtra = comando => comando.Contains("touch marca_encolado", StringComparison.Ordinal) ? new RespuestaFalsa(string.Empty, MarcadorFin.CodigoDirectorioInexistente) : null;

            // Act
            ResultadoComando resultado = await herramientas.EjecutarAsync("web", "touch marca_encolado", esperarSegundos: 10).ComoComando();

            // Assert
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = resultado.Aviso.Should().Contain("el directorio de trabajo fijado con ssh_set_cwd (/proyecto/borrado) ya no existe").And.NotContain("/proyecto/otro");
        }

        // ssh_set_cwd("") en un destino de solo lectura con un segundo alias de la misma sesión: la sesión recuerda ese alias,
        // así que ssh_disconnect con él la cierra aunque después el alias lleve a otro servidor.
        [Fact]
        public async Task SetCwdVueltaAHome_SoloLecturaConOtroAlias_ElAliasCierraLaSesion()
        {
            // Arrange
            EscribirConfig("Host prod\n  HostName 10.0.0.5\nHost prod2\n  HostName 10.0.0.5\nHost *\n  User ana\n");
            HerramientasSsh herramientas = Crear("10.0.0.5");
            _ = (await herramientas.FijarDirectorioAsync("prod", "/srv/a")).Directorio.Should().Be("/srv/a");
            SesionShell sesion = _gestor!.ObtenerSesion("prod");
            _ = (await herramientas.FijarDirectorioAsync("prod2", "")).Directorio.Should().BeNull();
            EscribirConfig("Host prod\n  HostName 10.0.0.5\nHost prod2\n  HostName 10.0.0.6\nHost *\n  User ana\n");

            // Act
            _ = await herramientas.DesconectarAsync("prod2");

            // Assert
            _ = sesion.IsCerrada.Should().BeTrue("ssh_set_cwd(\"\") con prod2 dejó el alias recordado en la sesión");
            _ = _gestor.ListarSesiones().Should().BeEmpty();
        }

        // ssh_info con escrituras: la conexión del sondeo cae al responder y, mientras corría, su dirección pasó a solo lectura
        // (ssh_set_readonly). La comprobación de después usa la dirección de esa conexión (no hay otra vigente) y dice «sí».
        [Fact]
        public async Task Info_ConEscriturasLaConexionCaeYSuDireccionPasaASoloLectura_DiceQueSi()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.6");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false, isEnSesionConDnsFalso: true);
            _guionExtra = comando =>
            {
                if (comando.Contains("v fin si", StringComparison.Ordinal))
                {
                    _ = _opciones!.SoloLecturaEnSesion.TryAnadir("10.0.0.6", out _, "10.0.0.6");
                    _fabrica.Ultima!.Caer();
                }

                return null;
            };

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", detalle: true);

            // Assert
            _ = info.Should().Contain("solo lectura: sí (activado en esta sesión con ssh_set_readonly)");
        }
    }
}

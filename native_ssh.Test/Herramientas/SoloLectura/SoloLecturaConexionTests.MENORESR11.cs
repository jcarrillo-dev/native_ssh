using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    public sealed partial class SoloLecturaConexionTests
    {
        // Dos ssh_set_cwd sin sesión al entrar: el primero la crea y fija /srv/primero mientras el segundo espera; el segundo
        // falla. Su error dice que el directorio sigue siendo /srv/primero, el que había cuando empezó de verdad (tras la
        // espera), no que otra llamada lo cambió «mientras tanto» (antes partía de la sesión de la entrada, que no existía).
        [Fact]
        public async Task SetCwd_SinSesionAlEntrar_FallaTrasEsperarAOtro_NoDiceQueOtraLoCambio()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("10.0.0.5");
            _guionExtra = comando => comando.Contains("ruta='/srv/no_existe'", StringComparison.Ordinal)
                ? new("Error: la ruta no existe: /srv/no_existe\n", 1)
                : null;
            CambioDirectorio primero = _gestor!.CambiosDirectorio.Iniciar("ana@10.0.0.7:22");
            Task<ResultadoDirectorioTrabajo> segundo = herramientas.FijarDirectorioAsync("web", "/srv/no_existe");
            await EsperasPrueba.EsperarHastaAsync(() => !_gestor.CambiosDirectorio.Pendientes("ana@10.0.0.7:22").IsCompleted, Limite);
            SesionDeLlamada creada = _gestor.Atar(_gestor.Entrar("web"));
            creada.Sesion.FijarDirectorio("/srv/primero");
            primero.Dispose();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => segundo).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().NotContain("Mientras tanto").And.Contain("sigue siendo /srv/primero");
        }

        // ssh_set_cwd("") sin shell, cancelado mientras se abre el shell para saber su directorio de partida: la cancelación
        // dice cómo quedó el directorio de trabajo, como los demás errores de ssh_set_cwd (antes: «No se ha hecho nada con
        // '$HOME (~)'»).
        [Fact]
        public async Task SetCwdVacio_CanceladoMientrasSeAbreElShell_DiceComoQuedaElDirectorio()
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0, 1);
            _fabrica.BloqueoAperturaShell = bloqueo;
            HerramientasSsh herramientas = Crear("10.0.0.5");
            using CancellationTokenSource cancelacion = new();

            // Act
            Task<ResultadoDirectorioTrabajo> vuelta = herramientas.FijarDirectorioAsync("web", string.Empty, cancelacion.Token);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarPeticiones().Any(p => p.IsSoloApertura), Limite);
            await cancelacion.CancelAsync();
            Exception? error = await Record.ExceptionAsync(() => vuelta);
            _ = bloqueo.Release();

            // Assert
            // Según si la petición ya consta como interrumpida sin enviar, ConsecuenciaCwd lo dice con «El comando no llegó a
            // enviarse al shell: el directorio de trabajo sigue siendo …» o solo con «El directorio de trabajo sigue siendo …».
            _ = error.Should().BeOfType<OperationCanceledException>().Which.Message.Should().ContainEquivalentOf("el directorio de trabajo sigue siendo $HOME (~).").And.NotContain("No se ha hecho nada con");
        }

        // Como SetCwd_SinSesion_SinComprobar_CerradaEnMedio_DiceQueSeCerro, pero tras el ssh_disconnect otra llamada abre ya
        // otra sesión: el error dice que la de antes se cerró y que el directorio es el de la nueva, no que sigue siendo $HOME
        // ni que otra llamada lo cambió.
        [Fact]
        public async Task SetCwd_SinSesion_SinComprobar_CerradaYReabiertaEnMedio_DiceQueSeAbrioOtra()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("fantasma");
            Task<Exception?> fijar;

            // Act
            using (_gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion))
            {
                fijar = Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync("web", "/srv"));
                _ = await herramientas.LeerArchivoAsync("web", "/etc/hostname");
                _ = await _gestor.DesconectarAsync("web");
                _ = await herramientas.LeerArchivoAsync("web", "/etc/hostname");
            }

            Exception? error = await fijar.WaitAsync(Limite);

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("se cerró mientras tanto (ssh_disconnect) y ya se abrió otra").And.NotContain("sigue siendo $HOME").And.NotContain("Mientras tanto otra llamada");
        }

        // ssh_set_cwd("") sin shell: la sesión de la llamada se cierra (ssh_disconnect) justo antes de abrir el shell para saber
        // el directorio de partida. No se envía nada a ninguna otra y el error lo dice: como la sesión no llegó a conectarse, con
        // el texto de la sesión descartada (SesionShell.MensajeDescartadaSinConectar), que dice que se puede repetir.
        [Fact]
        public async Task SetCwdVacio_SesionCerradaAntesDeAbrirElShell_NoEnviaNadaYLoDice()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("10.0.0.5");
            herramientas.AntesDeAbrirShellParaElHomePrueba = async () => _ = await _gestor!.DesconectarAsync("web");

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync("web", string.Empty));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha hecho: un ssh_disconnect de ")
                .And.EndWith(" descartó la sesión de esta llamada antes de que terminara de conectarse, así que no se ha enviado nada. Repite la llamada si aún la quieres: irá a una conexión nueva, en $HOME.");
            _ = error!.InnerException.Should().BeOfType<OtraSesionException>();
        }
    }
}

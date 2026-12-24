using System.Net;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Los borrados de lo que native_ssh dejó en el servidor van por la conexión viva de su sesión, sin volver a conectar; pero esa
    // conexión pudo rehacerla otra herramienta (una lectura, que en solo lectura está permitida y no comprueba el modo) a una
    // dirección que ya es de solo lectura. Antes de borrar se comprueba la dirección de esa conexión: si es protegida, o no se
    // puede comprobar, no se envía nada y se dice qué queda.
    public sealed partial class SoloLecturaConexionTests
    {
        // La sesión se conecta a una dirección escribible, la conexión cae, el nombre pasa a resolver a una de solo lectura y una
        // lectura vuelve a conectar: la conexión viva va ahora a la protegida.
        private async Task<HerramientasSsh> ReconectadaALaProtegidaAsync(Func<HerramientasSsh, Task>? antesDeCaer = null)
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "/etc/hostname");
            if (antesDeCaer is not null)
                await antesDeCaer(herramientas);
            _fabrica.Ultima!.Caer();
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.5");
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "/etc/hostname");
            _ = _fabrica.Conexiones.Should().Be(2);
            _ = _fabrica.Ultima!.DireccionRemota.Should().Be(IPAddress.Parse("10.0.0.5"));
            return herramientas;
        }

        // Una salida guardada con guardarSalida en la conexión escribible, antes de caer.
        private async Task GuardarUnaSalidaAsync(HerramientasSsh herramientas)
        {
            ResultadoComando guardado = await herramientas.EjecutarAsync("ventana.ejemplo", "echo hola", esperarSegundos: 10, guardarSalida: true).ComoComando();
            await _gestor!.BuscarPeticion(guardado.Id).Finalizacion.WaitAsync(Limite);
        }

        // El canal de control (todos los borrados de native_ssh por un canal exec) con la conexión rehecha a la protegida: no
        // envía el borrado y el error dice por qué.
        [Fact]
        public async Task CanalDeControl_ConLaConexionRehechaALaProtegida_NoEnviaElBorrado()
        {
            // Arrange
            _ = await ReconectadaALaProtegidaAsync();

            // Act
            Func<Task> borrar = () => _gestor!.ObtenerSesion("ventana.ejemplo").EjecutarExecControlAsync("command rm -f -- /tmp/x", TimeSpan.FromSeconds(5), CancellationToken.None);

            // Assert
            NativeSshException error = (await borrar.Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Be("No se ha enviado: la conexión de la sesión con ana@ventana.ejemplo:22 (a 10.0.0.5) va a un destino de solo lectura y native_ssh no borra nada en él, tampoco lo que dejó en el servidor.");
            _ = ComandosEnviados("rm -f --").Should().Be(0);
            _ = _fabrica.Conexiones.Should().Be(2, "tampoco vuelve a conectar");
        }

        // Lo mismo si no se puede comprobar (la entrada activada con ssh_set_readonly no se resuelve): no se borra.
        [Fact]
        public async Task CanalDeControl_SinPoderComprobarLaConexion_NoEnviaElBorrado()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false, isEnSesionConDnsFalso: true);
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "/etc/hostname");
            _ = _opciones!.SoloLecturaEnSesion.TryAnadir("fantasma.ejemplo", out _, "fantasma.ejemplo");

            // Act
            Func<Task> borrar = () => _gestor!.ObtenerSesion("ventana.ejemplo").EjecutarExecControlAsync("command rm -f -- /tmp/x", TimeSpan.FromSeconds(5), CancellationToken.None);

            // Assert
            NativeSshException error = (await borrar.Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Be("No se ha enviado: no se pudo comprobar si la conexión de la sesión con ana@ventana.ejemplo:22 (a 10.0.0.9) va a un destino de solo lectura y native_ssh no borra nada sin comprobarlo.");
            _ = ComandosEnviados("rm -f --").Should().Be(0);
        }

        // ssh_disconnect con salidas guardadas en la conexión escribible y la conexión rehecha a la protegida: no las borra
        // (el cierre borra por la conexión que haya, sin el canal de control) y la respuesta lo dice.
        [Fact]
        public async Task Disconnect_ConLaConexionRehechaALaProtegida_NoBorraLasSalidasGuardadas()
        {
            // Arrange
            HerramientasSsh herramientas = await ReconectadaALaProtegidaAsync(GuardarUnaSalidaAsync);

            // Act
            ResultadoAccion cierre = await herramientas.DesconectarAsync("ventana.ejemplo");

            // Assert
            _ = ComandosEnviados("rm -rf --").Should().Be(0);
            _ = cierre.Mensaje.Should().Contain("NO se han borrado del servidor los archivos de salida guardados con guardarSalida en esta sesión (hasta ").And.Contain(" creados): la conexión de la sesión va a un destino de solo lectura y native_ssh no borra nada en él. Siguen en /tmp/native_ssh-<usuario> del servidor en que se crearon");
        }

        // ssh_reset_shell (que borra por el canal de control) y después ssh_disconnect: ninguno de los dos borra
        // por la conexión a la protegida, y el cierre lo dice.
        [Fact]
        public async Task ResetYDisconnect_ConLaConexionRehechaALaProtegida_NoBorranLasSalidasGuardadas()
        {
            // Arrange
            HerramientasSsh herramientas = await ReconectadaALaProtegidaAsync(GuardarUnaSalidaAsync);

            // Act
            ResultadoAccion reset = herramientas.ReiniciarShell("ventana.ejemplo");
            ResultadoAccion cierre = await herramientas.DesconectarAsync("ventana.ejemplo");

            // Assert
            _ = reset.IsHecho.Should().BeTrue(reset.Mensaje);
            _ = ComandosEnviados("rm -rf --").Should().Be(0);
            _ = cierre.Mensaje.Should().Contain("NO se han borrado del servidor los archivos de salida guardados con guardarSalida en esta sesión");
        }

        // Dos ssh_reset_shell: el segundo dice por qué no se borraron las del primero.
        [Fact]
        public async Task DosResets_ConLaConexionRehechaALaProtegida_ElSegundoDiceQueNoSeBorraEnSoloLectura()
        {
            // Arrange
            HerramientasSsh herramientas = await ReconectadaALaProtegidaAsync(GuardarUnaSalidaAsync);
            _ = herramientas.ReiniciarShell("ventana.ejemplo");
            await _gestor!.ObtenerSesion("ventana.ejemplo").BorradosGuardadosEnCurso.WaitAsync(Limite);

            // Act
            ResultadoAccion segundo = herramientas.ReiniciarShell("ventana.ejemplo");

            // Assert
            _ = ComandosEnviados("rm -rf --").Should().Be(0);
            _ = segundo.Mensaje.Should().Contain("Ojo: el borrado del ssh_reset_shell anterior no se completó (la conexión de la sesión va a un destino de solo lectura, o no se pudo comprobar si va, y native_ssh no borra nada en él; si contienen datos sensibles, pídele al usuario que los borre)");
        }
    }
}

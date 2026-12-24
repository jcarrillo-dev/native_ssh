using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Sesion
{
    // ssh_status avisa, en la sesión, de que el servidor solo admite una sesión por conexión (MaxSessions 1, observado) cuando
    // native_ssh ve un canal rechazado con el shell de ssh_exec como única sesión ocupada; antes del primer rechazo no se sabe
    // y no dice nada, y tras ssh_disconnect (una conexión nueva) tampoco. Con MaxSessions 2 no aparece. Se mira el JSON tal
    // como lo recibe el cliente.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class UnaSesionPorConexionTests
    {
        internal const string Campo = "unaSesionPorConexion";

        // La línea de la sesión del destino en ssh_status (null si no la lleva o si no hay sesión).
        internal static string? LineaUnaSesion(HerramientasSsh herramientas)
        {
            string json = JsonSerializer.Serialize(herramientas.Estado(), ContextoJsonNativeSsh.OpcionesHerramientas.GetTypeInfo(typeof(ResultadoEstado)));
            using JsonDocument documento = JsonDocument.Parse(json);
            JsonElement[] sesiones = documento.RootElement.TryGetProperty("sesiones", out JsonElement s) ? [.. s.EnumerateArray()] : [];
            return sesiones.Select(x => x.TryGetProperty(Campo, out JsonElement linea) ? linea.GetString() : null).FirstOrDefault(x => x is not null);
        }

        private static async Task<string> MensajeDeFalloAsync<T>(Task<T> tarea)
        {
            try
            {
                _ = await tarea;
                return "sin error";
            }
            catch (NativeSshException ex)
            {
                return ex.Message;
            }
        }

        [Fact]
        public async Task MaxSessions1_LaLineaApareceTrasElPrimerRechazoConElShell_NoAntesNiTrasDesconectar()
        {
            // Arrange
            using SshdPropio sshd = new("MaxSessions 1");
            OpcionesNativeSsh opciones = sshd.Sshd.Opciones();
            await using GestorSesiones gestor = new(sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = sshd.Sshd.Destino.Clave;
            ResultadoComando shell = await herramientas.EjecutarAsync(destino, "echo shell", esperarSegundos: 20).ComoComando();
            string? antes = LineaUnaSesion(herramientas);

            // Act
            string rechazo = await MensajeDeFalloAsync(herramientas.LeerArchivoAsync(destino, "/etc/hostname"));
            string? tras = LineaUnaSesion(herramientas);
            string otroRechazo = await MensajeDeFalloAsync(herramientas.LeerArchivoAsync(destino, "/etc/hostname"));
            ResultadoAccion desconexion = await herramientas.DesconectarAsync(destino);
            string? trasDesconectar = LineaUnaSesion(herramientas);
            string lecturaNueva = await MensajeDeFalloAsync(herramientas.LeerArchivoAsync(destino, "/etc/hostname"));
            string? conexionNueva = LineaUnaSesion(herramientas);

            // Assert
            _ = shell.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = antes.Should().BeNull("antes del primer rechazo no se sabe");
            _ = rechazo.Should().Contain("MaxSessions 1").And.Contain("cierra el shell con ssh_reset_shell").And.NotContain("ssh_disconnect", "la receta es la de las transferencias: ssh_reset_shell");
            _ = tras.Should().NotBeNull().And.Contain("una sesión por conexión").And.Contain("observado").And.Contain("shell persistente")
                .And.Contain("las lecturas y las transferencias").And.Contain("ssh_reset_shell lo cierra").And.NotContain("ssh_disconnect");
            _ = otroRechazo.Should().Contain("MaxSessions 1", "las herramientas lo siguen intentando: un canal rechazado cuesta poco");
            _ = desconexion.IsHecho.Should().BeTrue();
            _ = trasDesconectar.Should().BeNull();
            _ = lecturaNueva.Should().Be("sin error");
            _ = conexionNueva.Should().BeNull("una conexión nueva no lo sabe hasta otro rechazo");
        }

        // La línea dice lo que pasa mientras el shell siga abierto: tras ssh_reset_shell se va (y la lectura funciona), y vuelve
        // cuando un comando abre el shell nuevo en la misma conexión.
        [Fact]
        public async Task MaxSessions1_LaLineaSeVaAlCerrarElShellYVuelveConElNuevo()
        {
            // Arrange
            using SshdPropio sshd = new("MaxSessions 1");
            OpcionesNativeSsh opciones = sshd.Sshd.Opciones();
            await using GestorSesiones gestor = new(sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = sshd.Sshd.Destino.Clave;
            _ = await herramientas.EjecutarAsync(destino, "echo shell", esperarSegundos: 20).ComoComando();
            string rechazo = await MensajeDeFalloAsync(herramientas.LeerArchivoAsync(destino, "/etc/hostname"));
            string? conElShell = LineaUnaSesion(herramientas);

            // Act
            ResultadoAccion reset = herramientas.ReiniciarShell(destino);
            string? trasElReset = LineaUnaSesion(herramientas);
            string lectura = await MensajeDeFalloAsync(herramientas.LeerArchivoAsync(destino, "/etc/hostname"));
            ResultadoComando otroShell = await herramientas.EjecutarAsync(destino, "echo otro", esperarSegundos: 20).ComoComando();
            string? conElShellNuevo = LineaUnaSesion(herramientas);

            // Assert
            _ = rechazo.Should().Contain("MaxSessions 1");
            _ = conElShell.Should().NotBeNull();
            _ = reset.IsHecho.Should().BeTrue();
            _ = trasElReset.Should().BeNull("el shell que ocupaba la sesión se cerró");
            _ = lectura.Should().Be("sin error");
            _ = otroShell.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = conElShellNuevo.Should().NotBeNull("la conexión es la misma y el shell vuelve a estar abierto");
        }

        [Fact]
        public async Task MaxSessions2_ConElShell_NoAparece()
        {
            // Arrange
            using SshdPropio sshd = new("MaxSessions 2");
            OpcionesNativeSsh opciones = sshd.Sshd.Opciones();
            await using GestorSesiones gestor = new(sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = sshd.Sshd.Destino.Clave;
            _ = await herramientas.EjecutarAsync(destino, "echo shell", esperarSegundos: 20).ComoComando();

            // Act
            string lectura = await MensajeDeFalloAsync(herramientas.LeerArchivoAsync(destino, "/etc/hostname"));

            // Assert
            _ = lectura.Should().Be("sin error");
            _ = LineaUnaSesion(herramientas).Should().BeNull();
        }
    }
}

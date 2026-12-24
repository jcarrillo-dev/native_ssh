using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Info
{
    // Un sondeo de ssh_info que falla en el servidor (sale con un código distinto de 0) es un error que da el código y lo que
    // el sondeo escribió en su salida de errores, no secciones inventadas. Lo de stderr va en Salida con «Error:» delante: el
    // falso lo escribe como el programa del canal exec, con sus marcas (con BytesErrores sería el shell de login sin el
    // programa, que es otro error).
    public sealed class InfoSondeoFallidoTests
    {
        [Fact]
        public async Task SondeoQueFallaEnElServidor_ElErrorDiceElCodigoYLoQueEscribio()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(comando => comando.Contains("v fin si", StringComparison.Ordinal)
                ? new RespuestaFalsa("Error: el sondeo falla en el servidor", 5)
                : new RespuestaFalsa("fin=c2k=\n"))
            { HuellaHost = "ssh-ed25519 SHA256:misma" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            // Act
            Func<Task> informar = () => herramientas.InformarHerramientaAsync("ana@srv", herramienta: "ssh_search");

            // Assert
            _ = (await informar.Should().ThrowAsync<NativeSshException>()).Which.Message.Should()
                .StartWith("El sondeo de ssh_info falló en el servidor (código 5): «").And.Contain("el sondeo falla en el servidor");
        }

        // Sin la línea de fin de stderr, a lo que escribió el sondeo pudo faltarle el final: la cita termina en « […]», que es de
        // native_ssh y va fuera de las comillas del texto del servidor, entera aunque ese texto se acote (200 caracteres).
        [Fact]
        public async Task SondeoQueFallaConElStderrIncompleto_LaMarcaVaFueraDeLaCitaYEntera()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            string largo = "Error: " + new string('x', 300);
            FabricaFalsa fabrica = new(comando => comando.Contains("v fin si", StringComparison.Ordinal)
                ? new RespuestaFalsa(largo, 5, IsSinFinErrores: true)
                : new RespuestaFalsa("fin=c2k=\n"))
            { HuellaHost = "ssh-ed25519 SHA256:misma" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            // Act
            Func<Task> informar = () => herramientas.InformarHerramientaAsync("ana@srv", herramienta: "ssh_search");

            // Assert
            _ = (await informar.Should().ThrowAsync<NativeSshException>()).Which.Message.Should()
                .StartWith("El sondeo de ssh_info falló en el servidor (código 5): «Error: xxx").And.EndWith("…» […].");
        }
    }
}

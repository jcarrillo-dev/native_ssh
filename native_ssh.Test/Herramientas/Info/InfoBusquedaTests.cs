using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Info
{
    // Lo que ssh_info dice de los binarios según el motor de ssh_search: con rg y el grep de GNU, qué es un binario, qué puede faltar
    // de él y que la respuesta nombra los que casan; busybox los busca como texto.
    public sealed class InfoBusquedaTests
    {
        [Theory]
        [InlineData("rg")]
        [InlineData("P")]
        [InlineData("E")]
        [InlineData("busybox")]
        public async Task ConCadaMotor_DiceQueHaceConLosBinarios(string motor)
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            string sondeo = $"motor={Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(motor))}\nfin=c2k=\n";
            FabricaFalsa fabrica = new(comando => new RespuestaFalsa(comando.Contains("v fin si", StringComparison.Ordinal) ? sondeo : "ok\n"));
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            // Act
            string info = await herramientas.InformarHerramientaAsync("ana@srv", herramienta: "ssh_search");

            // Assert
            _ = motor == "busybox"
                ? info.Should().Contain("los binarios solo se omiten por extensión, los demás se buscan como texto.")
                : info.Should().Contain("; de un binario (un archivo con un byte NUL) pueden faltar líneas, y la respuesta nombra los que casan.").And.NotContain("omite los binarios");
        }
    }
}

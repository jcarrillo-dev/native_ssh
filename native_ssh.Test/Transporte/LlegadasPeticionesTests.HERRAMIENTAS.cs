using System.Linq;
using System.Reflection;
using FluentAssertions;
using ModelContextProtocol.Server;
using NativeSsh.Herramientas;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // La lista de LlegadasPeticiones.HerramientasDeNativeSsh es la de las herramientas registradas (sus [McpServerTool], las de
    // tools/list): una que faltara contaría como una herramienta que no existe, y detrás de cada llamada suya fallaría lo que
    // espera a un cambio de estado; una de más dejaría pasar una errata con ese nombre.
    public sealed partial class LlegadasPeticionesTests
    {
        [Fact]
        public void HerramientasDeNativeSsh_SonLasRegistradas()
        {
            // Arrange
            string[] registradas = [.. typeof(HerramientasSsh).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static).Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name).OfType<string>()];

            // Act & Assert
            _ = registradas.Should().NotBeEmpty();
            _ = LlegadasPeticiones.HerramientasDeNativeSsh.Should().BeEquivalentTo(registradas);
            _ = LlegadasPeticiones.IsHerramientaDeNativeSsh("ssh_set_read_only").Should().BeFalse();
        }
    }
}

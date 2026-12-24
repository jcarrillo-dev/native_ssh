using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Arranque
{
    // En Linux, NATIVE_SSH_SOLO_LECTURA resuelve los nombres en un proceso hijo, el propio binario en su modo interno
    // (ResolutorEnProceso), con el entorno vaciado. Lanzado como lo lanza un cliente MCP (el ejecutable, no 'dotnet'), el
    // binario sin AOT de 'dotnet build' necesita DOTNET_ROOT para encontrar .NET (sin .NET en su sitio de siempre, el hijo
    // salía con 131 y la escritura se rechazaba como si el DNS fallara). Con el AOT (NATIVE_SSH_BINARIO), lo mismo sin
    // necesitarlo. El nombre no existe (.invalid): el rechazo es el del DNS, no el de un proceso de resolución que falló.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ResolucionEnProcesoBinarioTests
    {
        [Fact]
        public async Task NombreQueNoExiste_ElHijoResuelveYElRechazoEsElDelDns()
        {
            // Arrange
            const string Nombre = "nombre-sin-resolver.native-ssh.invalid";
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string> { [DestinosSoloLectura.Variable] = "10.0.0.5" });

            // Act
            (bool isError, string texto) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = $"ana@{Nombre}:1", ["comando"] = "true" });

            // Assert
            _ = isError.Should().BeTrue();
            _ = texto.Should().Contain($"no se pudo comprobar si es de solo lectura (no se resolvió {Nombre});", "el hijo resolvió y el nombre no existe: sin otra causa")
                .And.Contain("pasará cuando el nombre se resuelva (DNS o /etc/hosts)");
        }
    }
}

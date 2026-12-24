using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Arranque
{
    // SEC, punto 3, por el binario: un known_hosts que otros pueden modificar sale en ssh_status ('avisosSeguridad'), sin
    // haber conectado a nada, y en el log; con 0600, no.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class AvisosSeguridadEstadoTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_avisos_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        [Theory]
        [InlineData(0x1B6, true)]
        [InlineData(0x180, false)]
        public async Task KnownHostsAbierto_SaleEnSshStatus(int modo, bool isAviso)
        {
            // Arrange
            string ruta = Path.Combine(_directorio, "known_hosts");
            File.WriteAllText(ruta, string.Empty);
            File.SetUnixFileMode(ruta, (UnixFileMode)modo);
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string> { ["NATIVE_SSH_DIRECTORIO_SSH"] = _directorio });

            // Act
            (bool isError, string estado) = await cliente.LlamarAsync("ssh_status", []);
            JsonNode? avisos = JsonNode.Parse(estado)!["avisosSeguridad"];

            // Assert
            _ = isError.Should().BeFalse();
            _ = (avisos?.ToJsonString() ?? string.Empty).Contains($"El known_hosts {ruta} lo pueden modificar otros usuarios (permisos 0666)", StringComparison.Ordinal).Should().Be(isAviso, estado);
            if (!isAviso)
                _ = avisos.Should().BeNull();
        }
    }
}

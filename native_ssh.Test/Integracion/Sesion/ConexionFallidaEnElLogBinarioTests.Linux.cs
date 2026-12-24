using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Por el binario: con NATIVE_SSH_NIVEL_LOG=Debug, un intento de conexión que falla (aquí, un puerto que la rechaza) deja en
    // stderr la línea del EventId 15 con los tipos de la excepción y de las de dentro (y el código de un fallo de socket), y sin
    // su mensaje («Connection refused» es lo que dice el sistema; un servidor podría decir cualquier cosa); con el nivel de serie
    // (Information), no sale. Con el
    // binario publicado (NATIVE_SSH_BINARIO), lo mismo: es lo que dice por qué se retuvo una conexión sin la traza interna.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed partial class ConexionFallidaEnElLogBinarioTests : IDisposable
    {
        private readonly SshdPropio _sshd = new(string.Empty);

        [GeneratedRegex(@"^Falló la conexión con [^ ]+@127\.0\.0\.1:1: [A-Za-z]+Exception(\([A-Za-z]+\))?( ← [A-Za-z]+Exception(\([A-Za-z]+\))?)*\.$")]
        private static partial Regex LineaConTipos();

        public void Dispose() => _sshd.Dispose();

        [Theory]
        [InlineData("Debug", true)]
        [InlineData(null, false)]
        public async Task PuertoQueRechaza_ConNivelDebug_ElLogDiceLosTiposSinElMensaje(string? nivel, bool isEsperada)
        {
            // Arrange
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
            };
            if (nivel is not null)
                entorno["NATIVE_SSH_NIVEL_LOG"] = nivel;
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            string destino = $"{_sshd.Sshd.Usuario}@127.0.0.1:1";

            // Act
            (_, string respuesta) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "true", ["esperarSegundos"] = 10 });
            string errores = await cliente.TerminarAsync();

            // Assert
            string[] lineas = errores.Split('\n');
            string[] deLaConexion = [.. lineas.Select((linea, i) => (linea, i)).Where(l => l.linea.Contains("NativeSsh.Sesion[15]", StringComparison.Ordinal) && l.i + 1 < lineas.Length).Select(l => lineas[l.i + 1].Trim())];
            _ = respuesta.Should().Contain("No se pudo conectar", "precondición: la conexión falló");
            if (isEsperada)
                _ = deLaConexion.Should().ContainSingle().Which.Should().MatchRegex(LineaConTipos().ToString(), $"solo los tipos, sin el mensaje: {errores}").And.NotContainAny("refused", "rechaz");
            else
                _ = deLaConexion.Should().BeEmpty($"con el nivel de serie no sale: {errores}");
        }
    }
}

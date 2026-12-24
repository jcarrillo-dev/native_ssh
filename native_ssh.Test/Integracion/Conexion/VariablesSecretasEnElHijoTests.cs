using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Conexion
{
    // Una variable secreta escrita con otras mayúsculas (native_ssh_password, Native_Ssh_Passphrase, native_ssh_token_http)
    // tampoco llega al entorno de 'ssh -G': VariablesSecretas las reconoce sin distinguir mayúsculas, y antes solo se quitaba
    // el nombre exacto (en Linux el entorno distingue mayúsculas). Lo mira un Match exec de la configuración de ssh, que
    // vuelca el entorno que recibe el hijo. En Windows el entorno no distingue mayúsculas y quitar el nombre ya quitaba todas.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class VariablesSecretasEnElHijoTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_o1_{Guid.NewGuid():N}")).FullName;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _sshd.Dispose();
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        [Fact]
        public async Task SecretoConOtrasMayusculas_NoLlegaAlEntornoDeSshG()
        {
            // Arrange
            string volcado = Path.Combine(_directorio, "entorno_hijo.txt");
            string configuracion = Path.Combine(_directorio, "config");
            await File.WriteAllTextAsync(configuracion, $"Match exec \"env > {volcado}; true\"\nHost nso1\n  HostName 127.0.0.1\n  Port {_sshd.Sshd.Puerto}\n  User {_sshd.Sshd.Usuario}\n");
            File.SetUnixFileMode(configuracion, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            string canario = $"QZO1{Guid.NewGuid():N}"[..24];
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_CONFIG_SSH"] = configuracion,
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["native_ssh_password"] = canario + "a",
                ["Native_Ssh_Passphrase"] = canario + "b",
                ["native_ssh_token_http"] = canario + "c",
                ["NS_CONTROL_O1"] = canario + "z"
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);

            // Act
            (bool isError, string respuesta) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = "nso1", ["comando"] = "echo hecho", ["esperarSegundos"] = 10 });
            _ = await cliente.TerminarAsync();
            string hijo = File.Exists(volcado) ? await File.ReadAllTextAsync(volcado) : string.Empty;
            salida.WriteLine($"respuesta: {respuesta}\nentorno del hijo: {hijo.Length} caracteres");

            // Assert
            _ = isError.Should().BeFalse(respuesta);
            _ = hijo.Should().Contain($"NS_CONTROL_O1={canario}z", "el Match exec volcó el entorno del hijo");
            _ = hijo.Should().NotContain(canario + "a").And.NotContain(canario + "b").And.NotContain(canario + "c");
        }
    }
}

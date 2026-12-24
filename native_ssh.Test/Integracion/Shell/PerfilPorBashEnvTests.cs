using System.Diagnostics;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Shell
{
    // Un perfil puesto con 'SetEnv BASH_ENV' en el sshd local de las pruebas se lee una vez por canal exec, como ~/.bashrc en un
    // servidor real: el ForceCommand de pruebas/sshd-local.sh es un script de sh, que no lo lee, y después hace
    // 'exec /bin/bash -c "$SSH_ORIGINAL_COMMAND"', que sí (el programa de native_ssh ya no, con --posix y sin BASH_ENV). Un
    // perfil que no es idempotente, como 'exec 3>&1 1>&2 2>&3' (cruzar stdout y stderr), da aquí lo mismo que en los contenedores
    // (ContenedorSudoTests.PERFILCRUZADO). sshd lanza el ForceCommand con el shell de usuario: si ese shell es bash, lee BASH_ENV
    // una vez más antes del script, así que estas pruebas exigen un usuario con otro shell y lo dicen si no lo tiene.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class PerfilPorBashEnvTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_bashenv_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;

        public void Dispose()
        {
            _sshd?.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        private async Task<(ClienteMcpBinario Cliente, string Destino)> IniciarAsync(string perfil)
        {
            string? motivo = MotivoShellDeUsuario(LineaPasswd());
            if (motivo is not null)
                throw new Xunit.Sdk.XunitException(motivo);

            string rutaPerfil = Path.Combine(_directorio, "perfil.sh");
            await File.WriteAllTextAsync(rutaPerfil, perfil + "\n");
            _sshd = new SshdPropio($"SetEnv BASH_ENV={rutaPerfil}");
            ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
            });
            return (cliente, _sshd.Sshd.Destino.Clave);
        }

        [Fact]
        public async Task BashEnvEnElSshdLocal_SeLeeUnaVezPorCanalExec()
        {
            // Arrange
            string registro = Path.Combine(_directorio, "lecturas.log");
            (ClienteMcpBinario cliente, string destino) = await IniciarAsync($"echo \"$$\" >> '{registro}'");
            string archivo = Path.Combine(_directorio, "datos.txt");
            await File.WriteAllTextAsync(archivo, "linea1\n");

            // Act
            await using (cliente)
            {
                (bool isError, string texto) = await cliente.LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = destino, ["ruta"] = archivo });
                _ = isError.Should().BeFalse(texto);
            }

            // Assert: cada proceso (el del ForceCommand, que hace exec de bash -c sin cambiar de pid) lo lee una vez.
            string[] lecturas = await File.ReadAllLinesAsync(registro);
            _ = lecturas.Should().NotBeEmpty();
            _ = lecturas.GroupBy(l => l, StringComparer.Ordinal).Should().OnlyContain(g => g.Count() == 1, string.Join(' ', lecturas));
        }

        [Fact]
        public async Task PerfilQueCruzaLasSalidasLeidoUnaVez_ErrorDeMezclaSinCitarElContenido()
        {
            // Arrange: como ~/.bashrc en un servidor real (y en ContenedorSudoTests.PERFILCRUZADO).
            (ClienteMcpBinario cliente, string destino) = await IniciarAsync("exec 3>&1 1>&2 2>&3");
            await File.WriteAllTextAsync(Path.Combine(_directorio, "datos.txt"), "contenido-secreto-1\ncontenido-secreto-2\n");
            string[] resultados;

            // Act
            await using (cliente)
                resultados =
                [
                    Intento(await cliente.LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = destino, ["ruta"] = Path.Combine(_directorio, "datos.txt") })),
                    Intento(await cliente.LlamarAsync("ssh_search", new JsonObject { ["destino"] = destino, ["patron"] = "contenido", ["ruta"] = _directorio })),
                    Intento(await cliente.LlamarAsync("ssh_find", new JsonObject { ["destino"] = destino, ["patron"] = "*.txt", ["ruta"] = _directorio }))
                ];

            // Assert
            _ = resultados.Should().OnlyContain(r => r.StartsWith("ERROR: ", StringComparison.Ordinal) && r.Contains("mezcla los errores") && !r.Contains("contenido-secreto") && !r.Contains("__NS_"), string.Join("\n--\n", resultados));
        }

        private static string LineaPasswd()
        {
            using Process getent = Process.Start(new ProcessStartInfo("getent", ["passwd", Environment.UserName]) { RedirectStandardOutput = true })!;
            string linea = getent.StandardOutput.ReadToEnd();
            getent.WaitForExit();
            return linea;
        }

        // Por qué este usuario no puede ejecutar estas pruebas; null si puede.
        internal static string? MotivoShellDeUsuario(string lineaPasswd) =>
            Path.GetFileName(lineaPasswd.TrimEnd().Split(':')[^1]) == "bash"
                ? "Estas pruebas requieren un shell de usuario que no sea bash: sshd lanza el ForceCommand con él y bash leería BASH_ENV una vez más (docs/pruebas.md)."
                : null;

        [Theory]
        [InlineData("u:x:1000:1000::/home/u:/bin/bash\n", true)]
        [InlineData("u:x:1000:1000::/home/u:/usr/bin/fish\n", false)]
        [InlineData("u:x:1000:1000::/home/u:/bin/sh\n", false)]
        public void MotivoShellDeUsuario_SoloConBash(string linea, bool isRechazado)
            => (MotivoShellDeUsuario(linea) is not null).Should().Be(isRechazado);

        private static string Intento((bool IsError, string Texto) resultado) => resultado.IsError ? "ERROR: " + resultado.Texto : resultado.Texto;
    }
}

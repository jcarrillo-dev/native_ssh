using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // Por el binario, de punta a punta, en la respuesta y en el log: lo último que escribe el perfil del servidor, citado en un
    // error, medido con sondas, como prueba permanente.
    // - El perfil de los canales exec (el BASH_ENV que lee su 'bash -c') escribe una última línea con un retorno de carro, un
    //   separador de línea, una secuencia ANSI y un C1, y sale antes de la orden de native_ssh: ssh_read_file y ssh_list_dir la
    //   citan escapada (DescribirShellSinPrograma).
    // - El login (~/.bash_profile) escribe una línea con un separador de línea y uno de párrafo y sale durante la
    //   inicialización: ssh_write_file, ssh_set_cwd y ssh_replace_file_content la citan sin ellos (RespuestaSinBash.Limpiar).
    // En el log ninguna línea lleva esos caracteres crudos (sin contar la traza interna de Debug, que no existe en Release).
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class PerfilDelServidorEnErroresBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_perfilbinario_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_cliente is not null)
                    await _cliente.DisposeAsync();
                _sshd?.Dispose();
            }
            finally
            {
                Directory.Delete(_directorio, recursive: true);
            }
        }

        [Fact]
        public async Task PerfilDeLosCanalesQueSale_LoUltimoQueEscribioSaleEscapado_EnLaRespuestaYEnElLog()
        {
            // Arrange
            string perfil = Path.Combine(_directorio, "perfil.sh");
            await File.WriteAllTextAsync(perfil, "printf 'perfil x\\rwarn: NativeSsh.FalsoCR[998] retorno\\342\\200\\250warn: NativeSsh.FalsoLS[996] separador\\033[2K\\033[1Gwarn: NativeSsh.FalsoESC[997] ansi\\302\\205warn: NativeSsh.FalsoNEL[995] c1\\n' >&2\nexit 1\n");
            string archivo = Path.Combine(_directorio, "x.txt");
            await File.WriteAllTextAsync(archivo, "hola\n");
            _sshd = new SshdPropio($"SetEnv BASH_ENV={perfil}");
            _cliente = await ClienteMcpBinario.IniciarAsync(Entorno(_sshd));
            string destino = _sshd.Sshd.Destino.Clave;

            // Act
            (bool isErrorLectura, string lectura) = await _cliente.LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = destino, ["ruta"] = archivo });
            (bool isErrorListado, string listado) = await _cliente.LlamarAsync("ssh_list_dir", new JsonObject { ["destino"] = destino, ["ruta"] = _directorio });
            string log = await _cliente.TerminarAsync();

            // Assert
            salida.WriteLine($"ssh_read_file: {lectura}\nssh_list_dir: {listado}");
            const string Escapado = "perfil x\\rwarn: NativeSsh.FalsoCR[998] retorno\\u2028warn: NativeSsh.FalsoLS[996] separador\\u001B[2K\\u001B[1Gwarn: NativeSsh.FalsoESC[997] ansi\\u0085warn: NativeSsh.FalsoNEL[995] c1";
            using (new AssertionScope())
            {
                _ = isErrorLectura.Should().BeTrue(lectura);
                _ = isErrorListado.Should().BeTrue(listado);
                foreach (string respuesta in new[] { lectura, listado })
                {
                    _ = respuesta.Should().Contain("terminó antes de ejecutar la orden de native_ssh").And.Contain(Escapado);
                    AfirmarSinCrudos(respuesta);
                }

                AfirmarLogSinCrudos(log);
            }
        }

        [Fact]
        public async Task LoginQueSaleEnLaInicializacion_LoUltimoQueEscribioSaleSinSeparadores_EnLaRespuestaYEnElLog()
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            await File.WriteAllTextAsync(Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile"), "printf 'perfil del login\\342\\200\\250warn: NativeSsh.FalsoLS[996] separador del login\\342\\200\\251warn: NativeSsh.FalsoPS[994] parrafo\\n'\nexit 3\n");
            string archivo = Path.Combine(_directorio, "f.txt");
            await File.WriteAllTextAsync(archivo, "hola\n");
            _cliente = await ClienteMcpBinario.IniciarAsync(Entorno(_sshd));
            string destino = _sshd.Sshd.Destino.Clave;

            // Act
            (bool _, string escritura) = await _cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = destino, ["ruta"] = Path.Combine(_directorio, "nuevo.txt"), ["contenido"] = "x\n" });
            (bool _, string directorio) = await _cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = destino, ["ruta"] = _directorio });
            (bool _, string reemplazo) = await _cliente.LlamarAsync("ssh_replace_file_content", new JsonObject { ["destino"] = destino, ["ruta"] = archivo, ["targetContent"] = "hola", ["replacementContent"] = "adios" });
            string log = await _cliente.TerminarAsync();

            // Assert
            salida.WriteLine($"ssh_write_file: {escritura}\nssh_set_cwd: {directorio}\nssh_replace_file_content: {reemplazo}");
            using (new AssertionScope())
            {
                foreach (string respuesta in new[] { escritura, directorio, reemplazo })
                {
                    _ = respuesta.Should().Contain("lo último que escribió: «perfil del loginwarn: NativeSsh.FalsoLS[996] separador del loginwarn: NativeSsh.FalsoPS[994] parrafo»");
                    AfirmarSinCrudos(respuesta);
                }

                AfirmarLogSinCrudos(log);
            }
        }

        private Dictionary<string, string> Entorno(SshdPropio sshd) => new()
        {
            ["NATIVE_SSH_DIRECTORIO_SSH"] = sshd.Sshd.DirectorioEstado,
            ["NATIVE_SSH_IDENTIDADES"] = sshd.Sshd.RutaClave,
            ["NATIVE_SSH_BANDEJA"] = Path.Combine(_directorio, "bandeja")
        };

        private static void AfirmarSinCrudos(string texto) =>
            _ = texto.Should().NotContain("\r").And.NotContain("\u001b").And.NotContain("\u0085").And.NotContain("\u2028").And.NotContain("\u2029");

        // El log del binario, sin la traza interna de Debug: ni esos caracteres crudos ni una línea falsa al principio de una
        // línea.
        private static void AfirmarLogSinCrudos(string log)
        {
            string[] lineas = [.. log.Split('\n').Where(static l => !l.Contains("[DEBUG-INTERNAL]", StringComparison.Ordinal))];
            string sinTraza = string.Join('\n', lineas);
            AfirmarSinCrudos(sinTraza);
            _ = lineas.Should().NotContain(static l => l.StartsWith("warn: NativeSsh.Falso", StringComparison.Ordinal));
        }
    }
}

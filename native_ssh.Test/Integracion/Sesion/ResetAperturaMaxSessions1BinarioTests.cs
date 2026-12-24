using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Por el binario, con un sshd con MaxSessions 1: un ssh_exec que se corta mientras su shell se abre (aquí, con el sshd de
    // la conexión detenido) deja la apertura en curso; cuando el servidor responde, ese canal ocupa la única sesión sin que
    // ningún comando lo recoja, y las lecturas se rechazan. La receta (ssh_reset_shell y después la lectura) la libera.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed partial class ResetAperturaMaxSessions1BinarioTests : IAsyncLifetime
    {
        private static readonly TimeSpan EsperaMaxima = TimeSpan.FromSeconds(30);
        private readonly SshdPropio _sshd = new("MaxSessions 1");
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_resetaper_{Guid.NewGuid():N}")).FullName;
        private ClienteMcpBinario? _cliente;

        public async Task InitializeAsync() => _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
        {
            ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
            ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
        });

        public async Task DisposeAsync()
        {
            try
            {
                if (_cliente is not null)
                    await _cliente.DisposeAsync();
            }
            finally
            {
                _sshd.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private string Destino => $"{Environment.UserName}@127.0.0.1:{_sshd.Sshd.Puerto}";

        [GeneratedRegex("\"id\":\"(?<id>[0-9a-f]{32})\"")]
        private static partial Regex RegexId();

        private Task<(bool IsError, string Texto)> LeerAsync(string ruta) =>
            _cliente!.LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = Destino, ["ruta"] = ruta });

        [Fact]
        public async Task ConUnaAperturaDelShellSinRecoger_ElResetLiberaLaSesionParaLaLectura()
        {
            // Arrange: la conexión, abierta por una lectura (sin shell: la única sesión está libre).
            string archivo = Path.Combine(_directorio, "leer.txt");
            await File.WriteAllTextAsync(archivo, "contenido_de_prueba\n");
            (bool isErrorInicial, string inicial) = await LeerAsync(archivo);
            _ = isErrorInicial.Should().BeFalse(inicial);
            string[] propios = _sshd.Sshd.ProcesosDeConexion();
            _ = propios.Should().NotBeEmpty();
            string exec;
            string cancelacion;
            try
            {
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', propios)}");
                (_, exec) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = Destino, ["comando"] = "echo hola", ["esperarSegundos"] = 0 });
                string id = RegexId().Match(exec).Groups["id"].Value;
                _ = id.Should().NotBeEmpty(exec);
                (_, cancelacion) = await _cliente.LlamarAsync("ssh_cancel", new JsonObject { ["id"] = id });
            }
            finally
            {
                _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', propios)}");
            }

            // La apertura, ya respondida, ocupa la única sesión: las lecturas se rechazan (se espera a que pase, sin pausas fijas).
            string rechazo = string.Empty;
            Stopwatch reloj = Stopwatch.StartNew();
            while (reloj.Elapsed < EsperaMaxima)
            {
                (bool isError, string texto) = await LeerAsync(archivo);
                if (isError && texto.Contains("MaxSessions", StringComparison.Ordinal))
                {
                    rechazo = texto;
                    break;
                }
            }

            // Act
            (bool isErrorReset, string reset) = await _cliente.LlamarAsync("ssh_reset_shell", new JsonObject { ["destino"] = Destino, ["vaciarCola"] = true });
            (bool isErrorLectura, string lectura) = await LeerAsync(archivo);

            // Assert
            string visto = $"exec='{exec}' cancelación='{cancelacion}' rechazo='{rechazo}' reset='{reset}' lectura='{lectura}'";
            _ = rechazo.Should().NotBeEmpty("la apertura sin recoger llega a ocupar la sesión: " + visto);
            _ = isErrorReset.Should().BeFalse(visto);
            _ = isErrorLectura.Should().BeFalse("tras ssh_reset_shell la sesión está libre para la lectura: " + visto);
            _ = lectura.Should().Contain("contenido_de_prueba", visto);
        }
    }
}

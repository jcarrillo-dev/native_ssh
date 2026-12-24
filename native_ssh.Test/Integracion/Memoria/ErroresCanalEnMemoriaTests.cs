using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Seguridad;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Memoria
{
    // La salida de errores de un canal exec se tapa en bytes, sin pasar por un string (docs/seguridad.md, «Secretos en
    // memoria»), también con el secreto partido por una secuencia de escape: por el binario, ssh_logs de systemd con un
    // journalctl falso (en el PATH del sshd propio) que escribe en stderr el secreto partido por un color y sale con 1; sus dos
    // trozos los dejó en dos archivos el shell con el secreto que leyó, sin que vaya en ningún comando. La respuesta lo trae como
    // la marca, y tras ssh_disconnect y otras 20 llamadas no queda en /proc/<pid>/mem ninguna forma del secreto ni de sus dos
    // trozos. No distingue si el secreto partido se tapó antes de pasar a un string: esa copia es basura de corta vida y el
    // recolector ya ha reutilizado su memoria cuando se mira. Fija que no quede ninguna copia duradera.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ErroresCanalEnMemoriaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_mem_err_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;

        public Task InitializeAsync()
        {
            string bin = Directory.CreateDirectory(Path.Combine(_directorio, "bin")).FullName;
            string journalctl = Path.Combine(bin, "journalctl");
            File.WriteAllText(journalctl, $"#!/bin/sh\nprintf 'fallo: %s\\033[0m%s fin\\n' \"$(cat '{_directorio}/delante')\" \"$(cat '{_directorio}/detras')\" >&2\nexit 1\n");
            ArchivoEjecutable.Reinstalar(journalctl, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            _sshd = new SshdPropio($"SetEnv PATH={bin}:/usr/bin:/bin");
            return Task.CompletedTask;
        }

        public Task DisposeAsync()
        {
            _sshd?.Dispose();
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        [Fact]
        public async Task SecretoPartidoEnElStderrDeUnCanal_TrasDesconectarNoQuedaEnMemoria()
        {
            // Arrange
            string secreto = $"QZERR{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string delante = secreto[..9];
            string detras = secreto[9..];
            string destino = _sshd!.Sshd.Destino.Clave;
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1"
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            string crear = $"echo listo; read -r x; printf %s \"${{x:0:9}}\" > '{_directorio}/delante'; printf %s \"${{x:9}}\" > '{_directorio}/detras'; unset x; echo hecho";
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = crear, ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo", TimeSpan.FromSeconds(60));
            (bool isErrorEntrada, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });

            // Act
            (bool _, string busqueda) = await cliente.LlamarAsync("ssh_logs", new JsonObject { ["destino"] = destino, ["fuente"] = "systemd", ["nombre"] = "ns_unidad_mem" });
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            (bool isErrorDesconexion, string desconexion) = await cliente.LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = destino });
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> secretoTras = EscanerMemoria.Buscar(cliente.Pid, secreto);
            List<string> delanteTras = EscanerMemoria.Buscar(cliente.Pid, delante);
            List<string> detrasTras = EscanerMemoria.Buscar(cliente.Pid, detras);
            salida.WriteLine($"ssh_logs: {busqueda}");
            foreach (string aparicion in secretoTras.Concat(delanteTras).Concat(detrasTras))
                salida.WriteLine($"tras ssh_disconnect: {aparicion}");

            // Assert
            _ = isErrorEntrada.Should().BeFalse(entrada);
            _ = entrada.Should().Contain("hecho", "el shell dejó los dos trozos del secreto en sus archivos");
            _ = busqueda.Should().Contain(TapadoSecretos.Marca, "el error cita el stderr de journalctl, tapado").And.NotContain(delante).And.NotContain(detras);
            _ = isErrorDesconexion.Should().BeFalse(desconexion);
            _ = secretoTras.Should().BeEmpty("la salida de errores se tapa en bytes, sin pasar por un string");
            _ = delanteTras.Should().BeEmpty("tampoco el trozo de delante de la secuencia");
            _ = detrasTras.Should().BeEmpty("ni el de detrás");
        }
    }
}

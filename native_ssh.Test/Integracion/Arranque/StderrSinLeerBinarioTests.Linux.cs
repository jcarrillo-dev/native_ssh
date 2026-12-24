using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Arranque
{
    // Por el binario y stdio, con un stderr que el cliente no vacía (lo deja en un tubo que no lee): las respuestas siguen
    // saliendo, porque el log no las bloquea ni comparte candado con ellas; lo que no cabe se descarta y, cuando el cliente
    // vuelve a leer stderr, se dice cuánto. Antes, en cuanto el log llenaba el tubo (unos 64 KiB), la respuesta siguiente no
    // llegaba hasta que el cliente leía stderr: .NET escribe stdout y stderr de consola bajo el mismo candado y la cola del log
    // espera cuando se llena. Se pasa con el binario de Debug, con la traza interna en stderr (NATIVE_SSH_TRAZA_INTERNA vacía,
    // que escribe en él por el mismo camino), y con el de Release.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed partial class StderrSinLeerBinarioTests(ITestOutputHelper salida)
    {
        // Las llamadas: su log (cada una deja varias líneas, más con la traza) pasa de sobra del tubo y de lo que native_ssh guarda
        // para cuando se lea, también en Release, así que algo se descarta.
        private const int Llamadas = 2000;

        // Llamadas seguidas con log sin que crezca lo que hay en el tubo de stderr: el log está parado esperando a poder escribir.
        // No vale mirar si el tubo está lleno: con entradas de más de una página, uno parado puede tener bastante sitio libre
        // (Linux junta una escritura con la página anterior solo si cabe en ella; medido: 59646 de 65536 bytes).
        private const int LlamadasSinCrecer = 20;

        [GeneratedRegex("native_ssh: se descartaron (?<n>[0-9]+) entradas del log")]
        private static partial Regex RegexDescarte();

        [Fact]
        public async Task StderrQueNadieLee_LasRespuestasSiguen_YElDescarteSeDiceAlLeerlo()
        {
            // Arrange: sin servidor (el puerto 1 de loopback rechaza la conexión al momento: cada llamada falla enseguida y deja
            // su log).
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string> { ["NATIVE_SSH_TRAZA_INTERNA"] = string.Empty }, isSinLeerErrores: true);
            int respondidas = 0;
            int sinCrecer = 0;
            int maxSinCrecer = 0;
            int anterior = -1;

            // Act
            for (; respondidas < Llamadas; respondidas++)
            {
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = "nadie@127.0.0.1:1", ["comando"] = "true" }, TimeSpan.FromSeconds(10));
                int ahora = cliente.TuboStderr().Bytes;
                sinCrecer = ahora == anterior ? sinCrecer + 1 : 0;
                maxSinCrecer = Math.Max(maxSinCrecer, sinCrecer);
                anterior = ahora;
            }

            (int bytes, int capacidad) = cliente.TuboStderr();
            cliente.EmpezarALeerErrores();
            await EsperasPrueba.EsperarHastaAsync(() => RegexDescarte().IsMatch(cliente.ErroresLeidos), TimeSpan.FromSeconds(30));
            string errores = cliente.ErroresLeidos;
            _ = await cliente.TerminarAsync();

            // Assert
            Match aviso = RegexDescarte().Match(errores);
            salida.WriteLine($"RESULTADO stderr_sin_leer: respondidas={respondidas} tubo_stderr={bytes}/{capacidad} llamadas_sin_crecer={maxSinCrecer} aviso='{aviso.Value}' leidos={errores.Length}");
            _ = respondidas.Should().Be(Llamadas);
            _ = maxSinCrecer.Should().BeGreaterThanOrEqualTo(LlamadasSinCrecer, "el log se quedó parado en el tubo de stderr que nadie leía, y las respuestas siguieron");
            _ = int.Parse(aviso.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture).Should().BePositive("lo que no cupo se descartó y se dice");
        }
    }
}

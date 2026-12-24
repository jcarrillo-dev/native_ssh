using System.Linq;
using System.Text.Json.Nodes;
using FluentAssertions;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Lo que depende de un ssh_set_cwd que falla dentro de su herramienta, con un mensaje de varios MiB, no corre en el
    // directorio anterior: su línea empezó a llegar con el ssh_set_cwd en curso, aunque termine de llegar (y de anotarse, tras su
    // volcado a la bandeja) después de que ese ssh_set_cwd falle. Con el directorio fijado en dir_a, en un solo envío: A, un
    // ssh_set_cwd a un directorio que no existe, y B, una escritura con ruta relativa de 16 MiB. Medido antes de contar cada
    // línea desde su primer byte: B escribía en dir_a 8 de 8 (16 MiB) y 6 de 6 (48 MiB).
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests
    {
        [Fact]
        public async Task SetCwdQueFallaYEscrituraRelativaDe16MiB_LaEscrituraNoCaeEnElDirectorioAnterior()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string home = await HomeAsync(e);
            string dirA = $"{home}/grande_dir_a";
            string contenido = new('x', 16 * 1024 * 1024);
            _ = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"mkdir -p '{dirA}'", ["esperarSegundos"] = 30 });
            Dictionary<string, int> desenlaces = [];
            List<string> vistos = [];

            // Act
            for (int r = 0; r < 3; r++)
            {
                _ = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"rm -f '{dirA}/grande.txt'", ["esperarSegundos"] = 30 });
                (bool isErrorFijar, string textoFijar) = await e.Cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = dirA });
                _ = isErrorFijar.Should().BeFalse(textoFijar);
                int idA = 68000 + (r * 2);
                int idB = idA + 1;
                await e.Cliente.EnviarLineasJuntasAsync(
                    Entorno.Linea(idA, "ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = $"{home}/grande_no_existe" }),
                    Entorno.Linea(idB, "ssh_write_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = "grande.txt", ["contenido"] = contenido, ["overwrite"] = true }));
                await e.EsperarAsync(() => e.RespuestasCon(idA).Count > 0 && e.RespuestasCon(idB).Count > 0);
                (_, string existe) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"[ -e '{dirA}/grande.txt' ] && echo EN_A || echo NO_ESTA", ["esperarSegundos"] = 30 });
                (bool isErrorB, string b) = e.Respuesta(idB);
                string desenlace = existe.Contains("EN_A", StringComparison.Ordinal) ? "escrita_en_el_anterior" : isErrorB ? "fallo_sin_escribir" : "otro";
                desenlaces[desenlace] = desenlaces.GetValueOrDefault(desenlace) + 1;
                vistos.Add($"ronda {r}: {desenlace}: B='{(b.Length > 300 ? b[..300] : b)}'");
            }

            // Assert
            _salida.WriteLine($"RESULTADO grande_16MiB: {string.Join("; ", desenlaces.Select(p => $"{p.Key}={p.Value}"))}");
            _ = desenlaces.GetValueOrDefault("fallo_sin_escribir").Should().Be(3, "la escritura empezó a llegar con el ssh_set_cwd en curso: " + string.Join(" | ", vistos));
        }
    }
}

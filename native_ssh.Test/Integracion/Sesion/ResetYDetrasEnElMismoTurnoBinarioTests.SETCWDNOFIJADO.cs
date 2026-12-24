using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Un ssh_set_cwd que no se fija por una causa anterior a su herramienta (el validador lo rechaza por un argumento
    // desconocido o por 'path' en lugar de 'ruta', su 'ruta' es null, o se cancela mientras espera en el filtro) hace fallar
    // sin enviar nada a lo que lo esperaba, como cuando falla dentro de la herramienta (un directorio que no existe: el
    // control). Antes, lo de detrás corría en el directorio anterior. Y los controles al revés: uno que sí se fija (por el
    // shell, sin shell en solo lectura, '' y '~') deja correr lo de detrás en el directorio nuevo, también uno absoluto detrás
    // de otro que no se fijó. Cada prueba cuenta sus rondas en la salida («RESULTADO …»).
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests
    {
        [GeneratedRegex("PWD:(?<p>/[^\\s\"\\\\]*)")]
        private static partial Regex RegexPwd();

        [GeneratedRegex("HOME:(?<h>/[^\\s\"\\\\]*)")]
        private static partial Regex RegexHome();

        private static async Task<string> HomeAsync(Entorno e)
        {
            (_, string texto) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "echo \"HOME:$HOME\"", ["esperarSegundos"] = 30 });
            return RegexHome().Match(texto).Groups["h"].Value;
        }

        // Lo que pasó con el ssh_exec 'pwd' de detrás: falló sin enviar nada, o corrió en un directorio.
        private static string DesenlacePwd(bool isError, string texto, string anterior, string nuevo)
        {
            string pwd = RegexPwd().Match(texto).Groups["p"].Value;
            return isError ? "fallo_sin_enviar"
                : pwd == anterior ? "corrio_en_el_anterior"
                : pwd == nuevo ? "corrio_en_el_nuevo"
                : $"otro_{pwd}";
        }

        [Theory]
        [InlineData("validador")]
        [InlineData("errata")]
        [InlineData("nulo")]
        [InlineData("noexiste")]
        public async Task SetCwdQueNoSeFija_LoQueLoEsperabaFallaSinEnviar(string variante)
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string home = await HomeAsync(e);
            string dirA = $"{home}/setcwd_no_fijado_a";
            string dirB = $"{home}/setcwd_no_fijado_b";
            _ = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"mkdir -p '{dirA}' '{dirB}'", ["esperarSegundos"] = 30 });
            Dictionary<string, int> desenlaces = [];
            List<string> vistos = [];
            List<string> textosB = [];

            // Act: con dir_a fijado, A (un ssh_set_cwd a dir_b que no se fija) y B (un ssh_exec 'pwd') en el mismo turno, enviados
            // juntos como los lanza un cliente. Por separado, un rechazo del validador (sin E/S) puede responderse antes de que
            // llegue B, y lo que llega cuando el ssh_set_cwd ya respondió usa el directorio anterior (el que dice esa respuesta).
            for (int r = 0; r < 10; r++)
            {
                (bool isErrorA0, string a0) = await e.Cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = dirA });
                _ = isErrorA0.Should().BeFalse(a0);
                JsonObject argumentosA = variante switch
                {
                    "validador" => new JsonObject { ["destino"] = e.Destino, ["ruta"] = dirB, ["recursivo"] = true },
                    "errata" => new JsonObject { ["destino"] = e.Destino, ["path"] = dirB },
                    "nulo" => new JsonObject { ["destino"] = e.Destino, ["ruta"] = null },
                    _ => new JsonObject { ["destino"] = e.Destino, ["ruta"] = $"{home}/setcwd_no_existe" }
                };
                int idA = 50000 + (r * 2);
                int idB = idA + 1;
                await e.Cliente.EnviarLineasJuntasAsync(
                    Entorno.Linea(idA, "ssh_set_cwd", argumentosA),
                    Entorno.Linea(idB, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "echo \"PWD:$(pwd)\"", ["esperarSegundos"] = 30 }));
                await e.EsperarAsync(() => e.RespuestasCon(idA).Count > 0 && e.RespuestasCon(idB).Count > 0);
                (bool isErrorB, string b) = e.Respuesta(idB);
                string desenlace = DesenlacePwd(isErrorB, b, dirA, dirB);
                desenlaces[desenlace] = desenlaces.GetValueOrDefault(desenlace) + 1;
                textosB.Add(b);
                vistos.Add($"ronda {r}: {desenlace}: A='{e.Respuesta(idA).Texto}' B='{b}'");
            }

            // Assert
            _salida.WriteLine($"RESULTADO setcwd_no_fijado variante={variante}: {string.Join("; ", desenlaces.Select(p => $"{p.Key}={p.Value}"))}");
            _ = desenlaces.GetValueOrDefault("fallo_sin_enviar").Should().Be(10, "lo que esperaba a un ssh_set_cwd que no se fijó falla sin enviar nada: " + string.Join(" | ", vistos.Take(3)));
            _ = textosB.All(b => b.Contains("No se ha enviado nada", StringComparison.Ordinal)).Should().BeTrue("el error de B lo dice: " + string.Join(" | ", vistos.Take(3)));
        }

        // El control de cuándo llega: si B se lanza cuando A (rechazado por el validador) ya respondió, B no lo espera y usa el
        // directorio anterior, el que dice esa respuesta (como con un fallo dentro de la herramienta).
        [Fact]
        public async Task SetCwdQueYaRespondioAntesDeSuHerramienta_LoQueSeLanzaDespuesCorreEnElAnterior()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string home = await HomeAsync(e);
            string dirA = $"{home}/setcwd_ya_respondio_a";
            string dirB = $"{home}/setcwd_ya_respondio_b";
            _ = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"mkdir -p '{dirA}' '{dirB}'", ["esperarSegundos"] = 30 });
            Dictionary<string, int> desenlaces = [];
            List<string> vistos = [];

            // Act
            for (int r = 0; r < 5; r++)
            {
                (bool isErrorA0, string a0) = await e.Cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = dirA });
                _ = isErrorA0.Should().BeFalse(a0);
                (bool isErrorA, string a) = await e.Cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = dirB, ["recursivo"] = true });
                _ = isErrorA.Should().BeTrue(a);
                (bool isErrorB, string b) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "echo \"PWD:$(pwd)\"", ["esperarSegundos"] = 30 });
                string desenlace = DesenlacePwd(isErrorB, b, dirA, dirB);
                desenlaces[desenlace] = desenlaces.GetValueOrDefault(desenlace) + 1;
                vistos.Add($"ronda {r}: {desenlace}: B='{b}'");
            }

            // Assert
            _salida.WriteLine($"RESULTADO setcwd_ya_respondio: {string.Join("; ", desenlaces.Select(p => $"{p.Key}={p.Value}"))}");
            _ = desenlaces.GetValueOrDefault("corrio_en_el_anterior").Should().Be(5, "lo que se lanza cuando el ssh_set_cwd ya respondió con su error no lo espera: " + string.Join(" | ", vistos.Take(3)));
        }

        // A espera, como barrera, a un ssh_exec en curso (X) y el cliente la cancela en el filtro (notifications/cancelled): B
        // (un ssh_exec 'pwd' que espera a A) falla sin enviar nada en lugar de correr en el directorio anterior.
        [Fact]
        public async Task SetCwdCanceladoEnElFiltro_LoQueLoEsperabaFallaSinEnviar()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string home = await HomeAsync(e);
            string dirA = $"{home}/setcwd_cancelado_a";
            _ = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"mkdir -p '{dirA}'", ["esperarSegundos"] = 30 });
            Dictionary<string, int> desenlaces = [];
            List<string> vistos = [];

            // Act
            for (int r = 0; r < 5; r++)
            {
                (bool isErrorHome, string textoHome) = await e.Cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = home });
                _ = isErrorHome.Should().BeFalse(textoHome);
                int idX = 51000 + (r * 3);
                int idA = idX + 1;
                int idB = idX + 2;
                await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(idX, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "sleep 3; echo X", ["esperarSegundos"] = 30 }));
                await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(idA, "ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = dirA }));
                await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(idB, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "echo \"PWD:$(pwd)\"", ["esperarSegundos"] = 30 }));
                await e.EsperarComandoEnMarchaAsync();
                await e.Cliente.EnviarLineaSinRespuestaAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled", ["params"] = new JsonObject { ["requestId"] = idA, ["reason"] = "prueba" } }.ToJsonString());
                await e.EsperarAsync(() => e.RespuestasCon(idX).Count > 0 && e.RespuestasCon(idB).Count > 0);
                (bool isErrorB, string b) = e.Respuesta(idB);
                string desenlace = DesenlacePwd(isErrorB, b, home, dirA);
                desenlaces[desenlace] = desenlaces.GetValueOrDefault(desenlace) + 1;
                vistos.Add($"ronda {r}: {desenlace}: B='{b}'");
            }

            // Assert
            _salida.WriteLine($"RESULTADO setcwd_cancelado: {string.Join("; ", desenlaces.Select(p => $"{p.Key}={p.Value}"))}");
            _ = desenlaces.GetValueOrDefault("fallo_sin_enviar").Should().Be(5, "lo que esperaba a un ssh_set_cwd cancelado en el filtro falla sin enviar nada: " + string.Join(" | ", vistos.Take(3)));
        }

        // Los controles: un ssh_set_cwd que sí se fija deja correr lo de detrás en el directorio nuevo. 'shell': por el shell;
        // 'vacia' y 'tilde': vuelve al $HOME; 'absolutoTrasFallido': un ssh_set_cwd que no se fija y detrás otro absoluto, que
        // no depende del anterior y sí se fija. El de solo lectura, aparte.
        [Theory]
        [InlineData("shell")]
        [InlineData("vacia")]
        [InlineData("tilde")]
        [InlineData("absolutoTrasFallido")]
        public async Task SetCwdQueSeFija_LoDeDetrasCorreEnElNuevo(string variante)
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string home = await HomeAsync(e);
            string dirA = $"{home}/setcwd_fijado_a";
            string dirB = $"{home}/setcwd_fijado_b";
            _ = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"mkdir -p '{dirA}' '{dirB}'", ["esperarSegundos"] = 30 });
            string nuevo = variante is "vacia" or "tilde" ? home : dirB;
            Dictionary<string, int> desenlaces = [];
            List<string> vistos = [];

            // Act
            for (int r = 0; r < 5; r++)
            {
                (bool isErrorA0, string a0) = await e.Cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = dirA });
                _ = isErrorA0.Should().BeFalse(a0);
                int idA = 52000 + (r * 3);
                int idA2 = idA + 1;
                int idB = idA + 2;
                if (variante == "absolutoTrasFallido")
                {
                    await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(idA, "ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = dirB, ["recursivo"] = true }));
                    await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(idA2, "ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = dirB }));
                }
                else
                {
                    string ruta = variante switch { "vacia" => string.Empty, "tilde" => "~", _ => dirB };
                    await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(idA, "ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta }));
                }

                await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(idB, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "echo \"PWD:$(pwd)\"", ["esperarSegundos"] = 30 }));
                await e.EsperarAsync(() => e.RespuestasCon(idB).Count > 0 && e.RespuestasCon(idA).Count > 0 && (variante != "absolutoTrasFallido" || e.RespuestasCon(idA2).Count > 0));
                (bool isErrorB, string b) = e.Respuesta(idB);
                string desenlace = DesenlacePwd(isErrorB, b, dirA, nuevo);
                desenlaces[desenlace] = desenlaces.GetValueOrDefault(desenlace) + 1;
                vistos.Add($"ronda {r}: {desenlace}: B='{b}'");
            }

            // Assert
            _salida.WriteLine($"RESULTADO setcwd_fijado variante={variante}: {string.Join("; ", desenlaces.Select(p => $"{p.Key}={p.Value}"))}");
            _ = desenlaces.GetValueOrDefault("corrio_en_el_nuevo").Should().Be(5, "lo de detrás de un ssh_set_cwd que se fijó corre en el directorio nuevo: " + string.Join(" | ", vistos.Take(3)));
        }

        // El control de solo lectura: el ssh_set_cwd va por un canal aparte (sin shell) y se fija; una lectura relativa de
        // detrás lo usa.
        [Fact]
        public async Task SetCwdQueSeFijaEnSoloLectura_LaLecturaRelativaDeDetrasLoUsa()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string home = await HomeAsync(e);
            string dirB = $"{home}/setcwd_solo_lectura_b";
            _ = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"mkdir -p '{dirB}' && echo marca_de_b > '{dirB}/marca.txt'", ["esperarSegundos"] = 30 });
            (bool isErrorMarca, string marca) = await e.Cliente.LlamarAsync("ssh_set_readonly", new JsonObject { ["destino"] = e.Destino });
            _ = isErrorMarca.Should().BeFalse(marca);
            int fallos = 0;
            List<string> vistos = [];

            // Act
            for (int r = 0; r < 5; r++)
            {
                (bool isErrorHome, string textoHome) = await e.Cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = home });
                _ = isErrorHome.Should().BeFalse(textoHome);
                int idA = 53000 + (r * 2);
                int idB = idA + 1;
                await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(idA, "ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = dirB }));
                await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(idB, "ssh_read_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = "marca.txt" }));
                await e.EsperarAsync(() => e.RespuestasCon(idA).Count > 0 && e.RespuestasCon(idB).Count > 0);
                (bool isErrorB, string b) = e.Respuesta(idB);
                if (isErrorB || !b.Contains("marca_de_b", StringComparison.Ordinal))
                    fallos++;
                vistos.Add($"ronda {r}: A='{e.Respuesta(idA).Texto}' B='{b}'");
            }

            // Assert
            _salida.WriteLine($"RESULTADO setcwd_solo_lectura: fallos={fallos} de 5");
            _ = fallos.Should().Be(0, "la lectura relativa de detrás usa el directorio que fijó el ssh_set_cwd sin shell: " + string.Join(" | ", vistos.Take(3)));
        }
    }
}

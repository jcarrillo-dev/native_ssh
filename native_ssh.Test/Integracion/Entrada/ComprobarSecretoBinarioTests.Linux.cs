using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Entrada
{
    // La orden que manda el tema de secretos para comprobar la línea de un secreto en un .env, por el binario (el transporte, el
    // filtro de las respuestas y el detector de volcados de verdad), contra el sshd confinado: con la línea exacta dice «está»;
    // con la línea con comillas o 'export', «está» si la orden las lleva como el archivo y «no» si no; con un carácter de más,
    // «no». Ninguna respuesta lleva el secreto ni el aviso de volcado.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ComprobarSecretoBinarioTests : IAsyncLifetime
    {
        private const string Secreto = "Cmpr0bar-Bn-5520q";

        private readonly SshdPropio _sshd = new(string.Empty);
        private ClienteMcpBinario? _cliente;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_cliente is not null)
                await _cliente.DisposeAsync();
            _sshd.Dispose();
        }

        [Fact]
        public async Task LineaDeUnEnv_GrepQxFf_PorElBinario_DiceSiEstaSinEnsenarlaNiAvisar()
        {
            // Arrange: el secreto leído en $PW cuando el comando ya está leyendo (lo dice su salida), y los .env.
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
            });
            string destino = _sshd.Sshd.Destino.Clave;
            (bool isErrorLanzada, string lanzada) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -r PW; echo leida", ["esperarSegundos"] = 0 });
            _ = isErrorLanzada.Should().BeFalse(lanzada);
            string id = JsonNode.Parse(lanzada.Split('\n')[0])!["id"]!.GetValue<string>();
            ClienteMcpBinario cliente = _cliente;
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo");
            (bool isErrorEntrada, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = Secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isErrorEntrada.Should().BeFalse(entrada);
            (string Archivo, string Contenido)[] archivos =
            [
                ("exacta.env", $"OTRA=1\nCLAVE={Secreto}\nFIN=2\n"),
                ("de_mas.env", $"OTRA=1\nCLAVE={Secreto}x\n"),
                ("comillas.env", $"OTRA=1\nCLAVE=\"{Secreto}\"\n"),
                ("export.env", $"export CLAVE={Secreto}\n"),
                ("crlf.env", $"OTRA=1\r\nCLAVE={Secreto}\r\nFIN=2\r\n"),
                ("crlf_de_mas.env", $"OTRA=1\r\nCLAVE={Secreto}x\r\n")
            ];
            foreach ((string archivo, string contenido) in archivos)
            {
                (bool isError, string respuesta) = await _cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = destino, ["ruta"] = archivo, ["contenido"] = contenido });
                _ = isError.Should().BeFalse(respuesta);
            }

            // Act: la orden del tema (sin comillas) en los cuatro, y con las comillas o el 'export' que lleva la línea.
            (string Nombre, string Orden)[] casos =
            [
                ("exacta", "printf 'CLAVE=%s\\n' \"$PW\" | grep -qxFf - exacta.env && echo está || echo no"),
                ("de_mas", "printf 'CLAVE=%s\\n' \"$PW\" | grep -qxFf - de_mas.env && echo está || echo no"),
                ("comillas_sin_ellas", "printf 'CLAVE=%s\\n' \"$PW\" | grep -qxFf - comillas.env && echo está || echo no"),
                ("comillas_con_ellas", "printf 'CLAVE=\"%s\"\\n' \"$PW\" | grep -qxFf - comillas.env && echo está || echo no"),
                ("export_sin_el", "printf 'CLAVE=%s\\n' \"$PW\" | grep -qxFf - export.env && echo está || echo no"),
                ("export_con_el", "printf 'export CLAVE=%s\\n' \"$PW\" | grep -qxFf - export.env && echo está || echo no"),
                // Con saltos CRLF, la orden de una sola línea da un «no» falso (la línea lleva su \r); la de las dos líneas, con
                // y sin él, dice «está», sigue diciendo «no» con un carácter de más y vale también para el archivo con LF.
                ("crlf_sin_el_cr", "printf 'CLAVE=%s\\n' \"$PW\" | grep -qxFf - crlf.env && echo está || echo no"),
                ("crlf_con_el_cr", "printf 'CLAVE=%s\\nCLAVE=%s\\r\\n' \"$PW\" \"$PW\" | grep -qxFf - crlf.env && echo está || echo no"),
                ("crlf_de_mas", "printf 'CLAVE=%s\\nCLAVE=%s\\r\\n' \"$PW\" \"$PW\" | grep -qxFf - crlf_de_mas.env && echo está || echo no"),
                ("lf_con_la_de_crlf", "printf 'CLAVE=%s\\nCLAVE=%s\\r\\n' \"$PW\" \"$PW\" | grep -qxFf - exacta.env && echo está || echo no")
            ];
            Dictionary<string, (bool IsError, string Texto)> respuestas = [];
            foreach ((string nombre, string orden) in casos)
                respuestas[nombre] = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = orden, ["esperarSegundos"] = 10 });

            // Assert
            using (new AssertionScope())
            {
                foreach ((string nombre, (bool isError, string texto)) in respuestas)
                {
                    bool isEsta = nombre is "exacta" or "comillas_con_ellas" or "export_con_el" or "crlf_con_el_cr" or "lf_con_la_de_crlf";
                    _ = isError.Should().BeFalse($"{nombre}: {texto}");
                    _ = texto.Should().Contain(isEsta ? "está" : "\nno", nombre).And.NotContain(isEsta ? "\nno" : "está", nombre)
                        .And.NotContain(Secreto, nombre).And.NotContain("Has volcado", nombre);
                }
            }
        }
    }
}

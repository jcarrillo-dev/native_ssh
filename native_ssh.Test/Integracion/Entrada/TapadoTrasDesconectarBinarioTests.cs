using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Tras ssh_disconnect, lo que citan ssh_output, ssh_cancel y ssh_status de las peticiones de la sesión cerrada (durante los
    // 30 min en que se conservan) sale igual que habría salido con la sesión abierta: tapado con los secretos de ssh_input de
    // la sesión (lo que llegó antes de enviarlos, si está entero). Por el binario, contra el sshd confinado, con el $HOME de la cuenta en
    // un directorio cuyo nombre lleva el secreto, el recorrido: una escritura con ruta relativa antes del secreto; el secreto
    // con ssh_input; un comando que lo escribe con un color en medio; uno que ssh_cancel interrumpe con su principio a medias;
    // una bajada con la ruta bajo ese $HOME; una subida a una ruta absoluta del modelo que falla y da esa ruta para reanudar; y
    // una escritura grande (volcada) bajo ese $HOME. Después ssh_disconnect, y otra vez ssh_output, ssh_cancel y ssh_status:
    // ningún trozo del secreto, la ruta del modelo tal cual y, en la salida, lo mismo que con la sesión abierta.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed partial class TapadoTrasDesconectarBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Secreto = "Wq8Zk3Lm7Tx2Rv";
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(60);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_tapadotras_{Guid.NewGuid():N}")).FullName;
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

        // El sshd con el home de la cuenta en un directorio cuyo nombre lleva el secreto, y el binario.
        private async Task<string> PrepararAsync()
        {
            string home = Path.Combine(Path.GetTempPath(), $"ns_home_{Secreto}_{Guid.NewGuid():N}");
            _sshd = new SshdPropio(string.Empty, entornoScript: new Dictionary<string, string> { ["NATIVE_SSH_HOME_PRUEBAS"] = home });
            _ = _sshd.Sshd.HomePruebas.Should().Contain(Secreto, "el home de la cuenta lleva el secreto");
            string bandeja = Path.Combine(_directorio, "bandeja");
            // La bandeja con su 'send', propios y 0700 (como los crea native_ssh), para dejar en ella lo que se sube.
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string directorio in (string[])[bandeja, Path.Combine(bandeja, "send")])
                File.SetUnixFileMode(Directory.CreateDirectory(directorio).FullName, SoloDueno);
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = bandeja
            });
            return _sshd.Sshd.Destino.Clave;
        }

        private async Task<(JsonNode Control, string Salida)> BloquesAsync(string herramienta, JsonObject argumentos)
        {
            (bool isError, IReadOnlyList<(string Tipo, string Texto)> bloques) = await _cliente!.LlamarBloquesAsync(herramienta, argumentos);
            _ = isError.Should().BeFalse(string.Join("\n", bloques.Select(b => b.Texto)));
            return (JsonNode.Parse(bloques[0].Texto)!, bloques.Count > 1 ? bloques[1].Texto : string.Empty);
        }

        private static string Id(JsonNode control) => control["id"]!.GetValue<string>();

        // ssh_output (desde 0) hasta que la salida del comando cumple 'condicion': cada vuelta es una llamada, con una pausa
        // entre ellas; si el comando termina sin cumplirla, falla al momento con lo que vio.
        private async Task<(JsonNode Control, string Salida)> EsperarSalidaAsync(string id, Func<JsonNode, string, bool> condicion, string que)
        {
            using CancellationTokenSource plazo = new(Limite);
            while (true)
            {
                (JsonNode control, string texto) = await BloquesAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 0 });
                if (condicion(control, texto))
                    return (control, texto);
                if (EsperasPrueba.EstadoFinal(control) is { } final)
                    throw new InvalidOperationException($"ssh_output no llegó a {que}: {final}: {control.ToJsonString()} «{texto}»");
                if (plazo.IsCancellationRequested)
                    throw new TimeoutException($"ssh_output no llegó a {que}: {control.ToJsonString()} «{texto}»");
                await Task.Delay(EsperasPrueba.PausaSondeo);
            }
        }

        [System.Text.RegularExpressions.GeneratedRegex("petición ([0-9a-f]{32})")]
        private static partial System.Text.RegularExpressions.Regex IdPeticion();

        // Algún trozo de 4 o más caracteres del secreto, fuera de las marcas.
        private static string? Trozo(string texto)
        {
            string sinMarcas = texto.Replace(Marca, string.Empty, StringComparison.Ordinal);
            for (int largo = Secreto.Length; largo >= 4; largo--)
                for (int i = 0; i + largo <= Secreto.Length; i++)
                    if (sinMarcas.Contains(Secreto.Substring(i, largo), StringComparison.Ordinal))
                        return Secreto.Substring(i, largo);
            return null;
        }

        // De ssh_status, lo que cita de cada petición y transferencia (sin tiempos ni velocidades), por su id.
        private static SortedDictionary<string, string> Citado(string estado)
        {
            JsonNode raiz = JsonNode.Parse(estado)!;
            SortedDictionary<string, string> citado = new(StringComparer.Ordinal);
            foreach (JsonNode? p in raiz["peticiones"]?.AsArray() ?? [])
                citado["p:" + p!["id"]!.GetValue<string>()] = p["comando"]?.GetValue<string>() ?? string.Empty;
            foreach (JsonNode? t in raiz["transferencias"]?.AsArray() ?? [])
                citado["t:" + t!["id"]!.GetValue<string>()] = $"{t["origen"]} | {t["destino"]} | {t["resultado"]}";
            return citado;
        }

        [Fact]
        public async Task TrasDesconectar_OutputCancelYStatus_CitanLoMismoQueConLaSesionAbierta()
        {
            // Arrange: una escritura con ruta relativa (al $HOME) antes de enviar el secreto.
            string destino = await PrepararAsync();
            (bool isErrorPrevio, string previo) = await _cliente!.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = destino, ["ruta"] = "previo.txt", ["contenido"] = "hola\n" });
            _ = isErrorPrevio.Should().BeFalse(previo);

            // El secreto, cuando el comando ya está leyendo (lo dice su salida).
            (JsonNode lanzada, string _) = await BloquesAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -r PW; echo leida", ["esperarSegundos"] = 0 });
            _ = await EsperarSalidaAsync(Id(lanzada), (_, t) => t.Contains("listo", StringComparison.Ordinal), "«listo»");
            (bool isErrorEntrada, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = Id(lanzada), ["texto"] = Secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isErrorEntrada.Should().BeFalse(entrada);

            // Un comando que escribe el secreto con un color en medio.
            (JsonNode recompuesto, string _) = await BloquesAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "printf 'clave=%s\\033[31m%s fin\\n' \"${PW:0:5}\" \"${PW:5}\"", ["esperarSegundos"] = 10 });

            // Uno que se queda con el principio del secreto a medias y ssh_cancel lo corta. Antes de cortarlo: el programa lo
            // escribió (el archivo), lo visible llegó («trabajando») y la salida lleva 0,5 s sin crecer. Lo último es
            // por lo retenido: el principio del secreto no se da hasta saber si lo es, así que por MCP no se ve, y la única señal
            // de que llegó es que la salida dejó de crecer (segundosSinSalida cuenta también lo retenido). printf lo escribe con
            // lo visible, en la misma escritura.
            string escrito = Path.Combine(_directorio, "escrito");
            (JsonNode interrumpido, string _) = await BloquesAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"( printf 'trabajando\\n%s' \"${{PW:0:6}}\"; : > '{escrito}'; while :; do sleep 1; done )", ["esperarSegundos"] = 0 });
            _ = await EsperarSalidaAsync(Id(interrumpido), (c, t) => File.Exists(escrito) && t.Contains("trabajando", StringComparison.Ordinal) && c["segundosSinSalida"]?.GetValue<double>() >= 0.5, "el principio escrito");
            (JsonNode cancelado, string _) = await BloquesAsync("ssh_cancel", new JsonObject { ["id"] = Id(interrumpido) });
            _ = cancelado["estado"]!.GetValue<string>().Should().Be("Cancelado");

            // Una bajada con la ruta relativa: el servidor la resuelve con su $HOME.
            await File.WriteAllBytesAsync(Path.Combine(_sshd!.Sshd.HomePruebas, "datos.bin"), [1, 2, 3, 4]);
            (JsonNode bajada, string _) = await BloquesAsync("ssh_download_file", new JsonObject { ["destino"] = destino, ["ruta"] = "datos.bin", ["nombreLocal"] = "datos.bin", ["esperarSegundos"] = 30 });
            _ = bajada["estado"]!.GetValue<string>().Should().Be("Completado");

            // Una subida a una ruta absoluta del modelo (sin el secreto) cuyo directorio no existe: falla y la da para reanudar.
            string rutaDelModelo = Path.Combine(_directorio, "no_existe", "subida.bin");
            await File.WriteAllBytesAsync(Path.Combine(_directorio, "bandeja", "send", "subida.bin"), [5, 6, 7, 8]);
            (bool isErrorSubida, string subida) = await _cliente.LlamarAsync("ssh_upload_file", new JsonObject { ["destino"] = destino, ["nombreLocal"] = "subida.bin", ["ruta"] = rutaDelModelo, ["esperarSegundos"] = 30 });
            _ = isErrorSubida.Should().BeTrue(subida);
            _ = subida.Should().Contain(rutaDelModelo);
            string idSubida = IdPeticion().Match(subida).Groups[1].Value;

            // Una escritura grande (se vuelca y se sube por canales) con la ruta relativa.
            (bool isErrorGrande, string grande) = await _cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = destino, ["ruta"] = "grande.txt", ["contenido"] = new string('g', 400 * 1024) });
            _ = isErrorGrande.Should().BeFalse(grande);

            string[] ids = [Id(recompuesto), Id(interrumpido), Id(bajada), idSubida];
            Dictionary<string, string> salidaAntes = [];
            foreach (string id in ids)
                salidaAntes[id] = (await BloquesAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 0 })).Salida;
            string estadoAntes = (await BloquesAsync("ssh_status", [])).Control.ToJsonString();

            // Act
            (bool isErrorDesconexion, string desconexion) = await _cliente.LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = destino });
            _ = isErrorDesconexion.Should().BeFalse(desconexion);
            List<(string Que, string Texto)> despues = [];
            Dictionary<string, string> salidaDespues = [];
            foreach (string id in ids)
            {
                (bool _, string leida) = await _cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 0 });
                (bool _, string cancelada) = await _cliente.LlamarAsync("ssh_cancel", new JsonObject { ["id"] = id });
                despues.Add(($"ssh_output {id}", leida));
                despues.Add(($"ssh_cancel {id}", cancelada));
                salidaDespues[id] = (await BloquesAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 0 })).Salida;
            }

            (bool _, string estadoDespues) = await _cliente.LlamarAsync("ssh_status", []);
            despues.Add(("ssh_status", estadoDespues));
            string estadoDespuesJson = (await BloquesAsync("ssh_status", [])).Control.ToJsonString();
            foreach ((string que, string texto) in despues)
                salida.WriteLine($"{que}: {texto}");

            // Assert: cada respuesta por su cuenta (el informe de la prueba dice cuáles fallan).
            using AssertionScope respuestas = new();
            foreach ((string que, string texto) in despues)
                _ = Trozo(texto).Should().BeNull($"{que} no da ningún trozo del secreto");
            _ = estadoDespues.Should().Contain(rutaDelModelo, "la ruta del modelo, que no lleva el secreto, sale tal cual");
            _ = salidaDespues[idSubida].Should().Contain(rutaDelModelo, "la ruta para reanudar sale tal cual");
            foreach (string id in ids)
                _ = salidaDespues[id].Should().Be(salidaAntes[id], $"la salida de {id} sale igual que con la sesión abierta");
            SortedDictionary<string, string> citadoAntes = Citado(estadoAntes);
            foreach ((string clave, string citado) in Citado(estadoDespuesJson))
                if (citadoAntes.TryGetValue(clave, out string? antes))
                    _ = citado.Should().Be(antes, string.Create(CultureInfo.InvariantCulture, $"ssh_status cita {clave} igual que con la sesión abierta"));
        }
    }
}

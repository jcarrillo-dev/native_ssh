using System.Diagnostics.CodeAnalysis;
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

namespace NativeSsh.Test.Integracion.Sesion
{
    // Por el binario, con datos que da el servidor (el $HOME de la cuenta lleva el secreto, un enlace que pwd -P resuelve a un
    // directorio con el secreto, una subida que falla en ese directorio): toda respuesta que cita textos de una sesión los tapa
    // con los secretos de ssh_input de esa sesión, sea cual sea el camino por el que se eligió. ssh_status con destino (las
    // peticiones y las transferencias de la sesión), y el comando en curso de otra sesión que citan ssh_reset_shell (otras
    // claves del mismo destino), ssh_status con un alias y ssh_disconnect con un alias (las sesiones del alias que siguen
    // abiertas para otro usuario). Antes salían en claro: solo ssh_status sin destino anotaba la sesión.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class TapadoSesionCitadaBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Secreto = "Hq7Kd2Lx9Pw4Rm";
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(60);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_citadabinario_{Guid.NewGuid():N}")).FullName;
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

        // El sshd con el home de la cuenta en un directorio cuyo nombre lleva el secreto y el binario (con 'entorno' además). El
        // nombre es corto para que la ruta de la escritura, que ssh_status recorta a 120 caracteres con el secreto ya tapado, quepa
        // entera también con un temporal de ruta larga (hasta 49 caracteres).
        private async Task<string> PrepararAsync(Dictionary<string, string>? entorno = null)
        {
            string home = Path.Combine(Path.GetTempPath(), $"ns_home_{Secreto}_{Guid.NewGuid().ToString("N")[..8]}");
            _sshd = new SshdPropio(string.Empty, entornoScript: new Dictionary<string, string> { ["NATIVE_SSH_HOME_PRUEBAS"] = home });
            _ = _sshd.Sshd.HomePruebas.Should().Contain(Secreto, "el home de la cuenta lleva el secreto");
            Dictionary<string, string> completo = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Path.Combine(_directorio, "bandeja")
            };
            foreach ((string clave, string valor) in entorno ?? [])
                completo[clave] = valor;
            // La bandeja con su 'send', propios y 0700 (como los crea native_ssh), para dejar en ella lo que se sube.
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string directorio in (string[])[completo["NATIVE_SSH_BANDEJA"], Path.Combine(completo["NATIVE_SSH_BANDEJA"], "send")])
                File.SetUnixFileMode(Directory.CreateDirectory(directorio).FullName, SoloDueno);
            _cliente = await ClienteMcpBinario.IniciarAsync(completo);
            return _sshd.Sshd.Destino.Clave;
        }

        // Lanza el comando que lee el secreto y espera, por su salida («listo», que escribe antes), a que ya esté leyendo: con
        // una espera fija, con carga la orden aún no había llegado al shell y ssh_input se rechazaba.
        private async Task<string> LanzarLecturaAsync(string destino, string comando = "read -r PW; echo leida")
        {
            (bool _, string lectura) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; " + comando, ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await _cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo");
            return id;
        }

        private async Task<string> EnviarSecretoAsync(string id)
        {
            (bool isError, string entrada) = await _cliente!.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = Secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isError.Should().BeFalse(entrada);
            return entrada;
        }

        // El JSON de ssh_status (su primer bloque).
        private async Task<JsonNode> EstadoAsync(string? destino = null)
        {
            (bool _, IReadOnlyList<(string Tipo, string Texto)> bloques) = await _cliente!.LlamarBloquesAsync("ssh_status", destino is null ? [] : new JsonObject { ["destino"] = destino });
            return JsonNode.Parse(bloques[0].Texto)!;
        }

        // Espera (con un plazo) a que ssh_status cumpla 'condicion': cada vuelta es una llamada.
        private async Task<JsonNode> EsperarEstadoAsync(Func<JsonNode, bool> condicion, string que)
        {
            using CancellationTokenSource plazo = new(Limite);
            while (true)
            {
                JsonNode estado = await EstadoAsync();
                if (condicion(estado))
                    return estado;
                if (plazo.IsCancellationRequested)
                    throw new TimeoutException($"ssh_status no llegó a {que}: {estado.ToJsonString()}");
                // La pausa de sondeo entre llamadas, como EsperasPrueba: sin ella, una condición que no llega inundaba stdio y el
                // log durante todo el plazo.
                await Task.Delay(EsperasPrueba.PausaSondeo);
            }
        }

        private static void Tapado(string texto, string que, string loQueCita)
        {
            _ = texto.Should().Contain(loQueCita, que);
            _ = texto.Should().NotContain(Secreto, $"{que} tapa lo que devolvió el servidor a esa sesión");
            _ = texto.Should().Contain(Marca, que).And.Contain(AvisoMarca, que);
        }

        // ssh_status con destino: la descripción de una escritura relativa (el $HOME), la de ssh_set_cwd a un enlace (pwd -P),
        // y el origen, el destino y el resultado de una subida que falló en ese directorio.
        [Fact]
        public async Task EstadoConDestino_DatosDelServidorDeLaSesion_SalenTapados()
        {
            // Arrange
            string conSecreto = Directory.CreateDirectory(Path.Combine(_directorio, $"dir_{Secreto}")).FullName;
            string enlace = Path.Combine(_directorio, "enlace");
            _ = File.CreateSymbolicLink(enlace, conSecreto);
            string destino = await PrepararAsync();
            (bool isErrorEscritura, string escritura) = await _cliente!.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = destino, ["ruta"] = "rel.txt", ["contenido"] = "hola\n" });
            _ = isErrorEscritura.Should().BeFalse(escritura);
            (bool isErrorCwd, string cwd) = await _cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = destino, ["ruta"] = enlace });
            _ = isErrorCwd.Should().BeFalse(cwd);
            _ = await EnviarSecretoAsync(await LanzarLecturaAsync(destino));
            await File.WriteAllBytesAsync(Path.Combine(_directorio, "bandeja", "send", "datos.bin"), [1, 2, 3, 4]);
            (bool isErrorSubida, string subida) = await _cliente.LlamarAsync("ssh_upload_file", new JsonObject { ["destino"] = destino, ["nombreLocal"] = "datos.bin", ["ruta"] = "no_existe/datos.bin", ["esperarSegundos"] = 30 });
            salida.WriteLine($"subida: {subida}");
            _ = isErrorSubida.Should().BeTrue("la subida falla en el servidor");

            // Act
            (bool _, string conDestino) = await _cliente.LlamarAsync("ssh_status", new JsonObject { ["destino"] = destino });
            (bool _, string sinDestino) = await _cliente.LlamarAsync("ssh_status", []);

            // Assert
            salida.WriteLine($"con destino: {conDestino}\nsin destino: {sinDestino}");
            Tapado(sinDestino, "ssh_status sin destino", "rel.txt");
            Tapado(conDestino, "ssh_status con destino", "rel.txt");
            _ = conDestino.Should().Contain("[ssh_set_cwd]").And.Contain("no_existe/datos.bin");
        }

        // El comando en curso de una sesión (una escritura relativa, con el $HOME de la cuenta, que espera a que abra un shell
        // cuyo login se para en una compuerta de la prueba), citado desde otros caminos: ssh_reset_shell de otras claves del
        // mismo destino (otro alias), y ssh_status y ssh_disconnect con el alias cuando su usuario cambió con la sesión
        // abierta. ssh_write_file va sin esperar respuesta (stdio admite varias peticiones a la vez): su descripción se compone
        // antes de que llegue el secreto, y el comando de lectura sale del shell al recibirlo.
        [Fact]
        public async Task ComandoEnCursoDeOtraSesion_ResetPistasYDesconexion_SaleTapado()
        {
            // Arrange: dos alias del mismo usuario@servidor:puerto, cada uno con una copia de la clave (otra ruta: otras claves).
            // Sin NATIVE_SSH_IDENTIDADES, que mandaría sobre los IdentityFile de la configuración (las por defecto, en el
            // directorio de ssh de la prueba, no existen).
            string compuerta = Path.Combine(_directorio, "compuerta");
            string config = Path.Combine(_directorio, "ssh_config");
            _ = await PrepararAsync(new Dictionary<string, string> { ["NATIVE_SSH_CONFIG_SSH"] = config, ["NATIVE_SSH_IDENTIDADES"] = string.Empty });
            SshdLocal sshd = _sshd!.Sshd;
            string claveA = Path.Combine(_directorio, "clave_a");
            string claveB = Path.Combine(_directorio, "clave_b");
            foreach (string copia in (string[])[claveA, claveB])
            {
                File.Copy(sshd.RutaClave, copia);
                File.SetUnixFileMode(copia, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            string Configuracion(string usuario) => $"Host web\n  HostName 127.0.0.1\n  Port {sshd.Puerto}\n  User {usuario}\n  IdentityFile {claveA}\nHost web2\n  HostName 127.0.0.1\n  Port {sshd.Puerto}\n  User {sshd.Usuario}\n  IdentityFile {claveB}\n";
            await File.WriteAllTextAsync(config, Configuracion(sshd.Usuario));
            await File.WriteAllTextAsync(Path.Combine(sshd.HomePruebas, ".bash_profile"), $"while [ -e '{compuerta}' ]; do sleep 0.1; done\n");
            string lectura = await LanzarLecturaAsync("web", "read -r PW; echo leida; exit");
            await _cliente!.EnviarLineaSinRespuestaAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 9101,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "ssh_write_file", ["arguments"] = new JsonObject { ["destino"] = "web", ["ruta"] = "rel.txt", ["contenido"] = "hola\n" } }
            }.ToJsonString());
            JsonNode encolada = await EsperarEstadoAsync(e => e["peticiones"]!.AsArray().Any(p => p!["comando"]!.GetValue<string>().StartsWith("[ssh_write_file]", StringComparison.Ordinal)), "la escritura en la cola");
            string escritura = encolada["peticiones"]!.AsArray().First(p => p!["comando"]!.GetValue<string>().StartsWith("[ssh_write_file]", StringComparison.Ordinal))!["id"]!.GetValue<string>();
            await File.WriteAllTextAsync(compuerta, string.Empty);
            try
            {
                _ = await EnviarSecretoAsync(lectura);
                _ = await EsperarEstadoAsync(e => e["sesiones"]!.AsArray().Any(s => s!["peticionActual"]?.GetValue<string>() == escritura), "la escritura en curso");

                // Act
                (bool _, string reset) = await _cliente.LlamarAsync("ssh_reset_shell", new JsonObject { ["destino"] = "web2" });
                await File.WriteAllTextAsync(config, Configuracion("otro"));
                (bool _, string estadoAlias) = await _cliente.LlamarAsync("ssh_status", new JsonObject { ["destino"] = "web" });
                (bool _, string desconexion) = await _cliente.LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = "web" });

                // Assert
                salida.WriteLine($"ssh_reset_shell: {reset}\nssh_status con alias: {estadoAlias}\nssh_disconnect con alias: {desconexion}");
                // Cada camino por su cuenta: el informe de la prueba dice cuáles fallan.
                using AssertionScope caminos = new();
                Tapado(reset, "ssh_reset_shell de otras claves", "rel.txt");
                Tapado(estadoAlias, "ssh_status con alias", "rel.txt");
                Tapado(desconexion, "ssh_disconnect con alias", "rel.txt");
            }
            finally
            {
                File.Delete(compuerta);
                await File.WriteAllTextAsync(config, Configuracion(sshd.Usuario));
                _ = await _cliente.LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = "web" });
            }
        }
    }
}

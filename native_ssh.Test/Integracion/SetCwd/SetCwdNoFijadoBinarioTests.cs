using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.SetCwd
{
    // Por el binario y stdio, en un mismo turno: un ssh_set_cwd que espera su turno detrás de un comando en marcha y, detrás
    // de él, un ssh_exec, una escritura con ruta relativa y otro ssh_set_cwd relativo, que dependen del directorio. Si el
    // ssh_set_cwd no se fija (el directorio no existe, o lo corta ssh_reset_shell con vaciarCola=true), lo que lo esperaba
    // falla sin enviar nada: no corre en el directorio anterior (antes, 'ssh_set_cwd nuevo' + 'ssh_exec "rm -rf *"' con
    // 'nuevo' mal escrito borraba en el anterior). Por stdio, el transporte retiene lo que depende del directorio hasta que el
    // ssh_set_cwd anterior responde, así que lo que cuenta es el orden de llegada, no el momento en que entra en la herramienta.
    // Lo que llega cuando el ssh_set_cwd ya respondió con su error usa el directorio anterior (el modelo ya tiene ese error).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class SetCwdNoFijadoBinarioTests : IAsyncLifetime
    {
        private static readonly TimeSpan LimiteRespuestas = TimeSpan.FromSeconds(60);

        private readonly SshdPropio _sshd = new(string.Empty);
        private ClienteMcpBinario? _cliente;
        private readonly Dictionary<int, JsonNode> _respuestas = [];
        private int _siguienteEstado = 9100;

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
            }
        }

        private string Destino => _sshd.Sshd.Destino.Clave;

        private static string Linea(int id, string herramienta, JsonObject argumentos) =>
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = herramienta, ["arguments"] = argumentos } }.ToJsonString();

        // Un ssh_status más, y lo que responda el servidor (la respuesta de cualquier llamada anterior, o la de este), por su id.
        private async Task<JsonNode> PedirEstadoAsync()
        {
            JsonNode respuesta = await _cliente!.EnviarLineaAsync(Linea(_siguienteEstado++, "ssh_status", new JsonObject { ["destino"] = Destino }));
            _respuestas[respuesta["id"]!.GetValue<int>()] = respuesta;
            return respuesta;
        }

        // Sigue pidiendo el estado hasta tener las respuestas de 'ids' (stdio responde en orden de terminación), sin pausas fijas,
        // como mucho LimiteRespuestas. El tope es de tiempo, no de vueltas: un ssh_status responde en milisegundos, y lo que
        // tiene que abrir un shell nuevo (tras un reset) tarda más que unos cientos de ellos.
        private async Task EsperarRespuestasAsync(params int[] ids)
        {
            long limite = Environment.TickCount64 + (long)LimiteRespuestas.TotalMilliseconds;
            while (!ids.All(_respuestas.ContainsKey) && Environment.TickCount64 < limite)
                _ = await PedirEstadoAsync();
        }

        // isError: el de la respuesta (sin el campo, false, como la omite el SDK en una respuesta correcta); sin respuesta, true.
        private (bool IsError, string Texto) Respuesta(int id)
        {
            JsonNode? resultado = _respuestas.GetValueOrDefault(id)?["result"];
            string texto = string.Join("\n", resultado?["content"]?.AsArray().Select(b => b?["text"]?.GetValue<string>()) ?? []);
            return (resultado is null || (resultado["isError"]?.GetValue<bool>() ?? false), texto);
        }

        // El directorio de trabajo que dice un ssh_exec 'pwd' (cuando ya no queda nada en vuelo).
        private async Task<string> DirectorioDeTrabajoAsync()
        {
            (bool isError, string pwd) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = Destino, ["comando"] = "pwd", ["esperarSegundos"] = 30 });
            _ = isError.Should().BeFalse(pwd);
            return pwd;
        }

        // Lanza en un turno el ssh_set_cwd y lo que depende de él, detrás de un comando que espera a que exista 'liberar', y
        // espera a ver el ssh_set_cwd en la cola del shell. 'anterior/relativo' existe: el ssh_set_cwd relativo funcionaría si
        // partiera del directorio anterior.
        private async Task<(string Anterior, string Liberar)> LanzarDependientesAsync(string pedido)
        {
            string anterior = Path.Combine(_sshd.Directorio, "anterior");
            _ = Directory.CreateDirectory(Path.Combine(anterior, "relativo"));
            string liberar = Path.Combine(_sshd.Directorio, "liberar");
            (bool isErrorCwd, string cwd) = await _cliente!.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = Destino, ["ruta"] = anterior });
            _ = isErrorCwd.Should().BeFalse(cwd);
            (bool isErrorBloqueo, string bloqueo) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = Destino, ["comando"] = $"until [ -f '{liberar}' ]; do sleep 0.1; done; echo liberado", ["esperarSegundos"] = 0 });
            _ = isErrorBloqueo.Should().BeFalse(bloqueo);
            await _cliente.EnviarLineaSinRespuestaAsync(Linea(9001, "ssh_set_cwd", new JsonObject { ["destino"] = Destino, ["ruta"] = pedido }));
            await _cliente.EnviarLineaSinRespuestaAsync(Linea(9002, "ssh_exec", new JsonObject { ["destino"] = Destino, ["comando"] = "pwd > testigo_del_exec", ["esperarSegundos"] = 30 }));
            await _cliente.EnviarLineaSinRespuestaAsync(Linea(9003, "ssh_write_file", new JsonObject { ["destino"] = Destino, ["ruta"] = "relativa.txt", ["contenido"] = "x\n" }));
            await _cliente.EnviarLineaSinRespuestaAsync(Linea(9004, "ssh_set_cwd", new JsonObject { ["destino"] = Destino, ["ruta"] = "relativo" }));
            for (int i = 0; i < 400; i++)
            {
                JsonNode estado = await PedirEstadoAsync();
                if (estado["id"]!.GetValue<int>() >= 9100 && Respuesta(estado["id"]!.GetValue<int>()).Texto.Contains("\"comandosEnCola\":1", StringComparison.Ordinal))
                    break;
            }

            return (anterior, liberar);
        }

        [Fact]
        public async Task SetCwdAUnDirectorioQueNoExiste_LoQueLoEsperaba_NoCorreEnElAnterior()
        {
            // Arrange
            (string anterior, string liberar) = await LanzarDependientesAsync(Path.Combine(_sshd.Directorio, "no_existe"));

            // Act
            await File.WriteAllTextAsync(liberar, string.Empty);
            await EsperarRespuestasAsync(9001, 9002, 9003, 9004);
            string pwd = await DirectorioDeTrabajoAsync();

            // Assert
            (bool isErrorCwd, string cwd) = Respuesta(9001);
            (bool isErrorExec, string exec) = Respuesta(9002);
            (bool isErrorEscritura, string escritura) = Respuesta(9003);
            (bool isErrorRelativo, string relativo) = Respuesta(9004);
            string visto = $"cwd='{cwd}' exec='{exec}' escritura='{escritura}' relativo='{relativo}' pwd='{pwd}'";
            _ = isErrorCwd.Should().BeTrue(visto);
            _ = File.Exists(Path.Combine(anterior, "testigo_del_exec")).Should().BeFalse("el ssh_exec no corrió en el directorio anterior: " + visto);
            _ = File.Exists(Path.Combine(anterior, "relativa.txt")).Should().BeFalse("la escritura no se hizo en el directorio anterior: " + visto);
            _ = pwd.Should().NotContain(Path.Combine(anterior, "relativo"), "el ssh_set_cwd relativo no partió del directorio anterior: " + visto);
            _ = (isErrorExec, isErrorEscritura, isErrorRelativo).Should().Be((true, true, true), visto);
            _ = exec.Should().Contain("del que dependía no se completó", visto);
            _ = escritura.Should().Contain("del que dependía no se completó", visto);
            _ = relativo.Should().Contain("del que dependía no se completó", visto);
        }

        [Fact]
        public async Task SetCwdQueYaRespondioConError_LoQueLlegaDespues_CorreEnElAnterior()
        {
            // Arrange
            string anterior = Path.Combine(_sshd.Directorio, "anterior");
            _ = Directory.CreateDirectory(anterior);
            (bool isErrorAnterior, string fijado) = await _cliente!.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = Destino, ["ruta"] = anterior });
            _ = isErrorAnterior.Should().BeFalse(fijado);
            (bool isErrorCwd, string cwd) = await _cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = Destino, ["ruta"] = Path.Combine(_sshd.Directorio, "no_existe") });

            // Act
            (bool isErrorExec, string exec) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = Destino, ["comando"] = "pwd > testigo_del_exec", ["esperarSegundos"] = 30 });

            // Assert
            string visto = $"cwd='{cwd}' exec='{exec}'";
            _ = isErrorCwd.Should().BeTrue(visto);
            _ = isErrorExec.Should().BeFalse("un ssh_set_cwd que ya respondió con su error no para lo que llega después: " + visto);
            _ = File.Exists(Path.Combine(anterior, "testigo_del_exec")).Should().BeTrue(visto);
        }

        [Fact]
        public async Task ResetConVaciarCola_LoQueEsperabaAlSetCwd_NoCorreYDiceQueLoParoElReset()
        {
            // Arrange
            string nuevo = Path.Combine(_sshd.Directorio, "nuevo");
            _ = Directory.CreateDirectory(nuevo);
            (string anterior, _) = await LanzarDependientesAsync(nuevo);

            // Act
            JsonNode reset = await _cliente!.EnviarLineaAsync(Linea(9005, "ssh_reset_shell", new JsonObject { ["destino"] = Destino, ["vaciarCola"] = true }));
            _respuestas[reset["id"]!.GetValue<int>()] = reset;
            await EsperarRespuestasAsync(9001, 9002, 9003, 9004, 9005);
            string pwd = await DirectorioDeTrabajoAsync();

            // Assert
            (bool isErrorExec, string exec) = Respuesta(9002);
            (bool isErrorEscritura, string escritura) = Respuesta(9003);
            (bool isErrorRelativo, string relativo) = Respuesta(9004);
            string visto = $"cwd='{Respuesta(9001).Texto}' exec='{exec}' escritura='{escritura}' relativo='{relativo}' reset='{Respuesta(9005).Texto}' pwd='{pwd}'";
            _ = File.Exists(Path.Combine(anterior, "testigo_del_exec")).Should().BeFalse("el ssh_exec no corrió tras el reset: " + visto);
            _ = File.Exists(Path.Combine(nuevo, "testigo_del_exec")).Should().BeFalse(visto);
            _ = File.Exists(Path.Combine(anterior, "relativa.txt")).Should().BeFalse(visto);
            _ = pwd.Should().NotContain(Path.Combine(anterior, "relativo"), visto);
            _ = (isErrorExec, isErrorEscritura, isErrorRelativo).Should().Be((true, true, true), visto);
            _ = exec.Should().Contain("ssh_reset_shell con vaciarCola=true", visto);
            _ = escritura.Should().Contain("ssh_reset_shell con vaciarCola=true", visto);
            _ = relativo.Should().Contain("ssh_reset_shell con vaciarCola=true", visto);
        }

        [Fact]
        public async Task ResetConVaciarColaYUnExecDetrasEnElMismoTurno_ElExecCorreEnElShellNuevo()
        {
            // Arrange: un comando en marcha, que el reset corta.
            string liberar = Path.Combine(_sshd.Directorio, "liberar");
            (bool isErrorBloqueo, string bloqueo) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = Destino, ["comando"] = $"until [ -f '{liberar}' ]; do sleep 0.1; done", ["esperarSegundos"] = 0 });
            _ = isErrorBloqueo.Should().BeFalse(bloqueo);
            for (int i = 0; i < 400; i++)
            {
                JsonNode estado = await PedirEstadoAsync();
                if (estado["id"]!.GetValue<int>() >= 9100 && Respuesta(estado["id"]!.GetValue<int>()).Texto.Contains("\"peticionActual\":\"", StringComparison.Ordinal))
                    break;
            }

            // Act: el reset y, detrás, un ssh_exec, sin esperar a la respuesta del reset.
            await _cliente.EnviarLineaSinRespuestaAsync(Linea(9021, "ssh_reset_shell", new JsonObject { ["destino"] = Destino, ["vaciarCola"] = true }));
            await _cliente.EnviarLineaSinRespuestaAsync(Linea(9022, "ssh_exec", new JsonObject { ["destino"] = Destino, ["comando"] = "echo detras_del_reset", ["esperarSegundos"] = 30 }));
            await EsperarRespuestasAsync(9021, 9022);

            // Assert
            (bool isErrorExec, string exec) = Respuesta(9022);
            string visto = $"exec='{exec}' reset='{Respuesta(9021).Texto}'";
            _ = isErrorExec.Should().BeFalse(visto);
            _ = exec.Should().Contain("detras_del_reset", visto).And.Contain("\"estado\":\"Completado\"", visto);
        }

        [Fact]
        public async Task ResetConVaciarCola_UnSetCwdQueEsperabaAUnExecEnCurso_NoLlegaAlShellNuevo()
        {
            // Arrange: por stdio, el ssh_set_cwd espera (como barrera) a que responda el ssh_exec que llegó antes; el reset corta
            // ese ssh_exec, y el ssh_set_cwd entra en la herramienta después del reset, aunque llegó antes que él.
            string anterior = Path.Combine(_sshd.Directorio, "anterior");
            _ = Directory.CreateDirectory(anterior);
            string nuevo = Path.Combine(_sshd.Directorio, "nuevo");
            _ = Directory.CreateDirectory(nuevo);
            string liberar = Path.Combine(_sshd.Directorio, "liberar");
            (bool isErrorAnterior, string fijado) = await _cliente!.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = Destino, ["ruta"] = anterior });
            _ = isErrorAnterior.Should().BeFalse(fijado);
            await _cliente.EnviarLineaSinRespuestaAsync(Linea(9011, "ssh_exec", new JsonObject { ["destino"] = Destino, ["comando"] = $"until [ -f '{liberar}' ]; do sleep 0.1; done; echo liberado", ["esperarSegundos"] = 30 }));
            await _cliente.EnviarLineaSinRespuestaAsync(Linea(9012, "ssh_set_cwd", new JsonObject { ["destino"] = Destino, ["ruta"] = nuevo }));
            for (int i = 0; i < 400; i++)
            {
                JsonNode estado = await PedirEstadoAsync();
                if (estado["id"]!.GetValue<int>() >= 9100 && Respuesta(estado["id"]!.GetValue<int>()).Texto.Contains("\"peticionActual\":\"", StringComparison.Ordinal))
                    break;
            }

            // Act
            JsonNode reset = await _cliente.EnviarLineaAsync(Linea(9015, "ssh_reset_shell", new JsonObject { ["destino"] = Destino, ["vaciarCola"] = true }));
            _respuestas[reset["id"]!.GetValue<int>()] = reset;
            await EsperarRespuestasAsync(9011, 9012, 9015);
            string pwd = await DirectorioDeTrabajoAsync();

            // Assert
            (bool isErrorCwd, string cwd) = Respuesta(9012);
            string visto = $"exec='{Respuesta(9011).Texto}' cwd='{cwd}' reset='{Respuesta(9015).Texto}' pwd='{pwd}'";
            _ = pwd.Should().Contain(anterior, "el ssh_set_cwd que llegó antes del reset no llegó al shell nuevo: " + visto).And.NotContain(nuevo, visto);
            _ = isErrorCwd.Should().BeTrue(visto);
            _ = cwd.Should().Contain("ssh_reset_shell con vaciarCola=true", visto);
        }
    }
}

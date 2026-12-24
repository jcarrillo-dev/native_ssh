using System.Linq;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Por el binario, los caminos vecinos de lo que espera a un cambio de estado del mismo turno: una entrada con secreto
    // (ssh_input, que no lleva destino y depende de la marca) detrás de un ssh_set_readonly que falla no llega al shell ni sale en
    // ninguna respuesta; un ssh_reset_shell sin sesión que cerrar responde sin error y lo de detrás sigue; y la cancelación por el
    // cliente (notifications/cancelled) de un ssh_set_cwd que espera en el mismo turno hace fallar lo que dependía de él con el
    // texto de la cancelación, gane el aviso a las llegadas o el filtro.
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests
    {
        [Fact]
        public async Task SoloLecturaQueFalla_LaEntradaConSecretoDeDetrasNoLlegaAlShell()
        {
            // Arrange: un comando que espera una línea y la escribe en un archivo, ya en marcha (se espera a su marca de salida).
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            const string Secreto = "QZsecretoVecinoR20e";
            string ruta = Path.Combine(e.Sshd.Directorio, "entrada_tras_solo_lectura.txt");
            (bool isErrorExec, string exec) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"echo esperando_entrada; read -r X; echo \"leido=$X\" > '{ruta}'", ["esperarSegundos"] = 0 });
            _ = isErrorExec.Should().BeFalse(exec);
            string peticion = RegexIdPeticion().Match(exec).Groups["id"].Value;
            _ = peticion.Should().NotBeEmpty(exec);
            string salida = string.Empty;
            long limite = Environment.TickCount64 + (long)LimiteRespuestas.TotalMilliseconds;
            while (!salida.Contains("esperando_entrada", StringComparison.Ordinal) && Environment.TickCount64 < limite)
                (_, salida) = await e.Cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = peticion, ["esperarSegundos"] = 1 });
            _ = salida.Should().Contain("esperando_entrada");

            // Act: en el mismo turno, un ssh_set_readonly que no marca (argumento desconocido) y la entrada con el secreto.
            await e.Cliente.EnviarLineasJuntasAsync(
                Entorno.Linea(IdPrimera, "ssh_set_readonly", new JsonObject { ["destino"] = e.Destino, ["activo"] = true }),
                Entorno.Linea(IdDetras, "ssh_input", new JsonObject { ["id"] = peticion, ["texto"] = Secreto, ["secreto"] = true }));
            await e.EsperarAsync(() => e.RespuestasCon(IdPrimera).Count > 0 && e.RespuestasCon(IdDetras).Count > 0);
            (bool isError, string entrada) = e.Respuesta(IdDetras);
            (_, string tras) = await e.Cliente.LlamarAsync("ssh_cancel", new JsonObject { ["id"] = peticion });

            // Assert
            _salida.WriteLine($"DESENLACE caso=entrada_secreta_tras_solo_lectura error={isError} archivo={File.Exists(ruta)} entrada='{entrada}'");
            _ = isError.Should().BeTrue(entrada);
            _ = entrada.Should().StartWith("No se ha enviado nada: el ssh_set_readonly lanzado antes que esta llamada no marcó nada");
            _ = File.Exists(ruta).Should().BeFalse("la entrada no llegó al shell: el read sigue esperando");
            _ = e.Cliente.Salida.Should().NotContain(Secreto, "el secreto no sale en ninguna respuesta");
            _ = tras.Should().NotContain(Secreto);
        }

        // Lo mismo, mirando la memoria del proceso: la entrada rechazada en el filtro no deja su secreto (el transporte lo apartó y
        // se pone a cero al responder; ninguna sesión lo tomó). Como SecretoEnMemoriaTests, con el escáner de /proc/<pid>/mem.
        [Fact]
        public async Task SoloLecturaQueFalla_LaEntradaConSecretoDeDetras_NoQuedaEnMemoria()
        {
            // Arrange
            using SshdPropio sshd = new(string.Empty);
            string destino = sshd.Sshd.Destino.Clave;
            string secreto = $"QZM{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = sshd.Sshd.RutaClave,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1"
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo esperando_entrada; read -rs x; unset x", ["esperarSegundos"] = 0 });
            string peticion = RegexIdPeticion().Match(exec).Groups["id"].Value;
            string salida = string.Empty;
            long limite = Environment.TickCount64 + (long)LimiteRespuestas.TotalMilliseconds;
            while (!salida.Contains("esperando_entrada", StringComparison.Ordinal) && Environment.TickCount64 < limite)
                (_, salida) = await cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = peticion, ["esperarSegundos"] = 1 });

            // Act
            await cliente.EnviarLineasJuntasAsync(
                Entorno.Linea(IdPrimera, "ssh_set_readonly", new JsonObject { ["destino"] = destino, ["activo"] = true }),
                Entorno.Linea(IdDetras, "ssh_input", new JsonObject { ["id"] = peticion, ["texto"] = secreto, ["secreto"] = true }));
            (bool isErrorCancel, string cancelado) = await cliente.LlamarAsync("ssh_cancel", new JsonObject { ["id"] = peticion });
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> apariciones = EscanerMemoria.Buscar(cliente.Pid, secreto);
            foreach (string aparicion in apariciones)
                _salida.WriteLine($"en reposo: {aparicion}");

            // Assert
            _ = salida.Should().Contain("esperando_entrada");
            _ = isErrorCancel.Should().BeFalse(cancelado);
            _ = cliente.Salida.Should().Contain("No se ha enviado nada: el ssh_set_readonly lanzado antes que esta llamada no marc").And.NotContain(secreto);
            _ = apariciones.Should().BeEmpty("la entrada rechazada en el filtro no deja su secreto en la memoria");
        }

        // El manejador de notifications/cancelled lee cada cancelación (también en el AOT, con NATIVE_SSH_BINARIO): una de un id
        // que ya respondió, una de un id que no existe y una que no se entiende se atienden o se ignoran sin que el manejador lance
        // (el SDK lo diría en el log: «… message handler … failed.», como aviso) y el binario sigue respondiendo. La traza interna
        // del binario de pruebas sí nombra la JsonException que el manejador atrapa al leer la que no se entiende.
        [Fact]
        public async Task CancelacionesDelCliente_ElBinarioLasLeeSinErrores()
        {
            // Arrange: sin sshd (la cancelación no conecta).
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>());
            (bool isErrorAntes, string antes) = await cliente.LlamarAsync("ssh_guide", []);

            // Act
            await cliente.EnviarLineasJuntasAsync(
                "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":2,\"reason\":\"prueba\"}}",
                "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":\"no-existe\"}}",
                "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":true}}");
            (bool isErrorDespues, string despues) = await cliente.LlamarAsync("ssh_guide", []);
            string errores = await cliente.TerminarAsync();

            // Assert
            _salida.WriteLine($"stderr: {errores}");
            _ = isErrorAntes.Should().BeFalse(antes);
            _ = isErrorDespues.Should().BeFalse(despues);
            _ = errores.Should().NotContain("message handler", "ninguna cancelación hace lanzar al manejador").And.NotContain("fail:").And.NotContain("crit:");
        }

        [Fact]
        public async Task ResetSinSesion_LoDeDetrasLlegaAlServidor()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string ruta = Path.Combine(e.Sshd.Directorio, "tras_el_reset_sin_sesion.txt");

            // Act
            await e.Cliente.EnviarLineasJuntasAsync(
                Entorno.Linea(IdPrimera, "ssh_reset_shell", new JsonObject { ["destino"] = e.Destino }),
                Entorno.Linea(IdDetras, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"touch '{ruta}'", ["esperarSegundos"] = 30 }));
            await e.EsperarAsync(() => e.RespuestasCon(IdPrimera).Count > 0 && e.RespuestasCon(IdDetras).Count > 0);

            // Assert
            (bool isErrorA, string a) = e.Respuesta(IdPrimera);
            (bool isErrorB, string b) = e.Respuesta(IdDetras);
            _ = isErrorA.Should().BeFalse(a);
            _ = a.Should().Contain("No había sesión");
            _ = isErrorB.Should().BeFalse(b);
            _ = File.Exists(ruta).Should().BeTrue("el reset no tenía shell que cerrar, sin error: lo de detrás sigue");
        }

        // Un ssh_exec corto ocupa la cola; detrás, un ssh_set_cwd (que lo espera como barrera), su cancelación por el cliente y un
        // ssh_exec que depende del directorio, todo en una escritura. Lo de detrás falla y dice que el cliente canceló el
        // ssh_set_cwd, tanto si la cancelación llega antes de que el SDK lleve el ssh_set_cwd al filtro (la suelta el aviso a las
        // llegadas) como si llega mientras espera en él.
        [Fact]
        public async Task SetCwdCanceladoEnElMismoTurno_LoDeDetrasFallaYDiceQueLoCanceloElCliente()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string directorio = $"{await HomeAsync(e)}/cancelado_r20e";
            (bool isErrorDir, string dir) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"mkdir -p '{directorio}'", ["esperarSegundos"] = 30 });
            _ = isErrorDir.Should().BeFalse(dir);
            Dictionary<string, int> desenlaces = [];
            List<string> vistos = [];

            // Act
            for (int r = 0; r < 10; r++)
            {
                int idA = 61000 + (r * 3);
                int idB = idA + 1;
                int idC = idA + 2;
                await e.Cliente.EnviarLineasJuntasAsync(
                    Entorno.Linea(idA, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "sleep 1", ["esperarSegundos"] = 30 }),
                    Entorno.Linea(idB, "ssh_set_cwd", new JsonObject { ["destino"] = e.Destino, ["ruta"] = directorio }),
                    $"{{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{{\"requestId\":{idB},\"reason\":\"prueba\"}}}}",
                    Entorno.Linea(idC, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "echo \"PWD:$(pwd)\"", ["esperarSegundos"] = 30 }));
                await e.EsperarAsync(() => e.RespuestasCon(idA).Count > 0 && e.RespuestasCon(idC).Count > 0);
                (bool isErrorC, string c) = e.Respuesta(idC);
                string desenlace = isErrorC && c.Contains("el cliente lo canceló, sin respuesta", StringComparison.Ordinal) ? "fallo_por_la_cancelacion"
                    : c.Contains($"PWD:{directorio}", StringComparison.Ordinal) ? "corrio_en_el_nuevo"
                    : isErrorC ? "otro_error"
                    : "corrio_en_otro";
                desenlaces[desenlace] = desenlaces.GetValueOrDefault(desenlace) + 1;
                vistos.Add($"ronda {r}: {desenlace}: respuestas del set_cwd={e.RespuestasCon(idB).Count} C='{c}'");
            }

            // Assert
            _salida.WriteLine($"RESULTADO setcwd_cancelado_mismo_turno: {string.Join("; ", desenlaces.Select(p => $"{p.Key}={p.Value}"))}");
            foreach (string visto in vistos)
                _salida.WriteLine(visto);
            _ = desenlaces.GetValueOrDefault("fallo_por_la_cancelacion").Should().Be(10, string.Join(" | ", vistos.Take(3)));
        }
    }
}

using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Por el binario y stdio, en un mismo turno (las dos líneas en una sola escritura de stdin): lo que espera a un
    // ssh_set_readonly, un ssh_disconnect o un ssh_reset_shell que no se completa, antes de su herramienta (un argumento
    // desconocido o mal escrito, una clave repetida que rechaza el transporte, una errata en el nombre de la herramienta) o
    // dentro (destino vacío o nulo, un nombre que no se resuelve), no llega al servidor y su respuesta lo dice. Cada forma de
    // fallar de ssh_set_readonly (también un argumento en plural o con mayúsculas), y un argumento desconocido en ssh_disconnect
    // y en ssh_reset_shell, varias rondas, con un ssh_exec o una escritura detrás; y, aparte, con un receptor TCP que cuenta las
    // conexiones. El oráculo es el servidor: el archivo que crearía lo de detrás, o la conexión que abriría. Antes lo de detrás
    // esperaba a que la primera respondiera y seguía.
    // Los controles: lo que se lanza cuando la primera ya respondió con su error sigue (el límite), y ssh_disconnect sin
    // conexión que cerrar deja seguir a lo de detrás.
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests
    {
        // Un receptor TCP en 127.0.0.1 que solo cuenta las conexiones que le llegan y las cierra (no habla SSH), en un puerto del
        // bloque manual de las pruebas.
        private sealed class ReceptorTcp : IDisposable
        {
            private readonly TcpListener _escucha;
            private readonly Task _bucle;
            private int _conexiones;

            private ReceptorTcp(TcpListener escucha)
            {
                _escucha = escucha;
                _bucle = Task.Run(AceptarAsync);
            }

            public int Puerto => ((IPEndPoint)_escucha.LocalEndpoint).Port;

            public int Conexiones => Volatile.Read(ref _conexiones);

            public static ReceptorTcp Escuchar() => new(PuertosPruebas.Ocupar(IPAddress.Loopback));

            private async Task AceptarAsync()
            {
                try
                {
                    while (true)
                    {
                        using TcpClient cliente = await _escucha.AcceptTcpClientAsync();
                        _ = Interlocked.Increment(ref _conexiones);
                    }
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    // Flujo normal: Dispose para la escucha y la aceptación en curso termina con su error.
                }
            }

            public void Dispose()
            {
                _escucha.Stop();
                _ = _bucle.Wait(TimeSpan.FromSeconds(10));
            }
        }

        // Un ssh_set_readonly y, detrás, una escritura a un servidor que solo cuenta conexiones (no hace falta sshd: se mira si la
        // escritura intenta conectar). Con el ssh_set_readonly válido, la escritura se rechaza sin conectar (el control); con uno
        // que falla, tampoco conecta.
        [Theory]
        [InlineData("control")]
        [InlineData("nombre_parametro")]
        [InlineData("argumento_extra")]
        [InlineData("destino_vacio")]
        [InlineData("clave_repetida")]
        public async Task SoloLecturaQueFalla_LaEscrituraDeDetrasNoAbreNingunaConexion(string variante)
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            using ReceptorTcp receptor = ReceptorTcp.Escuchar();
            string servidor = $"127.0.0.1:{receptor.Puerto}";
            string primera = variante switch
            {
                "control" => Entorno.Linea(IdPrimera, "ssh_set_readonly", new JsonObject { ["destino"] = servidor }),
                "nombre_parametro" => Entorno.Linea(IdPrimera, "ssh_set_readonly", new JsonObject { ["destinos"] = servidor }),
                "argumento_extra" => Entorno.Linea(IdPrimera, "ssh_set_readonly", new JsonObject { ["destino"] = "*", ["extra"] = true }),
                "destino_vacio" => Entorno.Linea(IdPrimera, "ssh_set_readonly", new JsonObject { ["destino"] = string.Empty }),
                _ => $"{{\"jsonrpc\":\"2.0\",\"id\":{IdPrimera},\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_set_readonly\",\"arguments\":{{\"destino\":\"*\",\"destino\":\"*\"}}}}}}"
            };
            string escritura = Entorno.Linea(IdDetras, "ssh_write_file", new JsonObject { ["destino"] = $"ana@{servidor}", ["ruta"] = "/tmp/ns_escritura_detras.txt", ["contenido"] = "detras\n" });

            // Act
            await e.Cliente.EnviarLineasJuntasAsync(primera, escritura);
            await e.EsperarAsync(() => e.RespuestasCon(IdPrimera).Count > 0 && e.RespuestasCon(IdDetras).Count > 0);

            // Assert
            (bool isError, string texto) = e.Respuesta(IdDetras);
            int conexiones = receptor.Conexiones;
            _salida.WriteLine($"DESENLACE caso=solo_lectura_tcp variante={variante} conexiones={conexiones} error={isError}");
            _ = e.RespuestasCon(IdDetras).Should().ContainSingle();
            _ = conexiones.Should().Be(0, $"la escritura de detrás no llega a conectar: '{texto}'");
            _ = isError.Should().BeTrue(texto);
            if (variante != "control")
                _ = texto.Should().StartWith("No se ha enviado nada");
        }

        // La llamada que falla en cada variante, o null si es la línea cruda de la clave repetida.
        private static (string Herramienta, JsonObject Argumentos)? PrimeraQueFalla(string variante, string destino) => variante switch
        {
            "arg_desconocido" => ("ssh_set_readonly", new JsonObject { ["destino"] = destino, ["activo"] = true }),
            "destinoo" => ("ssh_set_readonly", new JsonObject { ["destino"] = destino, ["destinoo"] = "x" }),
            "destinos" => ("ssh_set_readonly", new JsonObject { ["destinos"] = destino }),
            "Destino" => ("ssh_set_readonly", new JsonObject { ["Destino"] = destino }),
            "destino_nulo" => ("ssh_set_readonly", new JsonObject { ["destino"] = null }),
            "destino_vacio" => ("ssh_set_readonly", new JsonObject { ["destino"] = string.Empty }),
            "dns" => ("ssh_set_readonly", new JsonObject { ["destino"] = "ana@servidor-con-errata.invalid" }),
            "nombre_herramienta" => ("ssh_set_read_only", new JsonObject { ["destino"] = destino }),
            "disconnect_arg_desconocido" => ("ssh_disconnect", new JsonObject { ["destino"] = destino, ["forzar"] = true }),
            "reset_arg_desconocido" => ("ssh_reset_shell", new JsonObject { ["destino"] = destino, ["vaciarcola"] = true }),
            _ => null
        };

        // Las variantes con un sshd de verdad. Lo de detrás, en las rondas pares un ssh_exec que crea un archivo y en las impares
        // una escritura de ese archivo; el desenlace se mira en el servidor (si el archivo existe) y en la respuesta.
        [Theory]
        [InlineData("arg_desconocido", 10)]
        [InlineData("destinoo", 20)]
        [InlineData("destinos", 10)]
        [InlineData("Destino", 20)]
        [InlineData("destino_nulo", 10)]
        [InlineData("destino_vacio", 10)]
        [InlineData("dns", 6)]
        [InlineData("nombre_herramienta", 20)]
        [InlineData("clave_repetida", 10)]
        [InlineData("disconnect_arg_desconocido", 10)]
        [InlineData("reset_arg_desconocido", 10)]
        public async Task CambioDeEstadoQueFalla_LoDeDetrasNoLlegaAlServidor(string variante, int rondas)
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            Dictionary<string, int> desenlaces = [];
            List<string> vistos = [];

            // Act
            for (int r = 0; r < rondas; r++)
            {
                // La sesión (y su shell) abiertos antes de cada ronda: ssh_disconnect y ssh_reset_shell tienen qué cerrar.
                (bool isErrorAbrir, string abrir) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "true", ["esperarSegundos"] = 30 });
                _ = isErrorAbrir.Should().BeFalse(abrir);
                string ruta = Path.Combine(e.Sshd.Directorio, $"detras_{variante}_{r}.txt");
                int idA = 60000 + (r * 2);
                int idB = idA + 1;
                string primera = PrimeraQueFalla(variante, e.Destino) is { } p
                    ? Entorno.Linea(idA, p.Herramienta, p.Argumentos)
                    : $"{{\"jsonrpc\":\"2.0\",\"id\":{idA},\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_set_readonly\",\"arguments\":{{\"destino\":\"{e.Destino}\",\"destino\":\"{e.Destino}\"}}}}}}";
                string detras = r % 2 == 0
                    ? Entorno.Linea(idB, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"touch '{ruta}'", ["esperarSegundos"] = 30 })
                    : Entorno.Linea(idB, "ssh_write_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta, ["contenido"] = "detras\n" });
                await e.Cliente.EnviarLineasJuntasAsync(primera, detras);
                await e.EsperarAsync(() => e.RespuestasCon(idA).Count > 0 && e.RespuestasCon(idB).Count > 0);
                (bool isErrorB, string b) = e.Respuesta(idB);
                bool isEnElServidor = File.Exists(ruta);
                string desenlace = isEnElServidor ? "llego_al_servidor"
                    : isErrorB && b.StartsWith("No se ha enviado nada", StringComparison.Ordinal) ? "no_llego"
                    : e.RespuestasCon(idB).Count == 0 ? "sin_respuesta"
                    : "otro";
                desenlaces[desenlace] = desenlaces.GetValueOrDefault(desenlace) + 1;
                vistos.Add($"ronda {r}: {desenlace}: B='{b}'");
            }

            // Assert
            _salida.WriteLine($"RESULTADO cambio_fallido variante={variante}: {string.Join("; ", desenlaces.Select(p => $"{p.Key}={p.Value}"))}");
            _ = desenlaces.GetValueOrDefault("no_llego").Should().Be(rondas, "lo de detrás no llega al servidor y su respuesta lo dice: " + string.Join(" | ", vistos.Take(3)));
        }

        // El control de cuándo llega: lo que se lanza cuando el ssh_set_readonly ya respondió con su error no lo espera y llega
        // al servidor (su respuesta ya dijo que no marcó nada). Es el límite «ya respondió».
        [Fact]
        public async Task SoloLecturaQueYaRespondioConError_LoQueSeLanzaDespuesLlegaAlServidor()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string ruta = Path.Combine(e.Sshd.Directorio, "tras_la_respuesta.txt");

            // Act
            (bool isErrorA, string a) = await e.Cliente.LlamarAsync("ssh_set_readonly", new JsonObject { ["destino"] = e.Destino, ["activo"] = true });
            (bool isErrorB, string b) = await e.Cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta, ["contenido"] = "x\n" });

            // Assert
            _ = isErrorA.Should().BeTrue(a);
            _ = isErrorB.Should().BeFalse(b);
            _ = File.Exists(ruta).Should().BeTrue("la escritura llegó cuando ssh_set_readonly ya había respondido con su error");
        }

        // ssh_disconnect sin conexión que cerrar responde sin error («No había conexión»): lo de detrás, que esperaba a una conexión
        // nueva, sigue y la abre.
        [Fact]
        public async Task DisconnectSinConexion_LoDeDetrasLlegaAlServidor()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string ruta = Path.Combine(e.Sshd.Directorio, "tras_el_disconnect_sin_conexion.txt");

            // Act
            await e.Cliente.EnviarLineasJuntasAsync(
                Entorno.Linea(IdPrimera, "ssh_disconnect", new JsonObject { ["destino"] = e.Destino }),
                Entorno.Linea(IdDetras, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"touch '{ruta}'", ["esperarSegundos"] = 30 }));
            await e.EsperarAsync(() => e.RespuestasCon(IdPrimera).Count > 0 && e.RespuestasCon(IdDetras).Count > 0);

            // Assert
            (bool isErrorA, string a) = e.Respuesta(IdPrimera);
            (bool isErrorB, string b) = e.Respuesta(IdDetras);
            _ = isErrorA.Should().BeFalse(a);
            _ = a.Should().Contain("No había conexión");
            _ = isErrorB.Should().BeFalse(b);
            _ = File.Exists(ruta).Should().BeTrue("el ssh_disconnect no tenía nada que cerrar, sin error: lo de detrás sigue");
        }
    }
}

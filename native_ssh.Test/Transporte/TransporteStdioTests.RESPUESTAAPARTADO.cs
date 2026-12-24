using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Lo apartado con el id en vuelo hasta la respuesta: las llamadas X ya tomaron y usaron lo suyo (el secreto de un
    // ssh_input, reclamado; el contenido grande de un ssh_write_file, tomado y soltado al terminar su herramienta) y sus
    // respuestas aún no han salido. X' con los mismos ids se rechazan con -32600 y lo suyo se suelta; al salir las respuestas
    // de X no queda nada de ninguna, y X'' con los mismos ids se entregan con lo suyo limpio: el secreto, sin rechazo, y el
    // contenido, en la bandeja. Antes esta ventana (el filtro de X ya había salido) no rechazaba X', que llegaba al SDK.
    public sealed partial class TransporteStdioTests
    {
        [Fact]
        public async Task IdReutilizadoConLaRespuestaPendiente_LoApartadoSeSueltaYElDeDespuesDeLaRespuestaVaLimpio()
        {
            // Arrange
            string raiz = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_stdio_apartado_{Guid.NewGuid():N}")).FullName;
            try
            {
                string rutaBandeja = Path.Combine(raiz, "bandeja");
                BandejaLocal.Crear(rutaBandeja, raiz, Environment.UserName).Asegurar();
                LlegadasPeticiones llegadas = new(TimeProvider.System);
                SecretosEntrantes secretos = new();
                ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(rutaBandeja, raiz, Environment.UserName), umbral: 1024);
                Pipe entrada = new();
                MemoryStream salida = new();
                await using TransporteStdio transporte = new(entrada.Reader.AsStream(), salida, llegadas, null, secretos, contenidos);
                using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(15));
                string Escritura(char letra) => Linea(5, "ssh_write_file", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/tmp/x\",\"contenido\":\"{new string(letra, 2048)}\"}}");
                string Entrada(string texto) => Linea(6, "ssh_input", $"{{\"id\":\"1\",\"texto\":\"{texto}\",\"secreto\":true}}");
                _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(Escritura('A') + "\n" + Entrada("SECRETO-UNO") + "\n"), plazo.Token);
                JsonRpcRequest escritura = (JsonRpcRequest)await transporte.MessageReader.ReadAsync(plazo.Token);
                JsonRpcRequest entradaSecreta = (JsonRpcRequest)await transporte.MessageReader.ReadAsync(plazo.Token);
                ContenidoVolcado volcadoX = ContenidosEntrantes.Obtener(escritura.Context?.Items)!.Tomar(new RequestId(5));
                contenidos.Soltar(volcadoX);
                SecretoApartado secretoX = secretos.Tomar(entradaSecreta.Context?.Items, new RequestId(6))!;
                string? rechazoX = secretoX.Reclamar();

                // Act: X' con los dos ids y las respuestas de X pendientes, con un ping de marca detrás; después, las respuestas
                // de X y X''.
                _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(Escritura('B') + "\n" + Entrada("SECRETO-DOS") + "\n" + LineaPingMarca + "\n"), plazo.Token);
                JsonRpcMessage trasLaReutilizacion = await transporte.MessageReader.ReadAsync(plazo.Token);
                (int Vivos, int Pendientes) conLasRespuestasPendientes = (contenidos.Vivos, secretos.Pendientes);
                await transporte.SendMessageAsync(new JsonRpcResponse { Id = new RequestId(5), Result = new JsonObject() }, plazo.Token);
                await transporte.SendMessageAsync(new JsonRpcResponse { Id = new RequestId(6), Result = new JsonObject() }, plazo.Token);
                (int Vivos, int Pendientes) trasLasRespuestas = (contenidos.Vivos, secretos.Pendientes);
                _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(Escritura('C') + "\n" + Entrada("SECRETO-TRES") + "\n"), plazo.Token);
                JsonRpcRequest escrituraTras = (JsonRpcRequest)await transporte.MessageReader.ReadAsync(plazo.Token);
                JsonRpcRequest entradaTras = (JsonRpcRequest)await transporte.MessageReader.ReadAsync(plazo.Token);
                ContenidoVolcado? volcadoTras = ContenidosEntrantes.Obtener(escrituraTras.Context?.Items);
                SecretoApartado? secretoTras = secretos.Tomar(entradaTras.Context?.Items, new RequestId(6));
                string? rechazoTras = secretoTras?.Reclamar();
                string textoTras = secretoTras is null ? string.Empty : Encoding.UTF8.GetString(secretoTras.Bytes);
                await entrada.Writer.CompleteAsync();

                // Assert
                _ = rechazoX.Should().BeNull();
                _ = trasLaReutilizacion.Should().BeOfType<JsonRpcRequest>().Which.Method.Should().Be("ping", "las dos X' llegaron con las respuestas de X pendientes: se rechazan");
                _ = Rechazos(salida).Select(r => JsonNode.Parse(r)!["id"]!.GetValue<int>()).Should().Equal(5, 6);
                _ = conLasRespuestasPendientes.Should().Be((0, 1), "lo de X' se soltó al rechazarla, y lo de X solo sigue anotado su secreto, hasta su respuesta");
                _ = trasLasRespuestas.Should().Be((0, 0));
                _ = new[] { escrituraTras.Id, entradaTras.Id }.Should().Equal(new RequestId(5), new RequestId(6));
                _ = volcadoTras.Should().NotBeNull();
                _ = volcadoTras!.Rechazo.Should().BeNull();
                _ = rechazoTras.Should().BeNull("X'' llegó con el id ya libre: su secreto no está envenenado");
                _ = textoTras.Should().Be("SECRETO-TRES");
            }
            finally
            {
                Directory.Delete(raiz, recursive: true);
            }
        }
    }
}

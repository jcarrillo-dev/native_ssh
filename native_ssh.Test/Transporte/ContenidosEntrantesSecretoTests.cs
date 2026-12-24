using System.Text;
using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Un ssh_write_file con un 'contenido' que se volcaría a la bandeja y además 'secreto' y 'texto' (lo que antes se apartaba
    // de la cola del búfer tras el volcado): ahora se rechaza por su forma ANTES del volcado, en stdio y en HTTP. No se llega a
    // pedir la bandeja (ni un archivo con el contenido), el SDK no recibe nada y el búfer queda a cero.
    public sealed class ContenidosEntrantesSecretoTests : IDisposable
    {
        private const string Secreto = "CLAVE_EN_UNA_ESCRITURA_55120";
        private readonly string _bandeja = Directory.CreateTempSubdirectory("ns_esc_secreto_").FullName;
        private int _bandejasPedidas;

        public void Dispose() => Directory.Delete(_bandeja, recursive: true);

        private ContenidosEntrantes Nuevo() => new(() =>
        {
            _ = Interlocked.Increment(ref _bandejasPedidas);
            return BandejaLocal.Crear(_bandeja, Path.GetTempPath(), Environment.UserName);
        }, 1024);

        private static string Linea() =>
            $"{{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"a@b\",\"ruta\":\"/tmp/x\",\"contenido\":\"{new string('C', 4096)}\",\"secreto\":true,\"texto\":\"{Secreto}\"}}}}}}";

        // El texto del error tal como lo lee el cliente (el JSON escapa las comillas simples).
        private static string? MensajeDeError(string respuesta)
        {
            using JsonDocument documento = JsonDocument.Parse(respuesta);
            return documento.RootElement.GetProperty("error").GetProperty("message").GetString();
        }

        [Fact]
        public async Task PorStdio_SeRechazaAntesDelVolcado()
        {
            // Arrange
            ContenidosEntrantes contenidos = Nuevo();
            MemoryStream salida = new();
            TransporteStdio transporte = new(new EntradaEnTrozosStream(Encoding.UTF8.GetBytes(Linea() + "\n"), 4096), salida, null, null, new SecretosEntrantes(), contenidos);
            List<JsonRpcMessage> mensajes = [];

            // Act
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                mensajes.Add(mensaje);
            string respuesta = Encoding.UTF8.GetString(salida.ToArray());

            // Assert
            _ = mensajes.Should().BeEmpty();
            _ = respuesta.Should().NotContain(Secreto);
            _ = MensajeDeError(respuesta).Should().Be(SecretosEntrantes.MensajeArgumentosConSecreto);
            _ = Volatile.Read(ref _bandejasPedidas).Should().Be(0, "se rechaza antes de volcar el contenido");
            _ = contenidos.Vivos.Should().Be(0);
            _ = transporte.BuferParaPruebas.IndexOfAnyExcept((byte)0).Should().Be(-1);
            await transporte.DisposeAsync();
        }

        [Fact]
        public async Task PorHttp_SeRechazaAntesDelVolcado()
        {
            // Arrange
            ContenidosEntrantes contenidos = Nuevo();
            byte[] cuerpo = Encoding.UTF8.GetBytes(Linea());
            Microsoft.AspNetCore.Http.DefaultHttpContext contexto = new();
            contexto.Request.Method = "POST";
            contexto.Request.Body = new MemoryStream(cuerpo);
            contexto.Request.ContentLength = cuerpo.Length;
            contexto.Response.Body = new MemoryStream();
            bool isEntregado = false;

            // Act
            await FiltroEntradaHttp.ProcesarAsync(contexto, () =>
            {
                isEntregado = true;
                return Task.CompletedTask;
            }, contenidos);
            string respuesta = Encoding.UTF8.GetString(((MemoryStream)contexto.Response.Body).ToArray());

            // Assert
            _ = isEntregado.Should().BeFalse("el SDK no recibe el mensaje");
            _ = contexto.Response.StatusCode.Should().Be(400);
            _ = respuesta.Should().NotContain(Secreto);
            _ = MensajeDeError(respuesta).Should().Be(SecretosEntrantes.MensajeArgumentosConSecreto);
            _ = Volatile.Read(ref _bandejasPedidas).Should().Be(0, "se rechaza antes de volcar el contenido");
            _ = contenidos.Vivos.Should().Be(0);
        }
    }
}

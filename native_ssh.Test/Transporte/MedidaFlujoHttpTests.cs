using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Transporte
{
    // Contrato del SDK del que depende la seguridad de ssh_input por HTTP (medido): con el
    // transporte HTTP del producto (Arranque.ConTransporteHttp: sin estado, así que cada petición HTTP es su propia sesión y
    // su propio servidor), el filtro de mensaje entrante corre en el flujo asíncrono (ExecutionContext) de la petición HTTP
    // que trajo el mensaje. FiltroEntradaHttp deja el secreto apartado en SecretosEntrantes.ActualHttp (un AsyncLocal) y
    // FiltroSecretos lo toma ahí. Falla si el producto deja de ser sin estado o si una versión del SDK deja de procesar el
    // mensaje en el flujo de su petición: el secreto no llegaría a su llamada, o llegaría a la de otra petición con el mismo id.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class MedidaFlujoHttpTests
    {
        private const string ContratoRoto = "CONTRATO DEL SDK ROTO: en modo sin estado, el filtro de mensaje entrante ya no corre en el ExecutionContext de la petición HTTP que trajo el mensaje. SecretosEntrantes.ActualHttp depende de ello: el secreto apartado de un ssh_input no llegaría a su llamada o llegaría a la de otra petición con el mismo id. Revisa FiltroEntradaHttp/FiltroSecretos antes de actualizar el SDK";

        private const string SinEstadoRoto = "EL TRANSPORTE HTTP YA NO ES SIN ESTADO (Arranque.ConTransporteHttp): con sesiones, el mensaje puede procesarse fuera del flujo de su petición y SecretosEntrantes.ActualHttp deja de ser fiable. Antes de cambiarlo, rediseña cómo viaja el secreto apartado por HTTP";

        private static readonly AsyncLocal<string?> Marca = new();

        [Fact]
        public async Task FiltroEntrante_VeLaMarcaDeSuPropiaPeticion()
        {
            // Arrange
            (WebApplication app, int puerto) = await ArrancarEnPuertoLibreAsync();
            await using WebApplication servidor = app;
            using HttpClient cliente = new();

            async Task<(string Marca, string Visto)> LlamarAsync(string marca)
            {
                using HttpRequestMessage peticion = new(HttpMethod.Post, $"http://localhost:{puerto}/mcp")
                {
                    Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"x\",\"arguments\":{}}}", Encoding.UTF8, "application/json"),
                };
                peticion.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                peticion.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                peticion.Headers.Add("X-Marca", marca);
                peticion.Headers.Add("MCP-Protocol-Version", "2025-06-18");
                using HttpResponseMessage respuesta = await cliente.SendAsync(peticion);
                string cuerpo = await respuesta.Content.ReadAsStringAsync();
                int i = cuerpo.IndexOf('{');
                JsonNode? nodo = i < 0 ? null : JsonNode.Parse(cuerpo[i..(cuerpo.LastIndexOf('}') + 1)]);
                return (marca, nodo?["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? $"sin resultado: {(int)respuesta.StatusCode} {cuerpo}");
            }

            // Act
            List<Task<(string Marca, string Visto)>> llamadas = [];
            for (int n = 0; n < 200; n++)
                llamadas.Add(LlamarAsync($"M{n}"));
            (string Marca, string Visto)[] resultados = await Task.WhenAll(llamadas);
            await app.StopAsync();

            // Assert
            foreach ((string marca, string visto) in resultados)
                _ = visto.Should().Be($"{marca}|{marca}", ContratoRoto);
        }

        // El reintento de ArrancarEnPuertoLibreAsync, forzado: el gancho de Libre() ocupa el primer puerto que da y Kestrel
        // tiene que escuchar en otro.
        [Fact]
        public async Task ArrancarEnPuertoLibre_ConElPuertoTomadoAlEscuchar_EscuchaEnOtro()
        {
            // Arrange
            using LadronPuertos ladron = new();

            // Act
            (WebApplication app, int puerto) = await ArrancarEnPuertoLibreAsync();
            await using WebApplication servidor = app;
            await app.StopAsync();

            // Assert
            _ = ladron.Robados.Should().ContainSingle("el gancho tomó el primer puerto");
            _ = puerto.Should().NotBe(ladron.Robados[0]);
        }

        // Kestrel con el transporte del producto en un puerto de Libre(), ya escuchando; en otro si el que dio ya estaba en uso al
        // escuchar (PuertosPruebas.EnPuertoLibre), hasta PuertosPruebas.IntentosPuertoTomado veces. Cualquier otro fallo sale
        // tal cual, con la aplicación liberada.
        private static async Task<(WebApplication App, int Puerto)> ArrancarEnPuertoLibreAsync()
        {
            for (int intento = 1; ; intento++)
            {
                int puerto = PuertosPruebas.Libre();
                WebApplication app = Construir(puerto);
                try
                {
                    await app.StartAsync();
                    return (app, puerto);
                }
                catch (IOException ex) when (intento < PuertosPruebas.IntentosPuertoTomado && ex.InnerException is AddressInUseException)
                {
                    // Flujo normal: el puerto ya estaba en uso al escuchar; se arranca en otro.
                    await app.DisposeAsync();
                    PuertosPruebas.AnotarPuertoTomado("Kestrel de la prueba", puerto, intento);
                }
                catch
                {
                    await app.DisposeAsync();
                    throw;
                }
            }
        }

        // La aplicación de la prueba en 'puerto' (sin arrancar): el transporte HTTP del producto con un filtro de entrada que
        // apunta la marca que ve y un paso antes que pone la de su petición.
        private static WebApplication Construir(int puerto)
        {
            WebApplicationBuilder web = Arranque.CrearConstructorHttp();
            _ = web.WebHost.ConfigureKestrel(k => k.ListenLocalhost(puerto));
            _ = web.Services.AddHttpContextAccessor();
            _ = Arranque.ConTransporteHttp(web.Services.AddMcpServer())
                .WithMessageFilters(f => f.AddIncomingFilter(siguiente => async (contexto, token) =>
                {
                    if (contexto.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall })
                    {
                        IHttpContextAccessor accesor = contexto.Services!.GetRequiredService<IHttpContextAccessor>();
                        contexto.Items["visto"] = $"{Marca.Value}|{accesor.HttpContext?.Items["marca"]}";
                    }

                    await siguiente(contexto, token).ConfigureAwait(false);
                }))
                .WithCallToolHandler((peticion, _) => ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = peticion.Items.TryGetValue("visto", out object? v) ? (string?)v ?? "" : "nada" }] }))
                .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [] }));
            WebApplication app = web.Build();
            _ = app.Use(async (contexto, siguiente) =>
            {
                string marca = contexto.Request.Headers["X-Marca"].ToString();
                Marca.Value = marca;
                contexto.Items["marca"] = marca;
                await Task.Delay(Random.Shared.Next(0, 5)).ConfigureAwait(false);
                await siguiente().ConfigureAwait(false);
            });
            _ = app.Services.GetRequiredService<IOptions<HttpServerTransportOptions>>().Value.SessionMode.Should().Be(HttpServerSessionMode.Stateless, SinEstadoRoto);
            _ = app.MapMcp("/mcp");
            return app;
        }
    }
}

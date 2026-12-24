using System.Linq;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // La comprobación del directorio de trabajo antes de subir el contenido de un ssh_write_file grande con ruta relativa
    // (ExigirDirectorioDeTrabajoAsync) usa el directorio de la instantánea de la llamada, el mismo con que se resolvió la ruta:
    // si otra llamada lo cambia mientras se abre el canal de la comprobación, se comprueba el de la llamada. Entre la
    // instantánea y el canal, la vigencia de la sesión vuelve a resolver el destino (IResolutorDestino): ahí se cambia.
    public sealed class InstantaneaExigidaTests : IDisposable
    {
        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_instantanea_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        private sealed class ResolutorGancho(Action alResolver) : IResolutorDestino
        {
            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito)
            {
                alResolver();
                return destino;
            }

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => null;
        }

        [Fact]
        public async Task VolcadoRelativo_LaComprobacionDelDirectorioUsaElDeLaInstantanea()
        {
            // Arrange
            bool isTrasLaInstantanea = false;
            GestorSesiones? gestorLocal = null;
            FabricaFalsa fabrica = new(comando =>
            {
                if (comando.Contains("pwd -P", StringComparison.Ordinal))
                {
                    const string Formato = "__NS_CWD_%s__ %s\\n' ";
                    int posicion = comando.IndexOf(Formato, StringComparison.Ordinal) + Formato.Length;
                    return new RespuestaFalsa($"__NS_CWD_{comando[posicion..(posicion + 32)]}__ {Convert.ToBase64String(Encoding.UTF8.GetBytes("/srv/primero"))}\n", 0);
                }

                return new RespuestaFalsa("ok\n", 0);
            });
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", RutaBandeja = Path.Combine(_directorio, "bandeja") };
            ResolutorGancho resolutor = new(() =>
            {
                if (isTrasLaInstantanea)
                    gestorLocal!.ListarSesiones()[0].FijarDirectorio("/srv/borrado");
            });
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, resolutor);
            gestorLocal = gestor;
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(Path.Combine(_directorio, "bandeja"), _directorio, "ana"), 1024);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"servidor\",\"ruta\":\"rel.txt\",\"contenido\":{JsonSerializer.Serialize(new string('x', 2048))}}}}}}}");
            int longitud = mensaje.Length;
            using ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(9), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(9));
            HerramientasSsh herramientas = new(gestor, opciones)
            {
                AntesDeInstantaneaVolcadoPrueba = () =>
                {
                    isTrasLaInstantanea = true;
                    return Task.CompletedTask;
                }
            };
            _ = await herramientas.FijarDirectorioAsync("servidor", "/srv/primero");

            // Act
            _ = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync("servidor", "rel.txt", volcado.Marca, overwrite: true, contexto: contexto));

            // Assert
            string exigir = fabrica.Ultima!.ComandosExec.Select(ScriptExec.Decodificar).First(s => s.Contains("command true", StringComparison.Ordinal));
            _ = exigir.Should().Contain("export __NS_CWD='/srv/primero'", "comprueba el directorio de la instantánea, no el que fijó otra llamada después");
        }
    }
}

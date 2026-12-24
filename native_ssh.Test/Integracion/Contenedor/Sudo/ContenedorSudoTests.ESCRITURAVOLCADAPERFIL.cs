using System.Linq;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // ssh_write_file con un contenido volcado va por el canal exec que prepara y escribe el temporal, que
    // ahora lleva el programa de los canales exec (marcas con nonce y el contador de bytes). Con los perfiles hostiles (escribe
    // antes, después o mientras corre la orden, cruza o junta las salidas, termina el shell, o un trabajo de fondo que escribe
    // líneas 'D' como las del script de preparación), la escritura o sale bien con el contenido exacto o da un error, sin
    // tocar el destino y sin nada del perfil en el mensaje. Con un trozo (por la entrada del canal de preparación) y con varios.
    public sealed partial class ContenedorSudoTests
    {
        private static readonly McpServer ServidorSinTransporteVolcado = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "echo antes-FALSO")]
        [InlineData(ContenedorSudo.Debian, "trap 'echo adios-FALSO' EXIT")]
        [InlineData(ContenedorSudo.Debian, "( sleep 0.3; echo tarde-FALSO ) &")]
        [InlineData(ContenedorSudo.Debian, "( for i in 1 2 3 4 5 6 7 8 9 10; do echo 'D /tmp/falso-FALSO'; sleep 0.1; done ) &")]
        [InlineData(ContenedorSudo.Debian, "exec 2>&1")]
        [InlineData(ContenedorSudo.Debian, "exec 3>&1 1>&2 2>&3")]
        [InlineData(ContenedorSudo.Debian, "exit")]
        [InlineData(ContenedorSudo.CentOs, "trap 'echo adios-FALSO' EXIT")]
        [InlineData(ContenedorSudo.CentOs, "( for i in 1 2 3 4 5 6 7 8 9 10; do echo 'D /tmp/falso-FALSO'; sleep 0.1; done ) &")]
        [InlineData(ContenedorSudo.Ubi, "exec 2>&1")]
        public async Task EscrituraVolcada_ConUnPerfilHostil_BienConElContenidoExactoOErrorSinTocarElDestino(string distro, string linea)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1);
            string directorio = entorno.DirectorioUsuario;
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            string temporalesAntes = Temporales(entorno, subidas);
            _ = entorno.Servidor.ComoUsuario("printf 'original\\n' > \"$1/uno.txt\"; printf 'original\\n' > \"$1/varios.txt\"", directorio);
            RomperBashrc(entorno, linea);
            try
            {
                // Act
                string uno = await IntentoVolcadoAsync(h, bandeja, entorno.Destino, $"{directorio}/uno.txt", TrozoContenedor / 2);
                string varios = await IntentoVolcadoAsync(h, bandeja, entorno.Destino, $"{directorio}/varios.txt", (3 * TrozoContenedor) + 1000);

                // Assert
                RestaurarBashrc(entorno);
                salida.WriteLine($"{linea}\nuno: {uno}\nvarios: {varios}\ntemporales dejados: {string.Join(' ', TemporalesNuevos(entorno, subidas, temporalesAntes))}");
                foreach ((string resultado, string archivo, int bytes) in new[] { (uno, "uno.txt", TrozoContenedor / 2), (varios, "varios.txt", (3 * TrozoContenedor) + 1000) })
                {
                    string huella = entorno.Servidor.ComoUsuario("sha256sum < \"$1\" | cut -c1-64", $"{directorio}/{archivo}").Trim();
                    _ = resultado.Should().NotContain("FALSO").And.NotContain("__NS_");
                    bool isError = resultado.StartsWith("ERROR: ", StringComparison.Ordinal);
                    _ = huella.Should().Be(isError ? Sha256("original\n") : Sha256(Contenido(bytes)), isError ? "un error no toca el destino" : "si sale bien, el contenido es el exacto");
                }
            }
            finally
            {
                RestaurarBashrc(entorno);
                BorrarTemporalesNuevos(entorno, subidas, temporalesAntes);
                Directory.Delete(bandeja, recursive: true);
            }
        }

        private static string Contenido(int bytes) => string.Concat(Enumerable.Repeat("linea \"x\"\n", (bytes / 10) + 1))[..bytes];

        private static string Sha256(string texto) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(texto)));

        // Un ssh_write_file con un contenido volcado de 'bytes' (como lo deja el transporte): el mensaje de la respuesta o
        // 'ERROR: ' y el del error.
        private static async Task<string> IntentoVolcadoAsync(HerramientasSsh h, string bandeja, string destino, string ruta, int bytes)
        {
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(bandeja, Path.GetTempPath(), Environment.UserName), 1024);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"x\",\"ruta\":\"y\",\"contenido\":{JsonSerializer.Serialize(Contenido(bytes))}}}}}}}");
            int longitud = mensaje.Length;
            ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporteVolcado, new JsonRpcRequest { Id = new RequestId(9), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(9));
            try
            {
                return (await h.EscribirArchivoAsync(destino, ruta, volcado.Marca, overwrite: true, contexto: contexto)).Mensaje;
            }
            catch (NativeSshException ex)
            {
                return "ERROR: " + ex.Message;
            }
            finally
            {
                contenidos.Soltar(volcado);
            }
        }
    }
}

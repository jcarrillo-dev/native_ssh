using System.Linq;
using System.Runtime.Versioning;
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
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // ssh_reset_shell con vaciarCola=true mientras una subida o una escritura grande (contenido volcado) ya ha mandado sus bytes
    // por canales aparte a un temporal y aún no ha puesto su colocación en la cola del shell: la colocación no llega al shell
    // nuevo, el destino no se toca y la respuesta dice que la paró el reset. Lo subido se conserva para reanudar (y la
    // respuesta dice dónde); el temporal de la escritura se borra por un canal aparte.
    [Collection(ColeccionSshd.Nombre)]
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ResetVaciarColaEnVueloTests(ITestOutputHelper salida)
    {
        private const string FraseParadaPorElReset = "ssh_reset_shell con vaciarCola=true";
        private const int Umbral = 1024;

        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        private static OpcionesNativeSsh Opciones(SshdPropio sshd)
        {
            _ = Directory.CreateDirectory(Path.Combine(sshd.Directorio, "parciales"));
            return sshd.Sshd.Opciones() with
            {
                PrefijoParciales = Path.Combine(sshd.Directorio, "parciales", "ns"),
                RutaBandeja = Path.Combine(sshd.Directorio, "bandeja"),
                TamanoTrozoTransferencia = 64 * 1024
            };
        }

        [Fact]
        public async Task Subida_ResetConVaciarColaAntesDeColocar_NoSeColocaYLoDice()
        {
            // Arrange
            using SshdPropio sshd = new(string.Empty);
            OpcionesNativeSsh opciones = Opciones(sshd);
            await using GestorSesiones gestor = new(sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            string destino = sshd.Sshd.Destino.Clave;
            HerramientasSsh? h = null;
            h = new HerramientasSsh(gestor, opciones)
            {
                AntesDeColocarSubidaPrueba = () =>
                {
                    _ = h!.ReiniciarShell(destino, vaciarCola: true);
                    return Task.CompletedTask;
                }
            };
            _ = await h.EjecutarAsync(destino, "true", esperarSegundos: 30).ComoComando();
            BandejaLocal bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.Asegurar();
            await File.WriteAllBytesAsync(Path.Combine(bandeja.Envio, "s.bin"), new byte[(3 * 64 * 1024) + 5]);
            string remoto = Path.Combine(sshd.Directorio, "subido.bin");

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.SubirArchivoAsync(destino, "s.bin", remoto, esperarSegundos: 120));

            // Assert
            string visto = error?.Message ?? "(sin error)";
            salida.WriteLine(visto);
            _ = File.Exists(remoto).Should().BeFalse("la colocación no llegó al shell nuevo: " + visto);
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(FraseParadaPorElReset).And.Contain("no se ha modificado").And.Contain("Lo subido se conserva en el servidor");
            // Y se conserva de verdad: el temporal de la subida sigue en el servidor, para reanudar.
            string[] temporales = Directory.GetFiles(Path.Combine(sshd.Directorio, "parciales"), "*.parcial", SearchOption.AllDirectories);
            _ = temporales.Should().ContainSingle(visto);
            _ = error!.Message.Should().Contain(temporales[0], visto);
        }

        [Fact]
        public async Task EscrituraVolcada_ResetConVaciarColaAntesDeColocar_NoSeColocaYLoDice()
        {
            // Arrange
            using SshdPropio sshd = new(string.Empty);
            OpcionesNativeSsh opciones = Opciones(sshd);
            await using GestorSesiones gestor = new(sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            string destino = sshd.Sshd.Destino.Clave;
            HerramientasSsh? h = null;
            h = new HerramientasSsh(gestor, opciones)
            {
                AntesDeColocarSubidaPrueba = () =>
                {
                    _ = h!.ReiniciarShell(destino, vaciarCola: true);
                    return Task.CompletedTask;
                }
            };
            _ = await h.EjecutarAsync(destino, "true", esperarSegundos: 30).ComoComando();
            string contenido = string.Concat(Enumerable.Repeat("línea x\n", 64 * 1024))[..(400 * 1024)];
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName), Umbral);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"x\",\"ruta\":\"y\",\"contenido\":{JsonSerializer.Serialize(contenido)}}}}}}}");
            int longitud = mensaje.Length;
            ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(9), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(9));
            string ruta = Path.Combine(sshd.Directorio, "grande.txt");

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(destino, ruta, volcado.Marca, contexto: contexto));

            // Assert
            salida.WriteLine(error?.Message ?? "(sin error)");
            _ = File.Exists(ruta).Should().BeFalse("la colocación no llegó al shell nuevo");
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(FraseParadaPorElReset).And.Contain("no se ha modificado");
            // El aviso de lo que paró el reset, literal: con la excepción del borrado de los temporales que deja native_ssh (que
            // puede llegar a un shell ya abierto).
            _ = error!.Message.Should().Contain("Cancelada antes de empezar: la llamada empezó antes de un ssh_reset_shell con vaciarCola=true, que no deja llegar al shell nada de lo que ya estaba en marcha en este destino (salvo el borrado de los temporales que deja native_ssh); no se envió nada al servidor.");
            // El temporal de la escritura se borra por un canal aparte, no por el shell (la respuesta no dice que quede): no queda.
            _ = Directory.GetFiles(Path.Combine(sshd.Directorio, "parciales"), "*.parcial", SearchOption.AllDirectories).Should().BeEmpty(error!.Message);
        }
    }
}

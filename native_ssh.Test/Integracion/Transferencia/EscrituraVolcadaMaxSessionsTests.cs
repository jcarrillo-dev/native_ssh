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
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // Con MaxSessions 1 el shell ocupa la única sesión del servidor. Por el shell, un ssh_write_file
    // grande funcionaba; con el contenido volcado, la subida necesitaba un canal exec más y el servidor lo rechazaba. Ahora,
    // con el canal rechazado, la escritura sigue por el shell leyendo el archivo efímero por trozos: el mismo resultado y el
    // mismo mensaje que por el shell, también con más de un trozo de transferencia (9 MiB > 8 MiB).
    [Collection(ColeccionSshd.Nombre)]
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class EscrituraVolcadaMaxSessionsTests(ITestOutputHelper salida)
    {
        private const int Umbral = 1024;

        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        [Theory]
        [InlineData(400 * 1024)]
        [InlineData(2 * 1024 * 1024)]
        [InlineData(9 * 1024 * 1024)]
        public async Task MaxSessions1_EscrituraVolcada_EscribeComoPorElShell(int bytes)
        {
            // Arrange
            using SshdPropio restringido = new("MaxSessions 1");
            OpcionesNativeSsh opciones = Opciones(restringido);
            await using GestorSesiones gestor = new(restringido.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            string destino = restringido.Sshd.Destino.Clave;
            _ = await h.EjecutarAsync(destino, "true", esperarSegundos: 30).ComoComando();
            string contenido = string.Concat(Enumerable.Repeat("línea \"x\"\r\n", (bytes / 10) + 1))[..bytes];
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName), Umbral);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"x\",\"ruta\":\"y\",\"contenido\":{JsonSerializer.Serialize(contenido)}}}}}}}");
            int longitud = mensaje.Length;
            ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(9), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(9));
            string ruta = Path.Combine(restringido.Directorio, "grande.txt");
            string rutaShell = Path.Combine(restringido.Directorio, "por_el_shell.txt");

            // Act
            ResultadoEscritura porElShell = await h.EscribirArchivoAsync(destino, rutaShell, contenido);
            Func<Task<ResultadoEscritura>> volcada = () => h.EscribirArchivoAsync(destino, ruta, volcado.Marca, contexto: contexto);

            // Assert
            ResultadoEscritura grande = (await volcada.Should().NotThrowAsync("por el shell la misma escritura funciona")).Subject;
            salida.WriteLine(grande.Mensaje);
            _ = File.ReadAllBytes(ruta).Should().Equal(Encoding.UTF8.GetBytes(contenido));
            _ = File.ReadAllBytes(rutaShell).Should().Equal(Encoding.UTF8.GetBytes(contenido));
            _ = grande.Bytes.Should().Be(porElShell.Bytes);
            _ = grande.IsAtomica.Should().Be(porElShell.IsAtomica);
            _ = grande.Mensaje.Replace("grande.txt", "X", StringComparison.Ordinal).Should().Be(porElShell.Mensaje.Replace("por_el_shell.txt", "X", StringComparison.Ordinal));
            contenidos.Soltar(volcado);
            _ = contenidos.Vivos.Should().Be(0);
        }

        // Si una orden de trozo de la subida por el shell falla, el error dice dónde quedó el
        // temporal y ssh_status lo lista. Antes de la segunda orden el temporal pasa a ser un directorio: 'base64 -d >>' falla
        // y el borrado por el shell ('rm -f') tampoco lo quita.
        [Fact]
        public async Task MaxSessions1_FallaUnaOrdenDeTrozo_ElErrorDiceDondeQuedaElTemporalYSshStatusLoLista()
        {
            // Arrange
            string? temporal = null;
            Task Antes(string parcial, long desde)
            {
                if (desde > 0 && temporal is null)
                {
                    temporal = parcial;
                    File.Delete(parcial);
                    _ = Directory.CreateDirectory(parcial);
                }

                return Task.CompletedTask;
            }

            using SshdPropio restringido = new("MaxSessions 1");
            try
            {
                (HerramientasSsh h, GestorSesiones gestor, Func<Task<ResultadoEscritura>> escribir, ContenidosEntrantes contenidos, ContenidoVolcado volcado) = await PrepararAsync(restringido, 2 * 1024 * 1024, Antes, null);
                await using GestorSesiones abierto = gestor;

                // Act
                NativeSshException error = (await escribir.Should().ThrowAsync<NativeSshException>()).Which;

                // Assert
                salida.WriteLine(error.Message);
                _ = temporal.Should().NotBeNull();
                _ = error.Message.Should().Contain(temporal!);
                _ = h.Estado().Sesiones.Single().TemporalesSubida.Should().NotBeNull().And.Contain(t => t.StartsWith(temporal!, StringComparison.Ordinal));
                contenidos.Soltar(volcado);
            }
            finally
            {
                if (temporal is not null && Directory.Exists(temporal))
                    Directory.Delete(temporal);
            }
        }

        // ssh_disconnect con la subida por el shell a medias (tras la preparación y antes del primer trozo), con ruta relativa al
        // directorio fijado o absoluta: native_ssh no vuelve a conectar, no queda ninguna sesión y no se coloca nada; el temporal
        // queda en el servidor (la sesión que podía borrarlo ya está cerrada) y el error lo dice sin prometer que ssh_status lo
        // lista.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task MaxSessions1_DisconnectDuranteLaSubidaPorElShell_NoVuelveAConectarNiColoca(bool isRelativa)
        {
            // Arrange
            string? temporal = null;
            HerramientasSsh? herramientas = null;
            string? destino = null;
            async Task Antes(string parcial, long desde)
            {
                if (desde == 0 && temporal is null)
                {
                    temporal = parcial;
                    _ = (await herramientas!.DesconectarAsync(destino!)).IsHecho.Should().BeTrue();
                }
            }

            using SshdPropio restringido = new("MaxSessions 1");
            try
            {
                string ruta = isRelativa ? "tras_disconnect.txt" : Path.Combine(restringido.Directorio, "tras_disconnect.txt");
                (HerramientasSsh h, GestorSesiones gestor, Func<Task<ResultadoEscritura>> escribir, ContenidosEntrantes contenidos, ContenidoVolcado volcado) = await PrepararAsync(restringido, 2 * 1024 * 1024, Antes, null, ruta: ruta);
                await using GestorSesiones abierto = gestor;
                herramientas = h;
                destino = restringido.Sshd.Destino.Clave;
                _ = (await h.FijarDirectorioAsync(destino, restringido.Directorio)).Directorio.Should().Be(restringido.Directorio);

                // Act
                NativeSshException error = (await escribir.Should().ThrowAsync<NativeSshException>()).Which;

                // Assert
                salida.WriteLine(error.Message);
                _ = gestor.ListarSesiones().Should().BeEmpty("ssh_disconnect cerró la única sesión y la escritura no abre otra");
                _ = File.Exists(Path.Combine(restringido.Directorio, "tras_disconnect.txt")).Should().BeFalse("no se coloca nada");
                _ = temporal.Should().NotBeNull();
                _ = File.Exists(temporal).Should().BeTrue("la sesión que podía borrarlo ya está cerrada");
                _ = error.Message.Should().Contain(temporal!).And.Contain("ya se cerró y native_ssh no abre otra para borrarlo").And.NotContain("ssh_status lo lista");
                contenidos.Soltar(volcado);
            }
            finally
            {
                if (temporal is not null)
                    File.Delete(temporal);
            }
        }

        // Una orden de trozo que agota su plazo da su propio error, no el de la colocación del
        // archivo (que no llegó a empezar) anidado dentro del de la subida. Antes de la segunda orden el temporal pasa a ser un
        // FIFO sin lector: 'base64 -d >>' se queda esperando hasta el plazo de la orden (3 s).
        [Fact]
        public async Task MaxSessions1_UnaOrdenDeTrozoAgotaSuPlazo_ElErrorEsElDeLaOrden()
        {
            // Arrange
            string? temporal = null;
            Task Antes(string parcial, long desde)
            {
                if (desde > 0 && temporal is null)
                {
                    temporal = parcial;
                    File.Delete(parcial);
                    using System.Diagnostics.Process mkfifo = System.Diagnostics.Process.Start("mkfifo", ["-m", "600", parcial])!;
                    mkfifo.WaitForExit();
                }

                return Task.CompletedTask;
            }

            using SshdPropio restringido = new("MaxSessions 1");
            try
            {
                (_, GestorSesiones gestor, Func<Task<ResultadoEscritura>> escribir, ContenidosEntrantes contenidos, ContenidoVolcado volcado) = await PrepararAsync(restringido, 2 * 1024 * 1024, Antes, TimeSpan.FromSeconds(3));
                await using GestorSesiones abierto = gestor;

                // Act
                NativeSshException error = (await escribir.Should().ThrowAsync<NativeSshException>()).Which;

                // Assert
                salida.WriteLine(error.Message);
                _ = temporal.Should().NotBeNull();
                _ = error.Message.Should().Contain("de la subida por el shell no terminó (estado: TiempoAgotado").And.NotContain("La escritura en '").And.NotContain("No consta ninguna modificación");
                contenidos.Soltar(volcado);
            }
            finally
            {
                if (temporal is not null)
                    File.Delete(temporal);
            }
        }

        // ssh_set_readonly con la subida por el shell a medias: la orden siguiente se rechaza y el error dice lo que ya llegó al
        // servidor, como en la subida por canales. El borrado también va por el shell, que lo rechaza: el temporal queda y se dice.
        [Fact]
        public async Task MaxSessions1_SoloLecturaActivadoEntreOrdenes_ElErrorDiceLoQueYaSeEnvio()
        {
            // Arrange
            DestinosSoloLectura enSesion = DestinosSoloLectura.VaciaEnSesion();
            string? temporal = null;
            Task Antes(string parcial, long desde)
            {
                if (desde > 0 && temporal is null)
                {
                    temporal = parcial;
                    _ = enSesion.TryAnadir("*", out string? error).Should().BeTrue(error);
                }

                return Task.CompletedTask;
            }

            using SshdPropio restringido = new("MaxSessions 1");
            try
            {
                (_, GestorSesiones gestor, Func<Task<ResultadoEscritura>> escribir, ContenidosEntrantes contenidos, ContenidoVolcado volcado) = await PrepararAsync(restringido, 2 * 1024 * 1024, Antes, null, enSesion);
                await using GestorSesiones abierto = gestor;

                // Act
                NativeSshException error = (await escribir.Should().ThrowAsync<NativeSshException>()).Which;

                // Assert
                salida.WriteLine(error.Message);
                _ = error.Message.Should().Contain("solo lectura").And.Contain("se detuvo a medias").And.Contain("524288 bytes").And.Contain(temporal!);
                _ = error.Message.Should().NotContain("no se ha enviado al servidor", "parte ya estaba en el servidor");
                contenidos.Soltar(volcado);
            }
            finally
            {
                if (temporal is not null)
                    File.Delete(temporal);
            }
        }

        // Un ssh_write_file con un contenido volcado de 'bytes' en un sshd con MaxSessions 1, con el shell ya abierto.
        // Las opciones del sshd de la prueba con los temporales de subida en su directorio (se borra con él): una escritura
        // volcada que se corta o falla conserva lo subido para reanudar, y en el directorio de subidas de la cuenta que pasa
        // las pruebas se quedaría entre lo del usuario.
        private static OpcionesNativeSsh Opciones(SshdPropio restringido)
        {
            _ = Directory.CreateDirectory(Path.Combine(restringido.Directorio, "parciales"));
            // La bandeja, en el directorio del sshd, que se borra con él: con la de serie, la escritura volcada dejaba
            // <temporal>/native_ssh-<usuario>/write en el temporal de las pruebas, que entonces no quedaba vacío.
            return restringido.Sshd.Opciones() with { PrefijoParciales = Path.Combine(restringido.Directorio, "parciales", "ns"), RutaBandeja = Path.Combine(restringido.Directorio, "bandeja") };
        }

        private static async Task<(HerramientasSsh H, GestorSesiones Gestor, Func<Task<ResultadoEscritura>> Escribir, ContenidosEntrantes Contenidos, ContenidoVolcado Volcado)> PrepararAsync(SshdPropio restringido, int bytes, Func<string, long, Task> antes, TimeSpan? plazoOrden, DestinosSoloLectura? enSesion = null, string? ruta = null)
        {
            OpcionesNativeSsh opciones = enSesion is null ? Opciones(restringido) : Opciones(restringido) with { SoloLecturaEnSesion = enSesion };
            GestorSesiones gestor = new(restringido.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones) { AntesDeOrdenPorElShellPrueba = antes, PlazoOrdenPorElShellPrueba = plazoOrden };
            string destino = restringido.Sshd.Destino.Clave;
            _ = await h.EjecutarAsync(destino, "true", esperarSegundos: 30).ComoComando();
            string contenido = new('x', bytes);
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName), Umbral);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"x\",\"ruta\":\"y\",\"contenido\":{JsonSerializer.Serialize(contenido)}}}}}}}");
            int longitud = mensaje.Length;
            ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(9), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(9));
            string rutaEscrita = ruta ?? Path.Combine(restringido.Directorio, "grande.txt");
            return (h, gestor, () => h.EscribirArchivoAsync(destino, rutaEscrita, volcado.Marca, contexto: contexto), contenidos, volcado);
        }
    }
}

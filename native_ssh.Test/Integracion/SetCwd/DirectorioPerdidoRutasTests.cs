using System.Diagnostics.CodeAnalysis;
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
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.SetCwd
{
    // El directorio de ssh_set_cwd desaparece: depender de él es propiedad de la orden. Lo que va con ruta absoluta (las
    // escrituras, el reemplazo, la colocación de una subida, los borrados de los temporales de native_ssh) no depende de él y
    // sigue funcionando; lo relativo no se hace en otro directorio y lo dice sin contradecirse (un comando que el protocolo no
    // ejecutó no «pudo interrumpirse»), y una transferencia relativa falla antes de mover un solo byte. Con sshd real.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class DirectorioPerdidoRutasTests : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_perdido_rutas_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;
        private OpcionesNativeSsh? _opciones;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        // Los temporales de las subidas van a un directorio propio de la prueba (PrefijoParciales), para contar los que quedan.
        private string DirectorioParciales => Path.Combine(_directorio, "parciales");

        private (HerramientasSsh Herramientas, string Destino) Crear(string configuracion = "")
        {
            _sshd = new SshdPropio(configuracion);
            _ = Directory.CreateDirectory(DirectorioParciales);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with
            {
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(DirectorioParciales, "ns")
            };
            _opciones = opciones;
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return (new HerramientasSsh(_gestor, opciones), _sshd.Sshd.Destino.Clave);
        }

        // ssh_set_cwd a un directorio que después se borra (con el shell ya abierto dentro).
        private async Task<string> FijarYBorrarAsync(HerramientasSsh herramientas, string destino, string nombre)
        {
            string perdido = Directory.CreateDirectory(Path.Combine(_directorio, nombre)).FullName;
            _ = (await herramientas.FijarDirectorioAsync(destino, perdido)).Directorio.Should().Be(perdido);
            Directory.Delete(perdido);
            return perdido;
        }

        private string EnLaBandeja(string nombre, byte[] datos)
        {
            BandejaLocal bandeja = BandejaLocal.Crear(_opciones!.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.Asegurar();
            File.WriteAllBytes(Path.Combine(bandeja.Envio, nombre), datos);
            return nombre;
        }

        private string[] TemporalesQueQuedan() =>
            Directory.Exists(DirectorioParciales) ? Directory.GetFiles(DirectorioParciales, "*.parcial", SearchOption.AllDirectories) : [];

        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        // Un ssh_write_file de 'bytes' bytes con el contenido volcado a la bandeja como lo haría el transporte (la vía de la
        // escritura grande: subida por canales o, sin otro canal, por el shell, y colocación por el shell).
        private Task<ResultadoEscritura> EscribirVolcadoAsync(HerramientasSsh herramientas, string destino, string ruta, int bytes)
        {
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(_opciones!.RutaBandeja, Path.GetTempPath(), Environment.UserName), 1024);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"x\",\"ruta\":\"y\",\"contenido\":{JsonSerializer.Serialize(new string('v', bytes))}}}}}}}");
            int longitud = mensaje.Length;
            ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(9), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(9));
            return herramientas.EscribirArchivoAsync(destino, ruta, volcado.Marca, overwrite: true, contexto: contexto);
        }

        private static string Texto(CallToolResult resultado) => string.Join('\n', resultado.Content.OfType<TextContentBlock>().Select(b => b.Text));

        // ssh_write_file (pequeño y volcado) y ssh_replace_file_content con una ruta absoluta escriben aunque el directorio de
        // trabajo ya no exista: no dependen de él.
        [Fact]
        public async Task EscriturasConRutaAbsoluta_DirectorioPerdido_SeHacen()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            _ = await FijarYBorrarAsync(herramientas, destino, "perdido_esc");
            string pequeno = Path.Combine(_directorio, "pequeno.txt");
            string volcado = Path.Combine(_directorio, "volcado.txt");
            string reemplazo = Path.Combine(_directorio, "reemplazo.txt");
            await File.WriteAllTextAsync(reemplazo, "a\n");

            // Act
            _ = await herramientas.EscribirArchivoAsync(destino, pequeno, "hola\n", overwrite: true);
            _ = await EscribirVolcadoAsync(herramientas, destino, volcado, 400 * 1024);
            _ = await herramientas.ReemplazarContenidoArchivoAsync(destino, reemplazo, "a", "b");

            // Assert
            _ = (await File.ReadAllTextAsync(pequeno)).Should().Be("hola\n");
            _ = new FileInfo(volcado).Length.Should().Be(400 * 1024);
            _ = (await File.ReadAllTextAsync(reemplazo)).Should().Be("b\n");
            _ = TemporalesQueQuedan().Should().BeEmpty();
        }

        // ssh_upload_file con una ruta absoluta: la colocación (por el shell) no depende del directorio de trabajo.
        [Fact]
        public async Task SubidaConRutaAbsoluta_DirectorioPerdido_SeColoca()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            _ = await FijarYBorrarAsync(herramientas, destino, "perdido_sub");
            byte[] datos = new byte[300 * 1024];
            Random.Shared.NextBytes(datos);
            string local = EnLaBandeja("abs.bin", datos);
            string remoto = Path.Combine(_directorio, "abs_subido.bin");

            // Act
            CallToolResult resultado = await herramientas.SubirArchivoAsync(destino, local, remoto, esperarSegundos: 60);

            // Assert
            _ = resultado.IsError.Should().NotBe(true, Texto(resultado));
            _ = (await File.ReadAllBytesAsync(remoto)).Should().Equal(datos);
            _ = TemporalesQueQuedan().Should().BeEmpty();
        }

        // Una escritura relativa que el protocolo no ejecuta (995): el error dice que no se hizo y que el archivo no se ha
        // modificado, sin decir a la vez que el script pudo interrumpirse ni mandar a comprobarlo.
        [Fact]
        public async Task EscrituraRelativa_DirectorioPerdido_ElErrorDiceQueNoSeHizoSinContradecirse()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string perdido = await FijarYBorrarAsync(herramientas, destino, "perdido_rel");
            string nombre = $"ns_no_escribir_{Guid.NewGuid():N}.txt";

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync(destino, nombre, "x", overwrite: true));

            // Assert
            string mensaje = error.Should().BeOfType<NativeSshException>().Which.Message;
            _ = mensaje.Should().StartWith($"La escritura en '{perdido}/{nombre}' no se hizo y '{perdido}/{nombre}' no se ha modificado. El comando NO se ejecutó: el directorio de trabajo fijado con ssh_set_cwd ({perdido}) ya no existe")
                .And.NotContain("pudo interrumpirse").And.NotContain("compruébalo");
        }

        // La subida, la bajada y la escritura de un contenido grande con ruta relativa y el directorio perdido fallan antes de
        // transferir nada: no crean ningún temporal y la bajada no dice que el archivo no existe.
        [Fact]
        public async Task TransferenciasRelativas_DirectorioPerdido_FallanAntesDeTransferir()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string perdido = await FijarYBorrarAsync(herramientas, destino, "perdido_trans");
            string local = EnLaBandeja("rel.bin", new byte[200 * 1024]);
            string esperado = $"No se ha hecho: el directorio de trabajo fijado con ssh_set_cwd ({perdido}) ya no existe en el servidor";

            // Act
            Exception? subida = await Record.ExceptionAsync(() => herramientas.SubirArchivoAsync(destino, local, "rel.bin", esperarSegundos: 60));
            Exception? bajada = await Record.ExceptionAsync(() => herramientas.BajarArchivoAsync(destino, "rel.bin", "bajado.bin", esperarSegundos: 60));
            Exception? volcado = await Record.ExceptionAsync(() => EscribirVolcadoAsync(herramientas, destino, "rel_volcado.txt", 400 * 1024));

            // Assert
            _ = subida.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith(esperado);
            _ = bajada.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith(esperado);
            _ = volcado.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith(esperado);
            _ = TemporalesQueQuedan().Should().BeEmpty("la subida no llegó a preparar nada");
            _ = _gestor!.ListarPeticiones().Where(p => p.Transferencia is not null).Should().BeEmpty("ninguna transferencia llegó a registrarse");
        }

        // ssh_stat con 'rutas' mezcladas: la absoluta da sus datos y solo la relativa lleva el error del directorio perdido.
        [Fact]
        public async Task StatConRutasMezcladas_DirectorioPerdido_ErrorSoloEnLaRelativa()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string perdido = await FijarYBorrarAsync(herramientas, destino, "perdido_stat");
            string absoluta = Path.Combine(_directorio, "existe.txt");
            await File.WriteAllTextAsync(absoluta, "uno\n");

            // Act
            string texto = Texto(await herramientas.ConsultarMetadatosHerramientaAsync(destino, rutas: [absoluta, "relativa.txt"]));

            // Assert
            using System.Text.Json.JsonDocument json = System.Text.Json.JsonDocument.Parse(texto);
            System.Text.Json.JsonElement[] entradas = [.. json.RootElement.GetProperty("entradas").EnumerateArray()];
            _ = entradas.Should().HaveCount(2, texto);
            _ = entradas[0].TryGetProperty("error", out _).Should().BeFalse(texto);
            _ = entradas[0].GetProperty("tamanoBytes").GetInt64().Should().Be(4, texto);
            _ = entradas[1].GetProperty("error").GetString().Should().Contain($"el directorio de trabajo fijado con ssh_set_cwd ({perdido}) ya no existe en el servidor", texto);
        }

        // __NS_CWD de solo lectura y un directorio fijado sin shell: antes el comando siguiente llevaba delante el export del
        // directorio, que fallaba (996), y la escritura con ruta absoluta no se hacía. __NS_CWD ya no es del protocolo y la
        // escritura con ruta absoluta no depende del directorio de trabajo: se hace.
        [Fact]
        public async Task EscrituraAbsoluta_ConLaVariableDeSoloLecturaYCambioSinShell_SeHace()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x996")).FullName;
            string y = Directory.CreateDirectory(Path.Combine(_directorio, "y996")).FullName;
            string archivo = Path.Combine(_directorio, "g996.txt");
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            ResultadoComando soloLectura = await herramientas.EjecutarAsync(destino, "readonly __NS_CWD", 30, 30).ComoComando();
            _ = soloLectura.Estado.Should().Be(EstadoPeticionEnum.Completado, soloLectura.Aviso);
            _gestor!.ObtenerSesion(destino).FijarDirectorio(y);

            // Act
            ResultadoEscritura escritura = await herramientas.EscribirArchivoAsync(destino, archivo, "hola\n", overwrite: true);

            // Assert
            _ = escritura.Ruta.Should().Be(archivo);
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("hola\n");
        }

        // Una escritura con ruta absoluta (no depende del directorio de trabajo) que el protocolo no ejecuta porque el shell no
        // ejecuta lo enviado con su 'eval' ('enable -n eval', 992): dice que no se hizo y que el archivo no se ha modificado,
        // sin decir que pudo interrumpirse.
        [Fact]
        public async Task EscrituraAbsoluta_NoEjecutada_ElErrorDiceQueNoSeHizoSinContradecirse()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string archivo = Path.Combine(_directorio, "g992.txt");
            ResultadoComando sinEval = await herramientas.EjecutarAsync(destino, "enable -n eval; true", 30, 30).ComoComando();
            _ = sinEval.Estado.Should().Be(EstadoPeticionEnum.Completado, sinEval.Aviso);

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync(destino, archivo, "hola\n", overwrite: true));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith($"La escritura en '{archivo}' no se hizo y '{archivo}' no se ha modificado. {SesionShell.MensajeEvalNoFiable}")
                .And.NotContain("pudo interrumpirse").And.NotContain("compruébalo");
            _ = File.Exists(archivo).Should().BeFalse();
        }

        // Servidor sin otro canal (MaxSessions 1): la escritura volcada sube por el shell. Con ruta absoluta y el directorio
        // perdido, se coloca; con ruta relativa, la colocación no se hace y el temporal (ruta absoluta, de native_ssh) se borra.
        [Fact]
        public async Task VolcadoPorElShell_DirectorioPerdido_AbsolutaSeColocaYRelativaNoDejaTemporal()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear("MaxSessions 1");
            string perdido = await FijarYBorrarAsync(herramientas, destino, "perdido_vol");
            string absoluta = Path.Combine(_directorio, "vol_abs.txt");

            // Act
            _ = await EscribirVolcadoAsync(herramientas, destino, absoluta, 400 * 1024);
            Exception? relativa = await Record.ExceptionAsync(() => EscribirVolcadoAsync(herramientas, destino, "vol_rel.txt", 400 * 1024));

            // Assert
            _ = new FileInfo(absoluta).Length.Should().Be(400 * 1024);
            // Falla en la preparación (antes de subir nada), no en la colocación.
            _ = relativa.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith($"Error al escribir en '{perdido}/vol_rel.txt': el servidor no admitió otro canal")
                .And.Contain($"el directorio de trabajo fijado con ssh_set_cwd ({perdido}) ya no existe")
                .And.NotContain("pudo interrumpirse").And.NotContain("no terminó");
            _ = TemporalesQueQuedan().Should().BeEmpty();
        }
    }
}

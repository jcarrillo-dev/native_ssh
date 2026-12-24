using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // ssh_write_file con un contenido grande que el transporte volcó a la bandeja (ContenidosEntrantes): se sube por la vía de
    // ssh_upload_file (sftp o la reserva con dd, una clase por vía) y se coloca con el script de ssh_write_file. Lo que llega
    // al servidor son exactamente los bytes del contenido decodificado, y el resultado y los mensajes son los del camino por
    // el shell.
    public abstract partial class TransferenciaIntegracionTests
    {
        private const int UmbralPruebas = 1024;

        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        private static readonly JsonSerializerOptions Escapando = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default };

        // Lo que hace el transporte con el mensaje de un ssh_write_file y lo que hace FiltroContenidos con su volcado: devuelve
        // la marca que llega como 'contenido' y el contexto de la llamada con el volcado tomado.
        private (string Marca, RequestContext<CallToolRequestParams> Contexto, ContenidoVolcado Volcado) Volcar(ContenidosEntrantes contenidos, string contenido, int id = 9)
        {
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"x\",\"ruta\":\"y\",\"contenido\":{JsonSerializer.Serialize(contenido, Escapando)}}}}}}}");
            int longitud = mensaje.Length;
            ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud) ?? throw new InvalidOperationException("no se volcó");
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(id), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(id));
            return (volcado.Marca, contexto, volcado);
        }

        private ContenidosEntrantes Contenidos() => new(() => BandejaLocal.Crear(Opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName), UmbralPruebas);

        private static string SinIds(string mensaje) => Ids().Replace(mensaje, "<id>");

        [GeneratedRegex("[0-9a-f]{32}")]
        private static partial Regex Ids();

        private string[] ParcialesQueQuedan() => Directory.Exists(DirectorioParciales) ? Directory.GetFiles(DirectorioParciales, "*.parcial") : [];

        public static TheoryData<string, int> Contenidos_() => new()
        {
            { "\uFEFFcon BOM\r\nCRLF\r\n", 2000 },
            { "NUL\0 y no BMP \U0001F600 y comillas \" \\ /\n", 5000 },
            { "ñandú 中文\t", 600 * 1024 },
            { "x", UmbralPruebas - 1 },
            { "x", UmbralPruebas },
            { "x", UmbralPruebas + 1 },
        };

        // Prueba de propiedad: los bytes en el servidor son los del contenido decodificado, los mismos que deja el camino por el
        // shell con el mismo texto, en un trozo y en varios (trozos de 256 KiB).
        [Theory]
        [MemberData(nameof(Contenidos_))]
        public async Task EscrituraVolcada_ConLosBytesDelCaminoPorElShell(string pieza, int bytes)
        {
            // Arrange
            StringBuilder texto = new();
            while (Encoding.UTF8.GetByteCount(texto.ToString()) < bytes)
                _ = texto.Append(pieza);
            string contenido = texto.ToString();
            ContenidosEntrantes contenidos = Contenidos();
            // Hasta el umbral (bytes del valor tal como llega) no hay volcado: la llamada es la de siempre.
            bool isVolcado = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(contenido, Escapando)) - 2 > UmbralPruebas;
            (string marca, RequestContext<CallToolRequestParams>? contexto, ContenidoVolcado? volcado) = isVolcado ? Volcar(contenidos, contenido) : (contenido, null, null);
            HerramientasSsh h = Herramientas();

            // Act
            ResultadoEscritura grande = await h.EscribirArchivoAsync(Destino, Remoto("grande.txt"), marca, contexto: contexto);
            if (volcado is not null)
                contenidos.Soltar(volcado);
            ResultadoEscritura pequeno = await h.EscribirArchivoAsync(Destino, Remoto("pequeno.txt"), contenido);

            // Assert
            byte[] esperado = Encoding.UTF8.GetBytes(contenido);
            _ = File.ReadAllBytes(Remoto("grande.txt")).Should().Equal(esperado);
            _ = File.ReadAllBytes(Remoto("pequeno.txt")).Should().Equal(esperado);
            _ = grande.Bytes.Should().Be(esperado.Length);
            _ = grande.IsAtomica.Should().Be(pequeno.IsAtomica);
            _ = grande.Mensaje.Replace("grande.txt", "X", StringComparison.Ordinal).Should().Be(pequeno.Mensaje.Replace("pequeno.txt", "X", StringComparison.Ordinal));
            _ = ParcialesQueQuedan().Should().BeEmpty("la colocación borra el temporal");
            _ = contenidos.Vivos.Should().Be(0);
        }

        [Fact]
        public async Task EscrituraVolcada_Anexar_AnexaLosBytes()
        {
            // Arrange
            await File.WriteAllTextAsync(Remoto("log.txt"), "inicio\n");
            string contenido = string.Concat(Enumerable.Repeat("línea\r\n", 3000));
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, contenido);

            // Act
            ResultadoEscritura resultado = await Herramientas().EscribirArchivoAsync(Destino, Remoto("log.txt"), marca, append: true, contexto: contexto);
            contenidos.Soltar(volcado);

            // Assert
            _ = File.ReadAllBytes(Remoto("log.txt")).Should().Equal([.. "inicio\n"u8.ToArray(), .. Encoding.UTF8.GetBytes(contenido)]);
            _ = resultado.Mensaje.Should().StartWith($"Contenido anexado correctamente a: {Remoto("log.txt")} ({Encoding.UTF8.GetByteCount(contenido)} bytes; saltos de línea: 3000 CRLF y 0 LF).");
            _ = ParcialesQueQuedan().Should().BeEmpty();
        }

        // Lo subido se vuelve a comprobar al colocarlo: si el temporal cambia en el servidor después de comprobado (otro proceso del usuario),
        // con el mismo tamaño o con uno menos, no se coloca ni se anexa, el archivo queda como estaba y el error lo dice.
        [Theory]
        [InlineData("crear", false)]
        [InlineData("sobrescribir", false)]
        [InlineData("anexar", false)]
        [InlineData("subir", false)]
        [InlineData("sobrescribir", true)]
        [InlineData("anexar", true)]
        [InlineData("subir", true)]
        public async Task ElTemporalSubidoCambiaAntesDeColocarlo_FallaSinTocarElArchivo(string modo, bool isMasCorto)
        {
            // Arrange
            string ruta = Remoto("f.txt");
            string? original = modo == "crear" ? null : "original\n";
            if (original is not null)
                await File.WriteAllTextAsync(ruta, original);
            string contenido = string.Concat(Enumerable.Repeat("línea\n", 3000));
            HerramientasSsh h = new(_gestor, Opciones)
            {
                AntesDeColocarSubidaPrueba = () =>
                {
                    string parcial = ParcialesQueQuedan().Should().ContainSingle().Which;
                    byte[] datos = File.ReadAllBytes(parcial);
                    datos[10] ^= 1;
                    File.WriteAllBytes(parcial, isMasCorto ? datos[..^1] : datos);
                    return Task.CompletedTask;
                }
            };

            // Act
            Exception? error;
            if (modo == "subir")
            {
                _ = EnEnvio("f.txt", Encoding.UTF8.GetBytes(contenido));
                error = await Record.ExceptionAsync(() => h.SubirArchivoAsync(Destino, "f.txt", ruta, true, sudo: false, timeoutSegundos: 600, esperarSegundos: 60));
            }
            else
            {
                ContenidosEntrantes contenidos = Contenidos();
                (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, contenido);
                error = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, ruta, marca, overwrite: modo == "sobrescribir", append: modo == "anexar", contexto: contexto));
                contenidos.Soltar(volcado);
            }

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("no tenía el tamaño o el sha256");
            _ = (File.Exists(ruta) ? await File.ReadAllTextAsync(ruta) : null).Should().Be(original);
            _ = Directory.GetFileSystemEntries(Path.GetDirectoryName(ruta)!).Should().HaveCount(original is null ? 0 : 1, "no queda ningún temporal junto al archivo");
        }

        // En el volcado: un CRLF partido entre los dos primeros bloques de 1 MiB del recuento ('\r' en el byte 1048575, '\n'
        // en el 1048576) cuenta como un CRLF.
        [Fact]
        public async Task EscrituraVolcada_CrlfPartidoEntreBloques_CuentaUnCrlf()
        {
            // Arrange
            string contenido = new string('a', 1048575) + "\r\n" + "b\n" + new string('c', 10) + "\r";
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, contenido);

            // Act
            ResultadoEscritura resultado = await Herramientas().EscribirArchivoAsync(Destino, Remoto("bloques.txt"), marca, contexto: contexto);
            contenidos.Soltar(volcado);

            // Assert
            _ = File.ReadAllBytes(Remoto("bloques.txt")).Should().Equal(Encoding.UTF8.GetBytes(contenido));
            _ = resultado.Mensaje.Should().StartWith($"Archivo escrito correctamente: {Remoto("bloques.txt")} ({contenido.Length} bytes; saltos de línea: 1 CRLF y 1 LF).");
        }

        // En el volcado (sftp o dd), sobrescribir un archivo con CRLF con un contenido sin ellos lo dice, con el recuento
        // que hizo el script en el servidor sobre el archivo anterior.
        [Fact]
        public async Task EscrituraVolcada_SobrescribirPerdiendoLosCrlf_LoDice()
        {
            // Arrange
            await File.WriteAllTextAsync(Remoto("windows.txt"), "uno\r\ndos\r\ntres\n");
            string contenido = string.Concat(Enumerable.Repeat("línea\n", 3000));
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, contenido);

            // Act
            ResultadoEscritura resultado = await Herramientas().EscribirArchivoAsync(Destino, Remoto("windows.txt"), marca, overwrite: true, contexto: contexto);
            contenidos.Soltar(volcado);

            // Assert
            _ = File.ReadAllBytes(Remoto("windows.txt")).Should().Equal(Encoding.UTF8.GetBytes(contenido));
            _ = resultado.Mensaje.Should().StartWith($"Archivo escrito correctamente: {Remoto("windows.txt")} ({Encoding.UTF8.GetByteCount(contenido)} bytes; saltos de línea: 0 CRLF y 3000 LF). ATENCIÓN: antes tenía 2 CRLF y 1 LF; has cambiado sus saltos de línea.");
        }

        // Sin overwrite, un archivo que ya existe: el mismo error que por el shell, sin tocarlo, y sin temporal en el servidor.
        [Fact]
        public async Task EscrituraVolcada_ArchivoQueYaExiste_ElMismoErrorQuePorElShell()
        {
            // Arrange
            await File.WriteAllTextAsync(Remoto("existe.txt"), "original\n");
            string contenido = new('z', 5000);
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, contenido);
            HerramientasSsh h = Herramientas();

            // Act
            NativeSshException grande = (await FluentActions.Awaiting(() => h.EscribirArchivoAsync(Destino, Remoto("existe.txt"), marca, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;
            contenidos.Soltar(volcado);
            NativeSshException pequeno = (await FluentActions.Awaiting(() => h.EscribirArchivoAsync(Destino, Remoto("existe.txt"), contenido)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = SinIds(grande.Message).Should().Be(SinIds(pequeno.Message));
            _ = File.ReadAllText(Remoto("existe.txt")).Should().Be("original\n");
            _ = ParcialesQueQuedan().Should().BeEmpty("el temporal de una escritura que no se colocó se borra");
        }

        // Fallo cerrado de coherencia: una marca sin su volcado, o un volcado con otro 'contenido', no escriben nada.
        [Fact]
        public async Task EscrituraVolcada_MarcaSinVolcadoOVolcadoAjeno_NoEscribeNada()
        {
            // Arrange
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, new string('a', 3000));
            HerramientasSsh h = Herramientas();

            // Act
            NativeSshException sinVolcado = (await FluentActions.Awaiting(() => h.EscribirArchivoAsync(Destino, Remoto("a.txt"), marca)).Should().ThrowAsync<NativeSshException>()).Which;
            NativeSshException ajeno = (await FluentActions.Awaiting(() => h.EscribirArchivoAsync(Destino, Remoto("b.txt"), "otro contenido", contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;
            contenidos.Soltar(volcado);
            NativeSshException soltado = (await FluentActions.Awaiting(() => h.EscribirArchivoAsync(Destino, Remoto("c.txt"), marca, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = sinVolcado.Message.Should().Be(ContenidosEntrantes.MensajeSinVolcado);
            _ = ajeno.Message.Should().Be(ContenidosEntrantes.MensajeVolcadoSinMarca);
            _ = soltado.Message.Should().Be(ContenidosEntrantes.MensajeNoEsDeEstaLlamada);
            _ = File.Exists(Remoto("a.txt")).Should().BeFalse();
            _ = File.Exists(Remoto("b.txt")).Should().BeFalse();
            _ = File.Exists(Remoto("c.txt")).Should().BeFalse();
            _ = Directory.Exists(DirectorioParciales).Should().BeFalse("no se envió nada al servidor");
        }

        // En un destino de solo lectura se rechaza igual que por el shell, sin enviar nada.
        [Fact]
        public async Task EscrituraVolcada_SoloLectura_SeRechazaIgualSinEnviarNada()
        {
            // Arrange
            _ = DestinosSoloLectura.TryParsear("127.0.0.1", out DestinosSoloLectura soloLectura, out _).Should().BeTrue();
            OpcionesNativeSsh opciones = Opciones with { SoloLectura = soloLectura };
            await using GestorSesiones gestor = new(_sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            string contenido = new('s', 5000);
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, contenido);

            // Act
            NativeSshException grande = (await FluentActions.Awaiting(() => h.EscribirArchivoAsync(Destino, Remoto("ro.txt"), marca, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;
            contenidos.Soltar(volcado);
            NativeSshException pequeno = (await FluentActions.Awaiting(() => h.EscribirArchivoAsync(Destino, Remoto("ro.txt"), contenido)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = grande.Message.Should().Be(pequeno.Message).And.Contain("solo lectura");
            _ = File.Exists(Remoto("ro.txt")).Should().BeFalse();
            _ = Directory.Exists(DirectorioParciales).Should().BeFalse("no se envió nada, ni el script de preparación");
        }

        // ssh_disconnect a mitad de la subida por canales (al leer el primer trozo): la escritura termina sin modificar el
        // destino, sin abrir otra sesión, y el temporal que no se pudo borrar se dice sin prometer que ssh_status lo lista (la
        // sesión que lo anotaría ya no existe). La lectura del primer trozo no sigue hasta que el cierre de la sesión ha
        // empezado (su token cancelado): sin eso, la subida por loopback podía llegar a colocar antes que el ssh_disconnect.
        [Fact]
        public async Task EscrituraVolcada_DisconnectDuranteLaSubida_DiceQueElTemporalQuedaSinPrometerSshStatus()
        {
            // Arrange
            await File.WriteAllTextAsync(Remoto("d.txt"), "original\n");
            string contenido = new('d', (3 * Trozo) + 10);
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, contenido);
            Task? desconexion = null;
            HerramientasSsh? h = null;
            h = new HerramientasSsh(_gestor, Opciones)
            {
                EnvolverOrigenPrueba = origen => new LecturaQueDispara(origen, () =>
                {
                    CancellationToken cierre = _gestor.ListarSesiones().Single().TokenCierre;
                    desconexion ??= Task.Run(() => h!.DesconectarAsync(Destino));
                    _ = SpinWait.SpinUntil(() => cierre.IsCancellationRequested, TimeSpan.FromSeconds(30)).Should().BeTrue("el cierre de la sesión empezó");
                })
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => h.EscribirArchivoAsync(Destino, Remoto("d.txt"), marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;
            if (desconexion is not null)
                await desconexion;
            contenidos.Soltar(volcado);

            // Assert
            _ = desconexion.Should().NotBeNull();
            _ = File.ReadAllText(Remoto("d.txt")).Should().Be("original\n");
            _ = _gestor.ListarSesiones().Should().BeEmpty();
            _ = error.Message.Should().NotContain("ssh_status lo lista");
            string[] parciales = ParcialesQueQuedan();
            _ = parciales.Should().ContainSingle("la sesión que podía borrarlo ya está cerrada");
            _ = error.Message.Should().Contain(parciales[0]).And.Contain("ya se cerró y native_ssh no abre otra para borrarlo");
        }

        // ssh_disconnect con la escritura volcada entre un trozo y otro (la pausa de pruebas antes del primero, de una hora): la
        // escritura termina en seguida con el error del cierre, sin modificar el destino, en lugar de seguir hasta su plazo.
        [Fact]
        public async Task EscrituraVolcada_DisconnectEntreTrozos_LaInterrumpeEnSeguida()
        {
            // Arrange
            await File.WriteAllTextAsync(Remoto("e.txt"), "original\n");
            string contenido = new('e', (3 * Trozo) + 10);
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, contenido);
            HerramientasSsh h = Herramientas(pausa: TimeSpan.FromHours(1));
            Task<ResultadoEscritura> escritura = h.EscribirArchivoAsync(Destino, Remoto("e.txt"), marca, overwrite: true, contexto: contexto);
            await EsperasPrueba.EsperarHastaAsync(() => ParcialesQueQuedan().Length > 0, TimeSpan.FromSeconds(30));

            // Act
            _ = (await h.DesconectarAsync(Destino)).IsHecho.Should().BeTrue();
            NativeSshException error = (await FluentActions.Awaiting(() => escritura.WaitAsync(TimeSpan.FromSeconds(60))).Should().ThrowAsync<NativeSshException>()).Which;
            contenidos.Soltar(volcado);

            // Assert
            // Por sftp lo dice el canal («durante la transferencia»), por canales exec la sesión («durante la operación»).
            _ = error.Message.Should().Contain($"La sesión con {Destino} se cerró (ssh_disconnect) durante la ").And.Contain("No se ha modificado");
            _ = File.ReadAllText(Remoto("e.txt")).Should().Be("original\n");
            _ = _gestor.ListarSesiones().Should().BeEmpty();
        }

        // ssh_disconnect con el contenido ya subido por canales y antes de colocarlo: la colocación va atada a la sesión de la
        // subida, así que no abre otra para colocarlo: el destino no cambia, no queda ninguna sesión y el temporal que no se
        // pudo borrar se dice sin prometer que ssh_status lo lista.
        [Fact]
        public async Task EscrituraVolcada_DisconnectAntesDeColocar_NoAbreOtraSesionNiColoca()
        {
            // Arrange
            await File.WriteAllTextAsync(Remoto("f.txt"), "original\n");
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, new string('f', (3 * Trozo) + 10));
            HerramientasSsh? h = null;
            h = new HerramientasSsh(_gestor, Opciones) { AntesDeColocarSubidaPrueba = async () => _ = (await h!.DesconectarAsync(Destino)).IsHecho.Should().BeTrue() };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => h.EscribirArchivoAsync(Destino, Remoto("f.txt"), marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;
            contenidos.Soltar(volcado);

            // Assert
            _ = _gestor.ListarSesiones().Should().BeEmpty("ssh_disconnect cerró la sesión y la colocación no abre otra");
            _ = File.ReadAllText(Remoto("f.txt")).Should().Be("original\n");
            _ = error.Message.Should().StartWith($"La escritura en '{Remoto("f.txt")}' no se hizo y '{Remoto("f.txt")}' no se ha modificado: la sesión con {Destino} se cerró o cambió mientras se subía el contenido").And.NotContain("ssh_status lo lista");
            string[] parciales = ParcialesQueQuedan();
            _ = parciales.Should().ContainSingle("la sesión que podía borrarlo ya está cerrada");
            _ = error.Message.Should().Contain(parciales[0]).And.Contain("ya se cerró y native_ssh no abre otra para borrarlo");
        }

        // Un flujo que llama a 'alLeer' la primera vez que se lee de él y delega en el original.
        private sealed class LecturaQueDispara(Stream interno, Action alLeer) : Stream
        {
            private int _isDisparado;

            public override bool CanRead => interno.CanRead;
            public override bool CanSeek => interno.CanSeek;
            public override bool CanWrite => false;
            public override long Length => interno.Length;
            public override long Position { get => interno.Position; set => interno.Position = value; }
            public override void Flush() => interno.Flush();
            public override long Seek(long offset, SeekOrigin origin) => interno.Seek(offset, origin);
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                Disparar();
                return interno.Read(buffer, offset, count);
            }

            public override int Read(Span<byte> buffer)
            {
                Disparar();
                return interno.Read(buffer);
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Disparar();
                return interno.ReadAsync(buffer, cancellationToken);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Disparar();
                return interno.ReadAsync(buffer, offset, count, cancellationToken);
            }

            private void Disparar()
            {
                if (Interlocked.Exchange(ref _isDisparado, 1) == 0)
                    alLeer();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    interno.Dispose();
                base.Dispose(disposing);
            }
        }

        // Cancelada a mitad de la subida (el token de la llamada): no se modifica el destino y el temporal se borra.
        [Fact]
        public async Task EscrituraVolcada_CanceladaDuranteLaSubida_NoTocaNadaYBorraElTemporal()
        {
            // Arrange: varios trozos con una pausa delante de cada uno.
            await File.WriteAllTextAsync(Remoto("c.txt"), "original\n");
            string contenido = new('c', (3 * Trozo) + 10);
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, contenido);
            HerramientasSsh h = Herramientas(pausa: TimeSpan.FromSeconds(3));
            using CancellationTokenSource cancelar = new();

            // Act
            Task<ResultadoEscritura> escritura = h.EscribirArchivoAsync(Destino, Remoto("c.txt"), marca, overwrite: true, contexto: contexto, cancellationToken: cancelar.Token);
            await EsperasPrueba.EsperarHastaAsync(() => ParcialesQueQuedan().Length > 0, TimeSpan.FromSeconds(30));
            await cancelar.CancelAsync();
            OperationCanceledException error = (await FluentActions.Awaiting(() => escritura).Should().ThrowAsync<OperationCanceledException>()).Which;
            contenidos.Soltar(volcado);

            // Assert
            _ = error.Message.Should().Contain("no se ha modificado");
            _ = File.ReadAllText(Remoto("c.txt")).Should().Be("original\n");
            _ = ParcialesQueQuedan().Should().BeEmpty();
            _ = contenidos.Vivos.Should().Be(0);
        }

        // Cancelada a mitad de la subida por el token de la llamada: el estado que dice el error es el que queda en el registro
        // (el que da ssh_status para esa petición), no uno en el mensaje y otro en ssh_status.
        [Fact]
        public async Task EscrituraVolcada_CanceladaDuranteLaSubida_ElEstadoDelErrorEsElDelRegistro()
        {
            // Arrange: varios trozos con una pausa delante de cada uno.
            await File.WriteAllTextAsync(Remoto("estado.txt"), "original\n");
            string contenido = new('e', (3 * Trozo) + 10);
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, contenido);
            HerramientasSsh h = Herramientas(pausa: TimeSpan.FromSeconds(3));
            using CancellationTokenSource cancelar = new();

            // Act
            Task<ResultadoEscritura> escritura = h.EscribirArchivoAsync(Destino, Remoto("estado.txt"), marca, overwrite: true, contexto: contexto, cancellationToken: cancelar.Token);
            await EsperasPrueba.EsperarHastaAsync(() => ParcialesQueQuedan().Length > 0, TimeSpan.FromSeconds(30));
            await cancelar.CancelAsync();
            OperationCanceledException error = (await FluentActions.Awaiting(() => escritura).Should().ThrowAsync<OperationCanceledException>()).Which;
            contenidos.Soltar(volcado);

            // Assert
            Match dicho = EstadoYPeticion().Match(error.Message);
            _ = dicho.Success.Should().BeTrue(error.Message);
            Peticion peticion = _gestor.BuscarPeticion(dicho.Groups["id"].Value);
            _ = peticion.Estado.ToString().Should().Be(dicho.Groups["estado"].Value, $"el error dice un estado y ssh_status otro: {error.Message}");
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
        }

        [GeneratedRegex(@"\(estado: (?<estado>[A-Za-z]+); petición (?<id>[0-9a-f]{32})\)")]
        private static partial Regex EstadoYPeticion();
    }
}

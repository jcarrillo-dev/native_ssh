using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // El 'contenido' grande de ssh_write_file sale del mensaje en el transporte a un archivo efímero de la bandeja: en el
    // mensaje queda una marca corta (el resto se corre, el JSON sigue siendo válido y el SDK lee un mensaje pequeño), y el
    // archivo tiene exactamente los bytes del contenido decodificado. Atado a su mensaje, se suelta siempre.
    public sealed class ContenidosEntrantesTests : IDisposable
    {
        private const int Umbral = 1024;
        private readonly string _bandeja = Directory.CreateTempSubdirectory("ns_esc_bandeja_").FullName;

        public void Dispose() => Directory.Delete(_bandeja, recursive: true);

        private ContenidosEntrantes Nuevo(int umbral = Umbral) => new(() => BandejaLocal.Crear(_bandeja, Path.GetTempPath(), Environment.UserName), umbral);

        private static readonly JsonSerializerOptions Escapando = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default };

        // Un tools/call con 'argumentos' (JSON) en una línea.
        private static byte[] Mensaje(string id, string nombre, string argumentos, string nombreName = "name", string nombreArguments = "arguments") =>
            Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"tools/call\",\"params\":{{\"{nombreName}\":\"{nombre}\",\"{nombreArguments}\":{argumentos}}}}}");

        private static string Escritura(string contenido, string clave = "contenido") =>
            $"{{\"destino\":\"a@b\",\"ruta\":\"/tmp/x\",\"{clave}\":{JsonSerializer.Serialize(contenido, Escapando)},\"overwrite\":true}}";

        private static byte[] Leer(ContenidoVolcado volcado)
        {
            byte[] bytes = new byte[volcado.Longitud];
            _ = RandomAccess.Read(volcado.Archivo, bytes, 0);
            return bytes;
        }

        private static string Contenido(byte[] mensaje, int longitud) =>
            JsonNode.Parse(mensaje.AsSpan(0, longitud))!["params"]!["arguments"]!["contenido"]!.GetValue<string>();

        [Fact]
        public void ContenidoGrande_SaleDelMensajeAlArchivoYQuedaLaMarca()
        {
            // Arrange
            string contenido = "\uFEFFlinea\r\n" + new string('x', 3000) + "\0 ñ \U0001F600 \"fin\"\n";
            byte[] mensaje = Mensaje("7", "ssh_write_file", Escritura(contenido));
            int longitud = mensaje.Length;
            ContenidosEntrantes contenidos = Nuevo();

            // Act
            ContenidoVolcado? volcado = contenidos.Volcar(mensaje, ref longitud);

            // Assert
            _ = volcado.Should().NotBeNull();
            using ContenidoVolcado dispuesto = volcado!;
            _ = volcado!.Rechazo.Should().BeNull();
            _ = volcado.Id.Should().Be(new RequestId(7));
            _ = Leer(volcado).Should().Equal(Encoding.UTF8.GetBytes(contenido));
            _ = longitud.Should().BeLessThan(300, "el resto del mensaje se corre hacia atrás");
            _ = Contenido(mensaje, longitud).Should().Be(volcado.Marca);
            _ = volcado.Marca.Should().StartWith(ContenidosEntrantes.PrefijoMarca);
            _ = JsonNode.Parse(mensaje.AsSpan(0, longitud))!["params"]!["arguments"]!["overwrite"]!.GetValue<bool>().Should().BeTrue();
            if (!OperatingSystem.IsWindows())
                _ = Directory.GetFiles(Path.Combine(_bandeja, BandejaLocal.NombreEscritura)).Should().BeEmpty("el archivo no tiene nombre (Linux y Unix; en Windows lo tiene hasta cerrarlo, DeleteOnClose)");
            _ = contenidos.Vivos.Should().Be(1);
        }

        // Alrededor del umbral (sobre los bytes del valor tal como llega): hasta el umbral, nada; por encima, el volcado.
        [Theory]
        [InlineData(Umbral - 1, false)]
        [InlineData(Umbral, false)]
        [InlineData(Umbral + 1, true)]
        public void AlrededorDelUmbral(int bytesEnElMensaje, bool isVolcado)
        {
            // Arrange
            byte[] mensaje = Mensaje("1", "ssh_write_file", Escritura(new string('a', bytesEnElMensaje)));
            int longitud = mensaje.Length;
            byte[] original = (byte[])mensaje.Clone();

            // Act
            using ContenidoVolcado? volcado = Nuevo().Volcar(mensaje, ref longitud);

            // Assert
            _ = (volcado is not null).Should().Be(isVolcado);
            if (!isVolcado)
            {
                _ = mensaje.Should().Equal(original, "sin volcado no se toca el mensaje");
                _ = longitud.Should().Be(mensaje.Length);
            }
        }

        // Lo que no es exactamente un ssh_write_file con 'contenido' de texto grande sigue por el camino de siempre.
        [Theory]
        [InlineData("ssh_upload_file", "contenido", "name", "arguments")]
        [InlineData("SSH_WRITE_FILE", "contenido", "name", "arguments")]
        [InlineData("ssh_write_file", "Contenido", "name", "arguments")]
        [InlineData("ssh_write_file", "otro", "name", "arguments")]
        public void NoEsElContenidoDeUnaEscritura_NoSeVuelca(string herramienta, string clave, string nombreName, string nombreArguments)
        {
            // Arrange
            byte[] mensaje = Mensaje("1", herramienta, Escritura(new string('a', 5000), clave), nombreName, nombreArguments);
            int longitud = mensaje.Length;

            // Act
            ContenidoVolcado? volcado = Nuevo().Volcar(mensaje, ref longitud);

            // Assert
            _ = volcado.Should().BeNull();
            _ = longitud.Should().Be(mensaje.Length);
        }

        // 'name' y 'arguments' sin distinguir mayúsculas, como el SDK; el valor de 'name', exacto.
        [Theory]
        [InlineData("Name", "Arguments")]
        [InlineData("NAME", "arguments")]
        [InlineData("na\\u006de", "argument\\u0073")]
        public void NombresDeParamsSinDistinguirMayusculas_SeVuelca(string nombreName, string nombreArguments)
        {
            // Arrange
            byte[] mensaje = Mensaje("1", "ssh_write_file", Escritura(new string('a', 5000)), nombreName, nombreArguments);
            int longitud = mensaje.Length;

            // Act
            using ContenidoVolcado? volcado = Nuevo().Volcar(mensaje, ref longitud);

            // Assert
            _ = volcado.Should().NotBeNull();
        }

        [Fact]
        public void ContenidoQueNoEsTexto_NoSeVuelca()
        {
            // Arrange: una lista grande (el validador la rechaza con su mensaje de siempre).
            byte[] mensaje = Mensaje("1", "ssh_write_file", $"{{\"destino\":\"a@b\",\"ruta\":\"x\",\"contenido\":[{string.Join(',', Enumerable.Repeat("1", 3000))}]}}");
            int longitud = mensaje.Length;

            // Act & Assert
            _ = Nuevo().Volcar(mensaje, ref longitud).Should().BeNull();
        }

        // Un contenido que no se puede decodificar (aquí, porque nadie lo examinó antes): Rechazo de validación con el texto
        // del validador, sin archivo; la marca sustituye igual al valor (el SDK no lee el texto grande).
        [Fact]
        public void ContenidoNoDecodificable_RechazoConElTextoDelValidador()
        {
            // Arrange
            byte[] mensaje = Mensaje("1", "ssh_write_file", $"{{\"destino\":\"a@b\",\"ruta\":\"x\",\"contenido\":\"{new string('a', 3000)}\\ud800\"}}");
            int longitud = mensaje.Length;

            // Act
            using ContenidoVolcado? volcado = Nuevo().Volcar(mensaje, ref longitud);

            // Assert
            _ = volcado!.IsRechazoDeValidacion.Should().BeTrue();
            _ = volcado.Rechazo.Should().Be(ValidadorArgumentos.MensajeNoDecodificable("ssh_write_file", "contenido"));
            _ = FluentActions.Invoking(() => volcado.Archivo).Should().Throw<ObjectDisposedException>();
            _ = Contenido(mensaje, longitud).Should().Be(volcado.Marca);
        }

        // Sin bandeja usable, el camino de siempre (y el mensaje sin tocar).
        [Fact]
        public void BandejaNoUsable_NoSeVuelca()
        {
            // Arrange: la bandeja es un archivo.
            string archivo = Path.Combine(_bandeja, "soy-un-archivo");
            File.WriteAllText(archivo, "x");
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(archivo, Path.GetTempPath(), Environment.UserName), Umbral);
            byte[] mensaje = Mensaje("1", "ssh_write_file", Escritura(new string('a', 5000)));
            int longitud = mensaje.Length;
            byte[] original = (byte[])mensaje.Clone();

            // Act
            ContenidoVolcado? volcado = contenidos.Volcar(mensaje, ref longitud);

            // Assert
            _ = volcado.Should().BeNull();
            _ = mensaje.Should().Equal(original);
        }

        // Sin bandeja usable y por encima de 1 MiB (donde el camino por el shell ya no se garantiza): rechazo veraz con la causa y
        // qué hacer, sin archivo, y la marca en el mensaje (el SDK no lee el texto grande); hasta 1 MiB, el camino de siempre.
        [Theory]
        [InlineData(ContenidosEntrantes.MaxSinBandeja, false)]
        [InlineData(ContenidosEntrantes.MaxSinBandeja + 1, true)]
        public void BandejaNoUsable_PorEncimaDe1MiB_RechazoConLaCausa(int bytesEnElMensaje, bool isRechazo)
        {
            // Arrange: la bandeja es un archivo.
            string archivo = Path.Combine(_bandeja, "soy-un-archivo");
            File.WriteAllText(archivo, "x");
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(archivo, Path.GetTempPath(), Environment.UserName), Umbral);
            byte[] mensaje = Mensaje("1", "ssh_write_file", Escritura(new string('a', bytesEnElMensaje)));
            int longitud = mensaje.Length;

            // Act
            using ContenidoVolcado? volcado = contenidos.Volcar(mensaje, ref longitud);

            // Assert
            _ = (volcado is not null).Should().Be(isRechazo);
            if (volcado is null)
                return;
            _ = volcado.Rechazo.Should().Contain("No se ha escrito nada").And.Contain(archivo).And.Contain("NATIVE_SSH_BANDEJA").And.NotContain("Arréglala").And.Contain("NO es atómico");
            _ = volcado.IsRechazoDeValidacion.Should().BeFalse();
            _ = FluentActions.Invoking(() => volcado.Archivo).Should().Throw<ObjectDisposedException>();
            _ = Contenido(mensaje, longitud).Should().Be(volcado.Marca);
        }

        // Atado a su mensaje: un tools/call lo lleva en sus Items; cualquier otra cosa lo suelta en el acto.
        [Fact]
        public void Atar_SoloUnToolsCallLoLleva()
        {
            // Arrange
            ContenidosEntrantes contenidos = Nuevo();
            byte[] m1 = Mensaje("1", "ssh_write_file", Escritura(new string('a', 5000)));
            byte[] m2 = Mensaje("2", "ssh_write_file", Escritura(new string('b', 5000)));
            int l1 = m1.Length;
            int l2 = m2.Length;
            ContenidoVolcado v1 = contenidos.Volcar(m1, ref l1)!;
            ContenidoVolcado v2 = contenidos.Volcar(m2, ref l2)!;
            JsonRpcRequest llamada = new() { Id = new RequestId(1), Method = RequestMethods.ToolsCall };
            JsonRpcResponse respuesta = new() { Id = new RequestId(2), Result = null };

            // Act
            contenidos.Atar(llamada, v1);
            contenidos.Atar(respuesta, v2);

            // Assert
            _ = ContenidosEntrantes.Obtener(llamada.Context!.Items).Should().BeSameAs(v1);
            _ = v1.Rechazo.Should().BeNull();
            _ = v2.Rechazo.Should().Be(ContenidosEntrantes.MensajeNoEsDeEstaLlamada);
            _ = contenidos.Vivos.Should().Be(1);
            contenidos.Vaciar();
            _ = contenidos.Vivos.Should().Be(0);
            _ = v1.Rechazo.Should().NotBeNull();
        }

        // Tomar: solo una vez y para su id; si no, Rechazo sin archivo.
        [Fact]
        public void Tomar_ConOtroIdODosVeces_EsUnRechazo()
        {
            // Arrange
            ContenidosEntrantes contenidos = Nuevo();
            byte[] m1 = Mensaje("1", "ssh_write_file", Escritura(new string('a', 5000)));
            byte[] m2 = Mensaje("2", "ssh_write_file", Escritura(new string('a', 5000)));
            int l1 = m1.Length;
            int l2 = m2.Length;
            ContenidoVolcado v1 = contenidos.Volcar(m1, ref l1)!;
            ContenidoVolcado v2 = contenidos.Volcar(m2, ref l2)!;

            // Act
            ContenidoVolcado otroId = v1.Tomar(new RequestId(99));
            ContenidoVolcado primera = v2.Tomar(new RequestId(2));
            string? rechazoPrimera = primera.Rechazo;
            ContenidoVolcado segunda = v2.Tomar(new RequestId(2));

            // Assert
            _ = otroId.Rechazo.Should().Be(ContenidosEntrantes.MensajeNoEsDeEstaLlamada);
            _ = rechazoPrimera.Should().BeNull();
            _ = segunda.Rechazo.Should().Be(ContenidosEntrantes.MensajeNoEsDeEstaLlamada);
            contenidos.Vaciar();
        }

        // Respondido su id, lo que nadie tomó se suelta; lo tomado, no (lo suelta su filtro al terminar la llamada).
        [Fact]
        public void Descartar_SoloLoQueNadieTomo()
        {
            // Arrange
            ContenidosEntrantes contenidos = Nuevo();
            byte[] m1 = Mensaje("5", "ssh_write_file", Escritura(new string('a', 5000)));
            byte[] m2 = Mensaje("5", "ssh_write_file", Escritura(new string('a', 5000)));
            int l1 = m1.Length;
            int l2 = m2.Length;
            ContenidoVolcado tomado = contenidos.Volcar(m1, ref l1)!;
            ContenidoVolcado libre = contenidos.Volcar(m2, ref l2)!;
            _ = tomado.Tomar(new RequestId(5));

            // Act
            contenidos.Descartar(new RequestId(5));

            // Assert
            _ = tomado.Rechazo.Should().BeNull();
            _ = Leer(tomado).Should().HaveCount(5000);
            _ = libre.Rechazo.Should().NotBeNull();
            _ = contenidos.Vivos.Should().Be(1);
            contenidos.Soltar(tomado);
            _ = contenidos.Vivos.Should().Be(0);
        }

        // Prueba de propiedad (bytes): para cualquier texto, lo volcado es exactamente lo que el SDK habría enlazado como
        // 'contenido' (el string del camino pequeño, en UTF-8), alrededor del umbral y con escapes partidos justo en el borde.
        [Fact]
        public void Propiedad_ElArchivoTieneLosBytesDelCaminoPequeno()
        {
            Random azar = new(24102026);
            string[] piezas = ["a", "\n", "\r\n", "\"", "\\", "\0", "\u0001", "ñ", "中", "\U0001F600", "\uFEFF", "\t", "/"];
            ContenidosEntrantes contenidos = Nuevo(Umbral);
            for (int caso = 0; caso < 600; caso++)
            {
                // Arrange: un texto cuyo valor JSON mide alrededor del umbral (±16 bytes), relleno con 'a' hasta la longitud.
                StringBuilder texto = new();
                while (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(texto.ToString(), Escapando)) - 2 < Umbral - 16 + azar.Next(0, 32))
                    _ = texto.Append(piezas[azar.Next(piezas.Length)]);
                string contenido = texto.ToString();
                byte[] mensaje = Mensaje("1", "ssh_write_file", Escritura(contenido));
                byte[] pequeno = (byte[])mensaje.Clone();
                int longitud = mensaje.Length;

                // Act
                using ContenidoVolcado? volcado = contenidos.Volcar(mensaje, ref longitud);

                // Assert: el camino pequeño (el SDK lee el mensaje entero) da el mismo texto.
                string delSdk = Contenido(pequeno, pequeno.Length);
                _ = delSdk.Should().Be(contenido);
                if (volcado is not null)
                {
                    _ = Leer(volcado).Should().Equal(Encoding.UTF8.GetBytes(delSdk), $"caso {caso}");
                    contenidos.Soltar(volcado);
                }
                else
                    _ = mensaje.Should().Equal(pequeno);
            }

            _ = contenidos.Vivos.Should().Be(0);
        }

        // Escapes partidos en el borde: un \uXXXX (y un par sustituto) que empieza justo antes del umbral y termina después.
        [Theory]
        [InlineData(@"\u00e9")]
        [InlineData(@"\ud83d\ude00")]
        [InlineData(@"\u0000")]
        [InlineData(@"\n")]
        public void EscapeEnElBordeDelUmbral(string escape)
        {
            for (int desplazamiento = -14; desplazamiento <= 2; desplazamiento++)
            {
                // Arrange: relleno de 'a' para que el escape empiece en Umbral + desplazamiento.
                string crudo = new string('a', Umbral + desplazamiento) + escape + "zz";
                byte[] mensaje = Mensaje("1", "ssh_write_file", $"{{\"destino\":\"a@b\",\"ruta\":\"x\",\"contenido\":\"{crudo}\"}}");
                byte[] pequeno = (byte[])mensaje.Clone();
                int longitud = mensaje.Length;

                // Act
                using ContenidoVolcado? volcado = Nuevo().Volcar(mensaje, ref longitud);

                // Assert
                string delSdk = Contenido(pequeno, pequeno.Length);
                _ = (volcado is not null).Should().Be(crudo.Length > Umbral, $"el valor mide {crudo.Length} bytes tal como llega");
                _ = volcado is not null
                    ? Leer(volcado).Should().Equal(Encoding.UTF8.GetBytes(delSdk), $"desplazamiento {desplazamiento}")
                    : mensaje.Should().Equal(pequeno);
            }
        }

        // El transporte stdio, de punta a punta: la línea que llega al SDK es corta, lleva la marca y su volcado en los Items, y
        // el búfer vuelve a cero.
        [Fact]
        public async Task TransporteStdio_EntregaElMensajeConLaMarcaYElVolcadoEnSusItems()
        {
            // Arrange
            ContenidosEntrantes contenidos = Nuevo();
            string contenido = new string('q', 200_000) + "\r\nfin";
            byte[] linea = [.. Mensaje("3", "ssh_write_file", Escritura(contenido)), (byte)'\n'];
            MemoryStream salida = new();
            TransporteStdio transporte = new(new EntradaEnTrozosStream(linea, 4096), salida, null, null, null, contenidos);
            List<JsonRpcMessage> mensajes = [];

            // Act
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                mensajes.Add(mensaje);

            // Assert
            JsonRpcRequest peticion = mensajes.Should().ContainSingle().Which.Should().BeOfType<JsonRpcRequest>().Subject;
            ContenidoVolcado volcado = ContenidosEntrantes.Obtener(peticion.Context!.Items)!;
            _ = Leer(volcado).Should().Equal(Encoding.UTF8.GetBytes(contenido));
            _ = peticion.Params!["arguments"]!["contenido"]!.GetValue<string>().Should().Be(volcado.Marca);
            _ = transporte.BuferParaPruebas.IndexOfAnyExcept((byte)0).Should().Be(-1);
            await transporte.DisposeAsync();
            _ = contenidos.Vivos.Should().Be(0, "al cerrar el transporte se suelta todo");
        }

        // Fallo cerrado frente al detector: 'contenido' y 'Contenido' (repetido para el SDK, que no distingue mayúsculas) se
        // rechazan antes de volcar nada; un lote (lista) no se vuelca ni se entrega; una respuesta con 'params' de escritura
        // suelta su volcado al momento.
        [Theory]
        [InlineData("dos")]
        [InlineData("lote")]
        [InlineData("respuesta")]
        public async Task TransporteStdio_MalformadosOQueNoSonLlamadas_NoDejanVolcados(string caso)
        {
            // Arrange
            ContenidosEntrantes contenidos = Nuevo();
            string grande = new('g', 5000);
            string linea = caso switch
            {
                "dos" => $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"contenido\":\"{grande}\",\"Contenido\":\"{grande}\"}}}}}}",
                "lote" => $"[{Encoding.UTF8.GetString(Mensaje("1", "ssh_write_file", Escritura(grande)))}]",
                _ => $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{{}},\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"contenido\":\"{grande}\"}}}}}}"
            };
            byte[] entrada = Encoding.UTF8.GetBytes(linea + "\n");
            MemoryStream salida = new();
            TransporteStdio transporte = new(new EntradaEnTrozosStream(entrada, 4096), salida, null, null, null, contenidos);
            List<JsonRpcMessage> mensajes = [];

            // Act
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                mensajes.Add(mensaje);

            // Assert
            _ = contenidos.Vivos.Should().Be(0);
            _ = mensajes.OfType<JsonRpcRequest>().Should().BeEmpty();
            if (caso == "dos")
                _ = Encoding.UTF8.GetString(salida.ToArray()).Should().Contain(TransporteStdio.MensajeNombreRepetido);
            _ = transporte.BuferParaPruebas.IndexOfAnyExcept((byte)0).Should().Be(-1);
            await transporte.DisposeAsync();
        }

        // Por HTTP, tras volcar el 'contenido' el cuerpo se acorta, y lo que queda detrás en el búfer
        // fijado (la cola desplazada: el final del contenido y lo que viniera detrás, aquí un 'texto') queda a cero ANTES de
        // entregar la petición, no al terminarla. Antes quedaban en claro durante toda la llamada. (Con 'secreto' en los
        // argumentos de otra herramienta el mensaje ya no llega aquí: el transporte lo rechaza antes, SecretoFueraDeSitioTests.)
        [Fact]
        public async Task FiltroEntradaHttp_TrasVolcar_LaColaDelBuferQuedaACeroDuranteLaLlamada()
        {
            // Arrange
            ContenidosEntrantes contenidos = Nuevo();
            const string Secreto = "CLAVE_SECRETA_DE_LA_COLA_99182";
            string argumentos = $"{{\"destino\":\"a@b\",\"ruta\":\"/tmp/x\",\"contenido\":\"{new string('C', 4096)}\",\"texto\":\"{Secreto}\"}}";
            byte[] cuerpo = Mensaje("4", "ssh_write_file", argumentos);
            Microsoft.AspNetCore.Http.DefaultHttpContext contexto = new();
            contexto.Request.Method = "POST";
            contexto.Request.Body = new MemoryStream(cuerpo);
            contexto.Request.ContentLength = cuerpo.Length;
            int longitudEntregada = -1;
            byte[]? cola = null;
            bool hasSecreto = true;

            // Act
            await FiltroEntradaHttp.ProcesarAsync(contexto, () =>
            {
                // El búfer fijado de debajo del flujo que lee el SDK (no es visible: se lee por reflexión, solo en la prueba).
                byte[] bufer = (byte[])typeof(MemoryStream).GetField("_buffer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(contexto.Request.Body)!;
                longitudEntregada = (int)contexto.Request.ContentLength!;
                cola = bufer.AsSpan(longitudEntregada, cuerpo.Length - longitudEntregada).ToArray();
                hasSecreto = bufer.AsSpan(0, longitudEntregada).IndexOf(Encoding.UTF8.GetBytes(Secreto)) >= 0;
                return Task.CompletedTask;
            }, contenidos);

            // Assert
            _ = longitudEntregada.Should().BePositive().And.BeLessThan(cuerpo.Length, "el contenido se volcó y el cuerpo se acortó");
            _ = cola!.Should().OnlyContain(b => b == 0, "la cola desplazada queda a cero antes de entregar la petición");
            _ = hasSecreto.Should().BeTrue("sin 'secreto', el 'texto' es un argumento más y llega al SDK en lo entregado (no en la cola)");
            _ = contenidos.Vivos.Should().Be(0);
        }

        // HTTP: el cuerpo que lee el SDK es corto y lleva la marca, el volcado está en el flujo de la petición y se suelta al
        // terminarla aunque nadie lo tome.
        [Fact]
        public async Task FiltroEntradaHttp_ElCuerpoLlevaLaMarcaYElVolcadoSeSueltaAlTerminar()
        {
            // Arrange
            ContenidosEntrantes contenidos = Nuevo();
            string contenido = new string('h', 100_000) + "\r\nfin";
            byte[] cuerpo = Mensaje("4", "ssh_write_file", Escritura(contenido));
            Microsoft.AspNetCore.Http.DefaultHttpContext contexto = new();
            contexto.Request.Method = "POST";
            contexto.Request.Body = new MemoryStream(cuerpo);
            contexto.Request.ContentLength = cuerpo.Length;
            string? leido = null;
            ContenidoVolcado? enLaPeticion = null;
            byte[]? enElArchivo = null;

            // Act
            await FiltroEntradaHttp.ProcesarAsync(contexto, async () =>
            {
                using StreamReader lector = new(contexto.Request.Body);
                leido = await lector.ReadToEndAsync();
                enLaPeticion = ContenidosEntrantes.ActualHttp.Value;
                enElArchivo = Leer(enLaPeticion!);
            }, contenidos);

            // Assert
            _ = JsonNode.Parse(leido!)!["params"]!["arguments"]!["contenido"]!.GetValue<string>().Should().Be(enLaPeticion!.Marca);
            _ = contexto.Request.ContentLength.Should().Be(Encoding.UTF8.GetByteCount(leido!));
            _ = enElArchivo.Should().Equal(Encoding.UTF8.GetBytes(contenido));
            _ = contenidos.Vivos.Should().Be(0, "al terminar la petición se suelta");
            _ = enLaPeticion.Rechazo.Should().NotBeNull();
        }

        // Una línea de más de MaxBytesLinea se descarta sin procesarla, con un error con su id; la siguiente se procesa.
        [Fact]
        public async Task TransporteStdio_LineaDemasiadoLarga_SeDescartaConSuIdYSigue()
        {
            // Arrange
            byte[] enorme = [.. Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":41,\"method\":\"tools/call\",\"params\":{\"name\":\"ssh_write_file\",\"arguments\":{\"contenido\":\""), .. Enumerable.Repeat((byte)'a', TransporteStdio.MaxBytesLinea), .. "\"}}}\n"u8.ToArray(), .. Encoding.UTF8.GetBytes(TransporteStdioTests.Linea(42, "ssh_exec", "{\"destino\":\"a@b\"}") + "\n")];
            MemoryStream salida = new();
            TransporteStdio transporte = new(new EntradaEnTrozosStream(enorme, 1 << 20), salida, null, null);
            List<JsonRpcMessage> mensajes = [];

            // Act
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(60));
            await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                mensajes.Add(mensaje);

            // Assert
            _ = mensajes.Should().ContainSingle().Which.Should().BeOfType<JsonRpcRequest>().Which.Id.Should().Be(new RequestId(42));
            JsonNode error = JsonNode.Parse(Encoding.UTF8.GetString(salida.ToArray()).Split('\n')[0])!;
            _ = error["id"]!.GetValue<int>().Should().Be(41);
            _ = error["error"]!["message"]!.GetValue<string>().Should().Be(TransporteStdio.MensajeDemasiadoGrande);
            _ = transporte.BuferParaPruebas.Length.Should().BeLessThanOrEqualTo(TransporteStdio.MaxBytesRetenidos);
            await transporte.DisposeAsync();
        }

        private static byte[] LineaEnorme(int id) =>
            [.. Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"contenido\":\""), .. Enumerable.Repeat((byte)'a', TransporteStdio.MaxBytesLinea), .. "\"}}}\n"u8.ToArray()];

        private static byte[] Ping(int id, int relleno = 0) => Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"ping\",\"params\":{{\"r\":\"{new string('r', relleno)}\"}}}}\n");

        // Sin EOF, como un cliente que espera la respuesta antes de enviar más: lo que ya está en el búfer tras la línea
        // descartada se procesa enseguida (antes se quedaba sin mirar hasta el siguiente '\n' o el cierre de stdin), también si
        // llega partido entre lecturas, si es más que el búfer inicial, o si es otra línea demasiado larga.
        [Theory]
        [InlineData("entera detrás")]
        [InlineData("dos detrás")]
        [InlineData("mayor que el búfer inicial")]
        [InlineData("otra enorme detrás")]
        [InlineData("partida entre lecturas")]
        [InlineData("en la lectura siguiente")]
        public async Task TransporteStdio_LineaDemasiadoLarga_LoQueLaSigueSeProcesaSinEsperarAlCierre(string caso)
        {
            // Arrange
            using EntradaSinFinStream entrada = new();
            MemoryStream salida = new();
            TransporteStdio transporte = new(entrada, salida, null, null);
            byte[] enorme = LineaEnorme(900);
            (byte[][] Bloques, int[] Errores, int[] Mensajes) plan = caso switch
            {
                "entera detrás" => ([[.. enorme, .. Ping(901)]], [900], [901]),
                "dos detrás" => ([[.. enorme, .. Ping(901), .. Ping(902)]], [900], [901, 902]),
                "mayor que el búfer inicial" => ([[.. enorme, .. Ping(901, TransporteStdio.TamanoInicial * 3), .. Ping(902)]], [900], [901, 902]),
                "otra enorme detrás" => ([[.. enorme, .. LineaEnorme(901), .. Ping(902)]], [900, 901], [902]),
                "partida entre lecturas" => ([[.. enorme, .. Ping(901)[..10]], Ping(901)[10..]], [900], [901]),
                _ => ([enorme, Ping(901)], [900], [901])
            };

            // Act
            foreach (byte[] bloque in plan.Bloques)
                entrada.Enviar(bloque);
            List<string> recibidos = [];
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            while (recibidos.Count < plan.Mensajes.Length)
                recibidos.Add(((JsonRpcRequest)await transporte.MessageReader.ReadAsync(plazo.Token)).Id.ToString());

            // Assert: los errores de las líneas descartadas se pidieron antes de entregar lo que las sigue, pero salen en otro hilo:
            // se espera a que salgan antes de mirar la salida.
            _ = recibidos.Should().Equal(plan.Mensajes.Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            await transporte.RespuestaDelLectorParaPruebas.WaitAsync(plazo.Token);
            string[] errores = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            _ = errores.Select(e => JsonNode.Parse(e)!["id"]!.GetValue<int>()).Should().Equal(plan.Errores);
            _ = errores.Should().OnlyContain(e => e.Contains(TransporteStdio.MensajeDemasiadoGrande, StringComparison.Ordinal));
            await transporte.DisposeAsync();
        }
    }
}

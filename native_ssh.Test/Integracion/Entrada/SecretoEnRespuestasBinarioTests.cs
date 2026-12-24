using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Por el binario, con el SDK delante: un secreto enviado con ssh_input y secreto=true no sale en lo que devuelve el servidor
    // en las respuestas de las herramientas que lo tapan al componer (FiltroTapado: ssh_logs, ssh_stat, ssh_find, ssh_list_dir,
    // ssh_search, ssh_info), ni entero ni en trozo, tampoco cuando native_ssh transforma ese texto antes: el corte de la vista
    // previa de ssh_logs con guardarLocal, el escape JSON de una respuesta estructurada, el escape de un nombre de un listado o el
    // saneado y el recorte de un valor del servidor. Lo devuelve el servidor (un log, el destino de un enlace, un nombre de
    // archivo, el aviso de su sshd), no un argumento del modelo. Además, ssh_write_file rechaza un contenido volcado (de más
    // de 320 KiB) que lleve la marca. Sin el interruptor de volcados.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class SecretoEnRespuestasBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Marca = "[native_ssh: secreto oculto]";

        private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_secresp_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;

        private string Pm2Home => Path.Combine(_directorio, "pm2");
        private string Bandeja => Path.Combine(_directorio, "bandeja");

        public Task InitializeAsync()
        {
            _ = Directory.CreateDirectory(Path.Combine(Pm2Home, "logs"));
            _ = Directory.CreateDirectory(Bandeja);
            File.SetUnixFileMode(Bandeja, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            if (_cliente is not null)
                await _cliente.DisposeAsync();
            _sshd?.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        // El binario contra un sshd confinado (con 'extra' en su configuración) y el secreto ya enviado con secreto=true y
        // guardado en la variable PW del shell de la sesión.
        private async Task<(ClienteMcpBinario Cliente, string Destino)> PrepararAsync(string secreto, string extra = "")
        {
            _sshd = new SshdPropio($"SetEnv PM2_HOME={Pm2Home}\n{extra}");
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Bandeja
            };
            ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            _cliente = cliente;
            string destino = _sshd.Sshd.Destino.Clave;
            (bool _, string lectura) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -r PW; echo leida", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo");
            (bool isError, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isError.Should().BeFalse(entrada);
            return (cliente, destino);
        }

        // El secreto como lo escribe el serializador de las respuestas JSON (sin las comillas de la cadena).
        private static string FormaJson(string secreto) => JsonSerializer.Serialize(secreto, Json)[1..^1];

        // Como lo escribe el escape de un nombre de listado: solo '"' y '\' (lo demás, tal cual).
        private static string FormaNombre(string secreto) => secreto.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

        private static void SinElSecreto(string texto, string secreto, string que)
        {
            _ = texto.Should().NotContain(secreto, que);
            _ = texto.Should().NotContain(FormaJson(secreto), que);
            _ = texto.Should().NotContain(FormaNombre(secreto), que);
        }

        // Ningún trozo del secreto (ASCII) de 'minimo' bytes o más. Los secretos de estas pruebas no comparten trozos con los
        // textos de native_ssh (la marca, «final»…), que la respuesta también lleva.
        private static void SinTrozo(string texto, string secreto, int minimo, string que)
        {
            for (int inicio = 0; inicio + minimo <= secreto.Length; inicio++)
                _ = texto.Should().NotContain(secreto.Substring(inicio, minimo), $"{que}: un trozo del secreto desde el byte {inicio}");
        }

        // La vista previa de ssh_logs con guardarLocal corta cada línea a 512 caracteres: un secreto a caballo del corte no deja
        // su principio a la vista (antes salían sus 12 primeros bytes, sin marca). Y sin guardarLocal, la línea sale tapada.
        [Fact]
        public async Task Logs_VistaPreviaDeGuardarLocal_UnSecretoEnElCorteNoDejaSuPrincipio()
        {
            // Arrange
            const string Secreto = "Qz7Xk9Wv2Mj4PlRtGhUyFdSaAB";
            File.WriteAllText(Path.Combine(Pm2Home, "logs", "app-out.log"), $"primera\n{new string('0', 500)}{Secreto} fin\n");
            (ClienteMcpBinario cliente, string destino) = await PrepararAsync(Secreto);

            // Act
            (bool isErrorLocal, string local) = await cliente.LlamarAsync("ssh_logs", new JsonObject { ["destino"] = destino, ["fuente"] = "pm2", ["nombre"] = "app", ["lineas"] = 5, ["guardarLocal"] = true });
            (bool isErrorSin, string sin) = await cliente.LlamarAsync("ssh_logs", new JsonObject { ["destino"] = destino, ["fuente"] = "pm2", ["nombre"] = "app", ["lineas"] = 5 });
            salida.WriteLine($"con guardarLocal: {local}\nsin guardarLocal: {sin}");

            // Assert
            _ = isErrorLocal.Should().BeFalse(local);
            _ = isErrorSin.Should().BeFalse(sin);
            SinTrozo(local, Secreto, 4, "la vista previa de guardarLocal");
            _ = local.Should().Contain(" […]", "la línea sigue cortada");
            SinElSecreto(sin, Secreto, "ssh_logs sin guardarLocal");
            _ = sin.Should().Contain(Marca);
        }

        // El archivo local de ssh_logs con guardarLocal es lo que devolvió el servidor, y el modelo lo lee con sus herramientas:
        // lleva la marca en lugar del secreto (antes, en claro), y la respuesta lleva el aviso de la marca, una vez.
        [Fact]
        public async Task Logs_ArchivoLocalDeGuardarLocal_LlevaLaMarcaEnLugarDelSecreto()
        {
            // Arrange
            const string Secreto = "Vb3Nc6Xz9Lk2Jh5GfDwRtYuQmP";
            File.WriteAllText(Path.Combine(Pm2Home, "logs", "app-out.log"), $"primera {Secreto}\nsegunda\ntercera {Secreto} fin\n");
            (ClienteMcpBinario cliente, string destino) = await PrepararAsync(Secreto);

            // Act
            (bool isError, string local) = await cliente.LlamarAsync("ssh_logs", new JsonObject { ["destino"] = destino, ["fuente"] = "pm2", ["nombre"] = "app", ["lineas"] = 5, ["guardarLocal"] = true });
            salida.WriteLine(local);

            // Assert
            _ = isError.Should().BeFalse(local);
            int inicio = local.IndexOf("archivo local: ", StringComparison.Ordinal) + "archivo local: ".Length;
            string archivo = File.ReadAllText(local[inicio..local.IndexOf('\n', inicio)]);
            salida.WriteLine(archivo);
            _ = archivo.Should().NotContain(Secreto).And.Contain($"primera {Marca}\n").And.Contain($"tercera {Marca} fin\n");
            _ = local.Should().Contain($" bytes; lleva la marca {Marca}.\n", "la línea del tamaño dice que el archivo local lleva la marca");
            _ = Veces(local, AvisoMarca).Should().Be(1);
        }

        // El aviso del archivo local depende de si el archivo guarda la marca, no de lo que enseña la vista previa: aquí la línea
        // con el secreto queda fuera de sus últimas líneas, y la respuesta lleva el aviso igual.
        [Fact]
        public async Task Logs_ArchivoLocalDeGuardarLocal_LaMarcaFueraDeLaVistaPrevia_LlevaElAviso()
        {
            // Arrange
            const string Secreto = "Hw5Jc8Nv2Ps7Ty4Lm9Qb";
            string[] lineas = [$"primera {Secreto}", .. Enumerable.Range(2, 15).Select(i => $"linea {i}")];
            File.WriteAllText(Path.Combine(Pm2Home, "logs", "app-out.log"), string.Join('\n', lineas) + "\n");
            (ClienteMcpBinario cliente, string destino) = await PrepararAsync(Secreto);

            // Act
            (bool isError, string local) = await cliente.LlamarAsync("ssh_logs", new JsonObject { ["destino"] = destino, ["fuente"] = "pm2", ["nombre"] = "app", ["lineas"] = 16, ["guardarLocal"] = true });
            salida.WriteLine(local);

            // Assert
            _ = isError.Should().BeFalse(local);
            int inicio = local.IndexOf("archivo local: ", StringComparison.Ordinal) + "archivo local: ".Length;
            string archivo = File.ReadAllText(local[inicio..local.IndexOf('\n', inicio)]);
            _ = archivo.Should().NotContain(Secreto).And.Contain($"primera {Marca}\n");
            string sinAviso = local.Replace($"[{AvisoMarca}]", string.Empty, StringComparison.Ordinal);
            _ = sinAviso[sinAviso.IndexOf("[vista previa", StringComparison.Ordinal)..].Should().NotContain(Marca, "la línea con la marca no está entre las últimas");
            _ = local.Should().NotContain(Secreto);
            _ = Veces(local, AvisoMarca).Should().Be(1);
        }

        // Con 'lineas', native_ssh pide una de más y la quita del archivo local (la más antigua): si es la que llevaba el secreto,
        // ni el archivo ni la vista previa lo llevan, y la respuesta no lleva el aviso de la marca.
        [Fact]
        public async Task Logs_ArchivoLocalDeGuardarLocal_LaLineaDeMasQuitada_SinElAvisoDeLaMarca()
        {
            // Arrange
            const string Secreto = "Tn6Yh2Kp9Ws4Dq7Fm3Zx";
            File.WriteAllText(Path.Combine(Pm2Home, "logs", "app-out.log"), $"primera {Secreto}\nsegunda\ntercera\n");
            (ClienteMcpBinario cliente, string destino) = await PrepararAsync(Secreto);

            // Act
            (bool isError, string local) = await cliente.LlamarAsync("ssh_logs", new JsonObject { ["destino"] = destino, ["fuente"] = "pm2", ["nombre"] = "app", ["lineas"] = 2, ["guardarLocal"] = true });
            salida.WriteLine(local);

            // Assert
            _ = isError.Should().BeFalse(local);
            int inicio = local.IndexOf("archivo local: ", StringComparison.Ordinal) + "archivo local: ".Length;
            string archivo = File.ReadAllText(local[inicio..local.IndexOf('\n', inicio)]);
            salida.WriteLine(archivo);
            _ = archivo.Should().NotContain(Secreto).And.NotContain(Marca).And.Contain("segunda\ntercera\n");
            _ = local.Should().NotContain(Secreto).And.NotContain(Marca).And.NotContain(AvisoMarca, "el archivo no guarda la marca");
        }

        // Una línea de más de 64 KiB: la vista previa enseña sus últimos 512 caracteres; un secreto a caballo del principio de lo
        // enseñado no deja su final a la vista.
        [Fact]
        public async Task Logs_VistaPreviaDeGuardarLocal_LineaEnormeConUnSecretoAlPrincipioDeLoEnsenado()
        {
            // Arrange
            const string Secreto = "Hq5Zr8Tn3Bw6YkPvLcNxMjWeCD";
            File.WriteAllText(Path.Combine(Pm2Home, "logs", "app-out.log"), $"{new string('1', 70_000)}{Secreto}{new string('2', 500)}\n");
            (ClienteMcpBinario cliente, string destino) = await PrepararAsync(Secreto);

            // Act
            (bool isError, string local) = await cliente.LlamarAsync("ssh_logs", new JsonObject { ["destino"] = destino, ["fuente"] = "pm2", ["nombre"] = "app", ["lineas"] = 5, ["guardarLocal"] = true });
            salida.WriteLine(local);

            // Assert
            _ = isError.Should().BeFalse(local);
            _ = local.Should().Contain("[…]");
            SinTrozo(local, Secreto, 4, "el final de la línea enorme");
        }

        // El destino de un enlace (ssh_stat, respuesta JSON) con un secreto con '"', '\', '\'' y no ASCII: el serializador lo
        // escapa ('"' como \", '\' como \\) y antes el filtro no reconocía esa forma.
        [Fact]
        public async Task Stat_ElDestinoDeUnEnlaceConElSecretoEscapadoEnJson_SaleTapado()
        {
            // Arrange
            const string Secreto = "Cl\"av'e\\9ñ-7f";
            (ClienteMcpBinario cliente, string destino) = await PrepararAsync(Secreto);
            string enlace = $"{_directorio}/enlace";
            (bool _, string crear) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"ln -s \"/srv/x_$PW\" '{enlace}' && echo creado", ["esperarSegundos"] = 10 });

            // Act
            (bool isError, string stat) = await cliente.LlamarAsync("ssh_stat", new JsonObject { ["destino"] = destino, ["ruta"] = enlace });
            salida.WriteLine($"crear: {crear}\nstat: {stat}");

            // Assert
            _ = crear.Should().Contain("creado");
            _ = isError.Should().BeFalse(stat);
            SinElSecreto(stat, Secreto, "ssh_stat");
            _ = stat.Should().Contain(Marca);
        }

        // Nombres de archivo que empiezan por '[' (el listado los escribe entre comillas, escapados como una cadena JSON) con el
        // secreto dentro, también con un carácter fuera del plano básico (que el escape del nombre deja tal cual): ni ssh_find
        // ni ssh_list_dir ni ssh_search los devuelven.
        [Fact]
        public async Task Find_ListDir_Search_NombresEscapadosConElSecreto_SalenTapados()
        {
            // Arrange
            const string Secreto = "Nom\"bre\\ñ😀-c4";
            (ClienteMcpBinario cliente, string destino) = await PrepararAsync(Secreto);
            string carpeta = $"{_directorio}/nombres";
            (bool _, string crear) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"mkdir -p '{carpeta}' && printf 'linea buscable\\n' > \"{carpeta}/[n_$PW\" && echo creado", ["esperarSegundos"] = 10 });
            _ = await cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = destino, ["ruta"] = carpeta });

            // Act
            (bool isErrorFind, string find) = await cliente.LlamarAsync("ssh_find", new JsonObject { ["destino"] = destino, ["patron"] = "*", ["ruta"] = "." });
            (bool isErrorLista, string lista) = await cliente.LlamarAsync("ssh_list_dir", new JsonObject { ["destino"] = destino, ["ruta"] = carpeta, ["incluirArchivos"] = true });
            (bool isErrorBusqueda, string busqueda) = await cliente.LlamarAsync("ssh_search", new JsonObject { ["destino"] = destino, ["patron"] = "buscable", ["ruta"] = "." });
            salida.WriteLine($"crear: {crear}\nfind: {find}\nlist_dir: {lista}\nsearch: {busqueda}");

            // Assert
            _ = crear.Should().Contain("creado");
            _ = isErrorFind.Should().BeFalse(find);
            _ = isErrorLista.Should().BeFalse(lista);
            _ = isErrorBusqueda.Should().BeFalse(busqueda);
            foreach ((string que, string texto) in new[] { ("ssh_find", find), ("ssh_list_dir", lista), ("ssh_search", busqueda) })
            {
                SinElSecreto(texto, Secreto, que);
                _ = texto.Should().Contain(Marca, que);
            }
        }

        // El aviso del sshd (su versión con VersionAddendum, que ssh_info da en el detalle, saneado y recortado a 200
        // caracteres): un secreto a caballo del recorte no deja su principio. Delante, «SSH-2.0-OpenSSH_<versión> » (unos 21 a
        // 23 caracteres) y 160 'v': el recorte cae dentro del secreto (29 caracteres) con cualquier versión de esa longitud.
        [Fact]
        public async Task Info_ElAvisoDelServidorRecortadoConElSecreto_NoDejaUnTrozo()
        {
            // Arrange
            const string Secreto = "Jx4Vm7Qp2Ld9Gs5fKtRhBzYwEF";
            (ClienteMcpBinario cliente, string destino) = await PrepararAsync(Secreto, $"VersionAddendum {new string('v', 160)}{Secreto}");

            // Act
            (bool isError, string info) = await cliente.LlamarAsync("ssh_info", new JsonObject { ["destino"] = destino, ["detalle"] = true });
            salida.WriteLine(info);

            // Assert
            _ = isError.Should().BeFalse(info);
            _ = info.Should().Contain("vvvvv", "el aviso del servidor sale");
            SinTrozo(info, Secreto, 4, "ssh_info");
        }

        // ssh_write_file con un contenido de más de 320 KiB (llega volcado a la bandeja, no como string) que lleva la marca: se
        // rechaza sin escribir nada, como el contenido corto.
        [Fact]
        public async Task Escritura_ContenidoVolcadoConLaMarca_SeRechaza()
        {
            // Arrange
            (ClienteMcpBinario cliente, string destino) = await PrepararAsync("VolcadoSecreto-1a2b");
            string ruta = $"{_directorio}/volcado.txt";
            string contenido = new string('x', 400 * 1024) + $"\nclave={Marca}\n";

            // Act
            (bool isError, string escritura) = await cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = destino, ["ruta"] = ruta, ["contenido"] = contenido });

            // Assert
            _ = isError.Should().BeTrue(escritura.Length > 500 ? escritura[..500] : escritura);
            _ = escritura.Should().Contain("lleva la marca");
            _ = File.Exists(ruta).Should().BeFalse("no se escribió nada");
        }
    }
}

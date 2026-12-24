using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Un texto enviado con ssh_input y secreto=true no sale en ninguna respuesta posterior de la misma sesión: tampoco en la de
    // otra orden que lo escribe con la traza de 'set -x' (en sus tres formas: tal cual, entre comillas simples con ' como '\'' y
    // como $'…' con lo no ASCII en octal), ni en ssh_output, ni en la vista previa de guardarSalida, ni al leer el archivo donde
    // el shell lo dejó escrito. Se tapa con una marca que no se confunde con el contenido, la respuesta que la lleva lo avisa y
    // la marca no se puede escribir en un archivo. Dura hasta ssh_disconnect (ssh_reset_shell no lo suelta); uno de menos de 4
    // bytes solo se tapa en la respuesta de su propia entrada.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class SecretoEnLaSesionTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        // La marca con que native_ssh tapa un secreto en las respuestas (contrato con el modelo).
        private const string Marca = "[native_ssh: secreto oculto]";

        private readonly SshdPropio _sshd = new(string.Empty);
        private GestorSesiones? _gestor;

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
                _sshd.Dispose();
            }
        }

        private HerramientasSsh Herramientas(Func<OpcionesNativeSsh, OpcionesNativeSsh>? ajustar = null)
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            if (ajustar is not null)
                opciones = ajustar(opciones);
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        // La forma de la traza de bash entre comillas simples: cada ' como '\''.
        private static string FormaComillas(string secreto) => secreto.Replace("'", "'\\''", StringComparison.Ordinal);

        // La forma $'…' de la traza (sin locale UTF-8): ' como \', \ como \\ y cada byte no ASCII en octal.
        private static string FormaAnsiC(string secreto)
        {
            StringBuilder forma = new();
            foreach (byte b in Encoding.UTF8.GetBytes(secreto))
                _ = b switch
                {
                    (byte)'\'' => forma.Append("\\'"),
                    (byte)'\\' => forma.Append("\\\\"),
                    >= 0x80 => forma.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0')),
                    _ => forma.Append((char)b)
                };
            return forma.ToString();
        }

        // Ni el secreto ni sus formas de la traza.
        private static void SinElSecreto(string texto, string secreto, string que)
        {
            _ = texto.Should().NotContain(secreto, que);
            _ = texto.Should().NotContain(FormaComillas(secreto), que);
            _ = texto.Should().NotContain(FormaAnsiC(secreto), que);
        }

        // El comando que lo lee en la variable PW del shell y la entrada que se lo envía con secreto=true.
        private async Task GuardarEnPwAsync(HerramientasSsh herramientas, string destino, string secreto)
        {
            ResultadoComando lectura = await herramientas.EjecutarAsync(destino, "read -r PW; echo \"leida:${#PW}\"", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, lectura.Id);
            ResultadoComando entrada = await herramientas.EnviarEntradaAsync(lectura.Id, secreto, esperarSegundos: 10, secreto: true).ComoComando();
            _ = entrada.Estado.Should().Be(EstadoPeticionEnum.Completado, entrada.Salida);
            _ = entrada.Salida.Should().Contain($"leida:{secreto.Length}", "el shell recibió el secreto entero");
        }

        // Otra orden, con la traza de set -x, lo escribe en la respuesta de su propio comando.
        [Theory]
        [InlineData("QZSX22b044923c4dea2066a", "C")]
        [InlineData("una clave con espacios", "C")]
        [InlineData("it's-una-clave", "C.UTF-8")]
        [InlineData("pa$$w\\0rd-clave", "C")]
        [InlineData("contraseña-ñandú", "C")]
        [InlineData("contraseña-ñandú", "C.UTF-8")]
        [InlineData("mix 'q' $x \\y ñ", "C")]
        [InlineData("mix 'q' $x \\y ñ", "C.UTF-8")]
        public async Task OtraOrdenConLaTraza_NiSuRespuestaNiSsh_outputDevuelvenElSecreto(string secreto, string locale)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarEnPwAsync(herramientas, destino, secreto);

            // Act
            ResultadoComando traza = ResultadoDosBloques.Decodificar(await FiltroPrueba.PorElFiltro(() => herramientas.EjecutarAsync(destino, $"( export LC_ALL={locale}; set -x; true \"$PW\"; x=\"$PW\"; true -p\"$PW\" ) 2>&1; echo fin", esperarSegundos: 10)));
            ResultadoComando leida = await herramientas.LeerSalidaAsync(traza.Id, 0).ComoComando();
            salida.WriteLine($"traza: {traza.Salida}| aviso: {traza.Aviso}");

            // Assert
            _ = traza.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = traza.Salida.Should().Contain("x=").And.EndWith("fin\n").And.Contain(Marca, "la traza salió, tapada");
            SinElSecreto(traza.Salida, secreto, "la respuesta de la otra orden");
            SinElSecreto(leida.Salida, secreto, "ssh_output de la otra orden");
            _ = leida.Salida.Should().Contain(Marca);
            _ = FiltroPrueba.Veces(traza.Aviso ?? string.Empty, FiltroPrueba.AvisoMarca).Should().Be(1, "la respuesta enseña la marca");
        }

        // La orden siguiente con guardarSalida. Ni la vista previa ni el archivo leído con ssh_read_file lo
        // devuelven.
        [Fact]
        public async Task GuardarSalida_NiLaVistaPreviaNiElArchivoLeidoDevuelvenElSecreto()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            const string secreto = "Guardado'Canario-ñ-7f3a";
            await GuardarEnPwAsync(herramientas, destino, secreto);

            // Act
            ResultadoComando guardado = await herramientas.EjecutarAsync(destino, "set -x; true \"$PW\"; set +x; echo fin", esperarSegundos: 10, guardarSalida: true).ComoComando();
            string archivo = guardado.Archivo ?? throw new InvalidOperationException($"Sin archivo: {guardado.Aviso}");
            string leido = await herramientas.LeerArchivoAsync(destino, archivo);
            salida.WriteLine($"vista: {guardado.Salida}| aviso: {guardado.Aviso}\nleído: {leido}");

            // Assert
            _ = guardado.Estado.Should().Be(EstadoPeticionEnum.Completado);
            SinElSecreto(guardado.Salida, secreto, "la vista previa");
            SinElSecreto(leido, secreto, "el archivo leído");
            _ = guardado.Salida.Should().Contain(Marca, "la vista previa se muestra, tapada");
            _ = leido.Should().Contain("true ").And.Contain(Marca);
        }

        // Un secreto partido entre dos páginas de ssh_output no sale en ninguna, ni juntándolas.
        [Fact]
        public async Task PartidoEntrePaginas_NoSaleNiJuntandoLasPaginas()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas(o => o with { MaxBytesPorRespuesta = 16 });
            string destino = _sshd.Sshd.Destino.Clave;
            const string secreto = "PartidoEnDosPaginas0123";
            await GuardarEnPwAsync(herramientas, destino, secreto);

            // Act
            ResultadoComando primera = await herramientas.EjecutarAsync(destino, "printf 'abcdefghijk%s\\nfin\\n' \"$PW\"", esperarSegundos: 10).ComoComando();
            StringBuilder juntas = new(primera.Salida);
            long siguiente = primera.SiguienteByte;
            bool hasMas = primera.HasMasSalida;
            for (int i = 0; hasMas && i < 64; i++)
            {
                ResultadoComando pagina = await herramientas.LeerSalidaAsync(primera.Id, siguiente).ComoComando();
                _ = juntas.Append(pagina.Salida);
                siguiente = pagina.SiguienteByte;
                hasMas = pagina.HasMasSalida;
            }

            salida.WriteLine($"juntas: {juntas}");

            // Assert
            _ = hasMas.Should().BeFalse();
            _ = juntas.ToString().Should().StartWith("abcdefghijk").And.EndWith("fin\n").And.Contain(Marca);
            SinElSecreto(juntas.ToString(), secreto, "las páginas juntas");
        }

        // ssh_reset_shell no suelta el secreto (puede seguir en el servidor tras el reinicio y volver en cualquier salida);
        // ssh_disconnect sí.
        [Fact]
        public async Task TrasElReset_SigueTapado_TrasDesconectar_YaNo()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            const string secreto = "ResetCanario4b2c9e";
            await GuardarEnPwAsync(herramientas, destino, secreto);
            // El comando no lleva el secreto: lo compone el servidor con dos trozos.
            string imprimir = $"printf 'visible-%s%s\\n' '{secreto[..9]}' '{secreto[9..]}'";

            // Act
            _ = herramientas.ReiniciarShell(destino);
            ResultadoComando trasReset = await herramientas.EjecutarAsync(destino, imprimir, esperarSegundos: 10).ComoComando();
            _ = await herramientas.DesconectarAsync(destino);
            ResultadoComando trasDesconectar = await herramientas.EjecutarAsync(destino, imprimir, esperarSegundos: 10).ComoComando();
            salida.WriteLine($"tras el reset: {trasReset.Salida}\ntras desconectar: {trasDesconectar.Salida}");

            // Assert
            _ = trasReset.Salida.Should().Be($"visible-{Marca}\n", "tras el reset se sigue buscando el secreto (no se tapa todo: la sesión no lo ha soltado)");
            _ = trasDesconectar.Salida.Should().Be($"visible-{secreto}\n", "ssh_disconnect suelta el secreto: la sesión nueva no lo conoce");
        }

        // Uno de menos de 4 bytes solo se tapa en la respuesta de su propia entrada (límite escrito): en otra orden sale tal cual.
        [Fact]
        public async Task SecretoDeMenosDeCuatroBytes_SoloSeTapaEnSuPropiaRespuesta()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            const string secreto = "q7Z";
            ResultadoComando eco = await herramientas.EjecutarAsync(destino, "stty echo; echo listo; read -r PW; stty -echo; echo fin", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, eco.Id, "listo");

            // Act
            ResultadoComando entrada = await herramientas.EnviarEntradaAsync(eco.Id, secreto, esperarSegundos: 10, secreto: true).ComoComando();
            ResultadoComando otra = await herramientas.EjecutarAsync(destino, "printf '%s%s\\n' 'q7' 'Z'", esperarSegundos: 10).ComoComando();
            salida.WriteLine($"entrada: {entrada.Salida}| otra: {otra.Salida}");

            // Assert
            _ = entrada.Salida.Should().NotContain(secreto).And.Contain(Marca);
            _ = otra.Salida.Should().Be(secreto + "\n");
        }

        // La salida de las herramientas no se tapa en el sitio: native_ssh la interpreta, y un secreto de 4 bytes aparece por
        // casualidad en el base64 con que ssh_replace_file_content lee el archivo ('aGVs' está en el de 'hello'). El reemplazo
        // sale bien y el archivo queda como se pidió.
        [Fact]
        public async Task SecretoQueApareceEnElBase64DeUnReemplazo_NoEstropeaElReemplazo()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarEnPwAsync(herramientas, destino, "aGVs");
            string ruta = $"{_sshd.Sshd.HomePruebas}/base64_{Guid.NewGuid():N}.txt";
            _ = await herramientas.EscribirArchivoAsync(destino, ruta, "hello hello\n");

            // Act
            ResultadoEscritura reemplazo = await herramientas.ReemplazarContenidoArchivoAsync(destino, ruta, "hello hello", "bye", allowMultiple: false);
            ResultadoComando contenido = await herramientas.EjecutarAsync(destino, $"cat '{ruta}'", esperarSegundos: 10).ComoComando();

            // Assert
            _ = reemplazo.Reemplazos.Should().Be(1);
            _ = contenido.Salida.Should().Be("bye\n");
        }

        // ssh_write_file y ssh_replace_file_content no escriben la marca: el archivo se quedaría sin el secreto real.
        [Fact]
        public async Task LaMarca_NoSeEscribeEnNingunArchivo()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            string ruta = $"{_sshd.Sshd.HomePruebas}/marca_{Guid.NewGuid():N}.txt";
            _ = await herramientas.EscribirArchivoAsync(destino, ruta, "clave=hola\n");

            // Act
            Task Nuevo() => herramientas.EscribirArchivoAsync(destino, ruta + ".nuevo", $"clave={Marca}\n");
            Task Sobrescrito() => herramientas.EscribirArchivoAsync(destino, ruta, $"clave={Marca}\n", overwrite: true);
            Task Reemplazo() => herramientas.ReemplazarContenidoArchivoAsync(destino, ruta, "hola", Marca);
            Task Buscado() => herramientas.ReemplazarContenidoArchivoAsync(destino, ruta, $"clave={Marca}", "clave=otra");
            Task Ediciones() => herramientas.ReemplazarContenidoArchivoAsync(destino, ruta, ediciones: [new EdicionTexto("hola", Marca)]);

            // Assert
            foreach ((string que, Func<Task> llamada) in new (string, Func<Task>)[] { ("nuevo", Nuevo), ("sobrescrito", Sobrescrito), ("reemplazo", Reemplazo), ("buscado", Buscado), ("ediciones", Ediciones) })
                _ = (await FluentActions.Awaiting(llamada).Should().ThrowAsync<NativeSshException>(que)).Which.Message.Should().Contain("lleva la marca").And.Contain(Marca);
            ResultadoComando contenido = await herramientas.EjecutarAsync(destino, $"cat '{ruta}'; test -e '{ruta}.nuevo' && echo existe || echo no-existe", esperarSegundos: 10).ComoComando();
            _ = contenido.Salida.Should().Be("clave=hola\nno-existe\n", "no se escribió nada");
        }

        // Por el binario, con el SDK delante: también las herramientas de canal (ssh_read_file y ssh_search sobre el archivo
        // de guardarSalida) tapan el secreto y lo avisan; ninguna respuesta lo lleva.
        // Por el binario: un error de herramienta cuyo mensaje lleva el secreto (aquí la ruta de ssh_set_cwd, que el error cita)
        // no lo lleva ni en la respuesta ni en el log. El SDK de MCP registra ese error (con nivel Error) con su excepción
        // entera: la que tapó FiltroTapado y, dentro, la original con el secreto. El log se tapa en su proveedor
        // (ProveedorLogsTapado), con los secretos de las sesiones abiertas. Las líneas de la traza interna ([DEBUG-INTERNAL])
        // no son del log: solo existen en el binario Debug, que las pruebas compilan con ella, y no tapan nada a propósito
        // (DepuracionInterna). Sin el interruptor de volcados.
        [Fact]
        public async Task Binario_ErrorDeHerramientaConElSecreto_NiLaRespuestaNiElLogLoLlevan()
        {
            // Arrange
            string destino = _sshd.Sshd.Destino.Clave;
            const string secreto = "LogCanario-7c2e-QZ";
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            (bool _, string lectura) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -r PW; echo leida", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo");
            (bool isErrorEntrada, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isErrorEntrada.Should().BeFalse(entrada);

            // Act
            (bool isErrorCwd, string cwd) = await cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = destino, ["ruta"] = "/no_existe_" + secreto });
            string respuestas = cliente.Salida;
            string errores = await cliente.TerminarAsync();
            string log = string.Join('\n', errores.Split('\n').Where(l => !l.StartsWith("[DEBUG-INTERNAL]", StringComparison.Ordinal)));
            salida.WriteLine($"ssh_set_cwd: {cwd}\nlíneas del log con la marca: {log.Split('\n').Count(l => l.Contains(Marca, StringComparison.Ordinal))}");

            // Assert
            _ = isErrorCwd.Should().BeTrue(cwd);
            SinElSecreto(cwd, secreto, "la respuesta de ssh_set_cwd");
            SinElSecreto(respuestas, secreto, "los mensajes");
            SinElSecreto(log, secreto, "el log");
            _ = log.Should().Contain(Marca, "el SDK registra el error, ya tapado");
        }

        [Fact]
        public async Task Binario_NingunaRespuestaPosteriorLlevaElSecreto()
        {
            // Arrange
            string destino = _sshd.Sshd.Destino.Clave;
            const string secreto = "BinarioCanario'ñ-91ad";
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            (bool _, string lectura) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -r PW; echo leida", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo");
            (bool isErrorEntrada, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isErrorEntrada.Should().BeFalse(entrada);

            // Act
            (bool _, string guardado) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "set -x; true \"$PW\"; set +x; echo fin", ["esperarSegundos"] = 10, ["guardarSalida"] = true });
            string archivo = JsonNode.Parse(guardado.Split('\n')[0])!["archivo"]!.GetValue<string>();
            (bool isErrorLeido, string leido) = await cliente.LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = destino, ["ruta"] = archivo });
            (bool isErrorBuscado, string buscado) = await cliente.LlamarAsync("ssh_search", new JsonObject { ["destino"] = destino, ["patron"] = "true", ["ruta"] = archivo });
            string respuestas = cliente.Salida;
            _ = await cliente.TerminarAsync();
            salida.WriteLine($"leído: {leido}\nbuscado: {buscado}");

            // Assert
            _ = isErrorLeido.Should().BeFalse(leido);
            _ = isErrorBuscado.Should().BeFalse(buscado);
            // Las respuestas ya decodificadas (en el JSON del mensaje, lo no ASCII va escapado) y el mensaje tal cual.
            foreach ((string que, string texto) in new[] { ("ssh_input", entrada), ("ssh_exec con guardarSalida", guardado), ("ssh_read_file", leido), ("ssh_search", buscado), ("los mensajes", respuestas) })
                SinElSecreto(texto, secreto, que);
            _ = leido.Should().Contain(Marca);
            _ = buscado.Should().Contain(Marca);
            // Con la marca, el aviso una vez; sin ella, ninguno.
            foreach ((string que, string texto) in new[] { ("ssh_input", entrada), ("ssh_exec con guardarSalida", guardado), ("ssh_read_file", leido), ("ssh_search", buscado) })
                _ = FiltroPrueba.Veces(texto, FiltroPrueba.AvisoMarca).Should().Be(texto.Replace(FiltroPrueba.AvisoMarca, string.Empty, StringComparison.Ordinal).Contains(Marca, StringComparison.Ordinal) ? 1 : 0, que);
            _ = FiltroPrueba.Veces(leido, FiltroPrueba.AvisoMarca).Should().Be(1);
            _ = FiltroPrueba.Veces(buscado, FiltroPrueba.AvisoMarca).Should().Be(1);
        }
    }
}

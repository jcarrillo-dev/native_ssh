using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Nada del texto de un comando ni del contenido de una escritura viaja en los argumentos ni en el entorno de un proceso,
    // ni siquiera de uno que dura un instante: cualquier usuario del servidor los lee en /proc/<pid>/cmdline y (los suyos)
    // en environ. Un muestreo de /proc se pierde los procesos cortos; aquí cada programa que el shell lance por su nombre
    // pasa por un envoltorio que anota sus argumentos y su entorno antes de ejecutar el de verdad (además, printf deja de
    // ser una orden interna, como podría dejarlo un comando anterior, y su texto pasaría a un programa), y lo que el
    // protocolo lanza por las rutas medidas de env y bash (E, V, T, G, el lanzador y su cargador), por los grabadores de
    // ProgramasPrueba, que anotan igual (antes no se veía: un mutante que pasaba 64 caracteres de los datos al argv del bash
    // del cargador sobrevivía a toda la suite). Tampoco sus huellas (el sha256 y el cksum con que el servidor comprueba lo
    // recibido): quien las lee sabe si el archivo tiene un contenido que sospecha, y una huella en el argv de un programa que
    // el script lanza por su nombre no la veía nadie (el registro la anotaba y el oráculo solo buscaba el texto y su base64).
    // Por cada herramienta que lleva contenido: ssh_exec, ssh_write_file (pequeño, volcado por el shell), ssh_replace_file_content
    // y ssh_upload_file; y de lo que va por canales exec (la orden entera es el argv del shell que lanza sshd), sus órdenes.
    // Con el sshd local (bash real).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed partial class ContenidoFueraDeArgvTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        // Los programas que envuelve: los que el protocolo o las escrituras podrían lanzar por su nombre.
        private static readonly string[] Programas = ["printf", "base64", "bash", "env", "cat", "tr", "stty", "sh", "kill", "head", "sed", "mkdir", "mv", "rm", "chmod", "stat", "sha256sum", "cksum", "flock", "sleep", "dd", "cp", "ln", "mktemp", "readlink", "realpath", "dirname", "id", "touch", "true"];

        private static readonly string[] Carpetas = ["/usr/bin/", "/bin/"];

        private SshdPropio? _sshd;
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_argv_{Guid.NewGuid():N}")).FullName;
        private GestorSesiones? _gestor;
        private FabricaVigilada? _fabrica;
        private OpcionesNativeSsh? _opciones;

        // Los procesos limpios de las herramientas (el lanzador, con 'env -i') usan el PATH del login, no el del shell: la
        // prueba les pone el mismo PATH que al shell, con los envoltorios (ProgramasPrueba.PathProcesos). Sudo, el del
        // directorio de stubs de la prueba (nunca el del sistema): un envoltorio más, que anota y ejecuta lo pedido como el
        // mismo usuario.
        private readonly string _programas = ArnesProgramas.NuevoDirectorio();
        private ProgramasPrueba? _programasPrueba;
        private string? _medido;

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
                Directory.Delete(_programas, recursive: true);
                if (_medido is not null)
                    Directory.Delete(_medido, recursive: true);
            }
        }

        // configuracion: líneas de más del sshd de la prueba (p. ej. "MaxSessions 1"). Los temporales de subida (de
        // ssh_upload_file y de las escrituras volcadas) y la bandeja, en el directorio de la prueba: si una falla, lo subido
        // se conserva para reanudar, y en el directorio de subidas de la cuenta se quedaría allí.
        private HerramientasSsh Herramientas(string configuracion = "", int? trozo = null)
        {
            _sshd = new SshdPropio(configuracion);
            _programasPrueba = ArnesProgramas.Para(_programas);
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { ProgramasPrueba = _programasPrueba, RutaBandeja = Path.Combine(_directorio, "bandeja"), PrefijoParciales = Path.Combine(_directorio, "parciales", "ns") };
            if (trozo is { } bytesTrozo)
                opciones = opciones with { TamanoTrozoTransferencia = bytesTrozo, CanalesTransferencia = 2 };
            _opciones = opciones;
            _fabrica = new FabricaVigilada(_sshd.Sshd.Fabrica(opciones));
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones) { TimeoutForzado = TimeSpan.FromSeconds(20) };
        }

        private string Registro => Path.Combine(_directorio, "lanzados.log");

        // Un envoltorio por programa: anota el nombre, los argumentos y el entorno, y ejecuta el del sistema con lo mismo.
        private string CrearEnvoltorios()
        {
            string carpeta = Directory.CreateDirectory(Path.Combine(_directorio, "envoltorios")).FullName;
            foreach (string programa in Programas)
            {
                string real = Carpetas.Select(d => d + programa).FirstOrDefault(File.Exists) ?? throw new InvalidOperationException($"no hay {programa} en /usr/bin ni en /bin");
                string ruta = Path.Combine(carpeta, programa);
                File.WriteAllText(ruta, $$"""
                    #!/bin/bash
                    { builtin printf 'ARGV %s' '{{programa}}'; builtin printf ' %q' "$@"; builtin printf '\n'; while IFS= read -r -d '' v; do builtin printf 'ENV %q\n' "$v"; done </proc/$$/environ; } >>'{{Registro}}'
                    exec '{{real}}' "$@"

                    """.Replace("\r\n", "\n", StringComparison.Ordinal));
                ArchivoEjecutable.Reinstalar(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            // Los grabadores de las rutas medidas, con el nombre con que salen en el registro.
            // En una ruta corta: van en cada línea del protocolo y, con una larga, la de la red no cabría (LineaMasLarga). Bajo
            // la raíz de los stubs de las pruebas, que se borra al salir el proceso aunque la prueba no llegue a su limpieza
            // (antes, sueltos en el temporal del sistema): con ella la línea más larga mide unos 3800 bytes de 4095.
            string medido = ArnesProgramas.NuevoDirectorioGrabador("g");
            _medido = medido;
            foreach ((string nombre, string real) in new[] { ("env-medido", "/usr/bin/env"), ("bash-medido", "/usr/bin/bash") })
            {
                string ruta = Path.Combine(medido, nombre[..nombre.IndexOf('-', StringComparison.Ordinal)]);
                File.WriteAllText(ruta, $$"""
                    #!/bin/bash
                    { builtin printf 'ARGV %s' '{{nombre}}'; builtin printf ' %q' "$@"; builtin printf '\n'; while IFS= read -r -d '' v; do builtin printf 'ENV %q\n' "$v"; done </proc/$$/environ; } >>'{{Registro}}'
                    exec '{{real}}' "$@"

                    """.Replace("\r\n", "\n", StringComparison.Ordinal));
                ArchivoEjecutable.Reinstalar(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            _programasPrueba!.GrabadorEnv = Path.Combine(medido, "env");
            _programasPrueba.GrabadorBash = Path.Combine(medido, "bash");
            ArnesProgramas.Sustituir(_programas, "sudo", $$"""
                #!/bin/bash
                { builtin printf 'ARGV %s' sudo; builtin printf ' %q' "$@"; builtin printf '\n'; while IFS= read -r -d '' v; do builtin printf 'ENV %q\n' "$v"; done </proc/$$/environ; } >>'{{Registro}}'
                [[ $1 == -- ]] && shift
                exec "$@"

                """.Replace("\r\n", "\n", StringComparison.Ordinal));
            return carpeta;
        }

        // El PATH del shell con los envoltorios delante, y el mismo para los procesos limpios de las herramientas.
        private async Task<ResultadoComando> PrepararAsync(HerramientasSsh h, string destino, string envoltorios)
        {
            ResultadoComando preparar = await h.EjecutarAsync(destino, $"enable -n printf; export PATH='{envoltorios}':\"$PATH\"; hash -r; builtin echo \"$PATH\"", 20, 20).ComoComando();
            _programasPrueba!.PathProcesos = preparar.Salida.TrimEnd('\n');
            return preparar;
        }

        [GeneratedRegex("[A-Za-z0-9+/=]{16,}")]
        private static partial Regex Base64Largo();

        // Si el registro lleva 'secreto' en claro o dentro de un trozo en base64 (de cualquier alineación).
        private static bool IsEnElRegistro(string registro, string secreto)
        {
            if (registro.Contains(secreto, StringComparison.Ordinal))
                return true;

            byte[] buscado = Encoding.UTF8.GetBytes(secreto);
            foreach (Match trozo in Base64Largo().Matches(registro))
                for (int inicio = 0; inicio < 4; inicio++)
                {
                    string texto = trozo.Value[inicio..].TrimEnd('=');
                    texto = texto[..(texto.Length / 4 * 4)];
                    try
                    {
                        if (Convert.FromBase64String(texto).AsSpan().IndexOf(buscado) >= 0)
                            return true;
                    }
                    catch (FormatException)
                    {
                        // Flujo normal: un trozo que no es base64 en esa alineación.
                    }
                }

            return false;
        }

        [GeneratedRegex("[0-9]+")]
        private static partial Regex Numero();

        // Lo que se ve en 'texto' (el registro de los envoltorios, o las órdenes de los canales exec) de lo que no puede ir en
        // los argumentos ni en el entorno de un proceso: cada secreto (en claro o en base64) y, de cada contenido, su sha256 y
        // su cksum (el número entero, no un trozo de otro más largo).
        private static List<string> Vistos(string texto, string[] secretos, params byte[][] contenidos)
        {
            List<string> vistos = [];
            foreach (string secreto in secretos)
                if (IsEnElRegistro(texto, secreto))
                    vistos.Add($"texto {secreto[..12]}…");
            HashSet<string> numeros = [.. Numero().Matches(texto).Select(m => m.Value)];
            for (int i = 0; i < contenidos.Length; i++)
            {
                string sha256 = Convert.ToHexStringLower(SHA256.HashData(contenidos[i]));
                if (texto.Contains(sha256, StringComparison.OrdinalIgnoreCase))
                    vistos.Add($"sha256 del contenido {i} ({sha256})");
                string cksum = CksumPosix.Calcular(contenidos[i]).ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (numeros.Contains(cksum))
                    vistos.Add($"cksum del contenido {i} ({cksum})");
            }

            return vistos;
        }

        // 'contenido' entero y cada trozo de 'trozo' bytes (las transferencias tienen una huella por trozo).
        private static byte[][] ConSusTrozos(byte[] contenido, int trozo)
        {
            List<byte[]> partes = [contenido];
            for (int desde = 0; desde < contenido.Length; desde += trozo)
                partes.Add(contenido[desde..Math.Min(contenido.Length, desde + trozo)]);
            return [.. partes];
        }

        // Las órdenes de los canales exec de la llamada, tal cual y con su script decodificado: sshd las lanza con el shell
        // de la cuenta ('-c <orden>'), así que la orden entera es el argv de un proceso.
        private string OrdenesExec() => string.Join('\n', _fabrica!.Exec.Select(e => e.Comando + "\n" + ScriptExec.Decodificar(e.Comando)));

        private async Task<string> LeerRegistroAsync() => File.Exists(Registro) ? await File.ReadAllTextAsync(Registro) : string.Empty;

        private static string Argv(string registro) => string.Join('\n', registro.Split('\n').Where(l => l.StartsWith("ARGV", StringComparison.Ordinal)).Select(l => l.Length > 300 ? l[..300] + "…" : l));

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ComandoYEscritura_SuTextoNoVaEnLosArgumentosNiEnElEntornoDeNingunProceso(bool isSudo)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd!.Sshd.Destino.Clave;
            string envoltorios = CrearEnvoltorios();
            string secretoComando = $"SECRETO_CMD_{Guid.NewGuid():N}";
            string secretoArchivo = $"SECRETO_ARCHIVO_{Guid.NewGuid():N}";
            string archivo = Path.Combine(_directorio, "escrito.txt");
            ResultadoComando preparar = await PrepararAsync(h, destino, envoltorios);
            ResultadoComando guardia = await h.EjecutarAsync(destino, "printf 'GUARDIA_%s\\n' visible", 20, 20).ComoComando();

            // Act
            ResultadoComando comando = await h.EjecutarAsync(destino, $": {secretoComando}", 20, 20).ComoComando();
            ResultadoEscritura? escrita = null;
            Exception? errorEscritura = await Record.ExceptionAsync(async () => escrita = await h.EscribirArchivoAsync(destino, archivo, $"{secretoArchivo}\n", sudo: isSudo));

            // Assert
            string registro = File.Exists(Registro) ? await File.ReadAllTextAsync(Registro) : string.Empty;
            salida.WriteLine($"preparar: {preparar.Estado} {preparar.Aviso}\nguardia: {guardia.Estado} [{guardia.Salida}]\ncomando: {comando.Estado} {comando.Aviso}\nescritura: {escrita?.Mensaje ?? errorEscritura?.Message}\nregistro ({registro.Length} caracteres):\n{string.Join('\n', registro.Split('\n').Where(l => l.StartsWith("ARGV", StringComparison.Ordinal)).Select(l => l.Length > 300 ? l[..300] + "…" : l))}");
            _ = registro.Should().Contain("ARGV printf GUARDIA_%s", "el envoltorio anota un programa lanzado por su nombre (si no, la prueba no vería nada)");
            _ = errorEscritura.Should().BeNull("la escritura se hizo: si fallara, el registro no diría nada de su contenido");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be($"{secretoArchivo}\n");
            _ = registro.Should().Contain("ARGV base64 -d", "los procesos de la escritura pasan por los envoltorios (si no, la prueba no vería nada de ella)");
            _ = registro.Should().Contain("ARGV env-medido -i", "lo lanzado por la ruta medida de env pasa por su grabador");
            _ = registro.Should().Contain(" ns\n", "el cargador de la escritura (el bash de la ruta medida) pasa por su grabador");
            if (isSudo)
                _ = registro.Should().Contain("ARGV sudo --", "la escritura con sudo=true pasó por el sudo de la prueba");
            _ = IsEnElRegistro(registro, secretoComando).Should().BeFalse("el texto del comando NUNCA va en los argumentos ni en el entorno de un proceso");
            _ = registro.Should().MatchRegex("ARGV (sha256sum|cksum) ''\\n", "el script verificó el contenido con un programa lanzado por su nombre");
            _ = Vistos(registro, [secretoArchivo], Encoding.UTF8.GetBytes($"{secretoArchivo}\n")).Should().BeEmpty("ni el contenido de una escritura ni sus huellas van NUNCA en los argumentos ni en el entorno de un proceso");
        }

        // ssh_replace_file_content: la lectura previa (el archivo viaja en base64 hacia native_ssh) y la escritura, que lleva la
        // huella de lo leído (para no escribir si cambió) y la del contenido nuevo. Ninguno de los dos contenidos ni ninguna de
        // sus huellas pasa por los argumentos ni por el entorno de un proceso.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Reemplazo_NiLoLeidoNiLoEscritoNiSusHuellasVanEnLosArgumentosNiEnElEntorno(bool isSudo)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd!.Sshd.Destino.Clave;
            string envoltorios = CrearEnvoltorios();
            string secretoViejo = $"SECRETO_VIEJO_{Guid.NewGuid():N}";
            string secretoNuevo = $"SECRETO_NUEVO_{Guid.NewGuid():N}";
            string archivo = Path.Combine(_directorio, "reemplazado.txt");
            string leido = $"clave={secretoViejo}\notra=1\n";
            string escrito = $"clave={secretoNuevo}\notra=1\n";
            await File.WriteAllTextAsync(archivo, leido);
            ResultadoComando preparar = await PrepararAsync(h, destino, envoltorios);
            ResultadoComando guardia = await h.EjecutarAsync(destino, "printf 'GUARDIA_%s\\n' visible", 20, 20).ComoComando();

            // Act
            ResultadoEscritura? reemplazada = null;
            Exception? error = await Record.ExceptionAsync(async () => reemplazada = await h.ReemplazarContenidoArchivoAsync(destino, archivo, secretoViejo, secretoNuevo, sudo: isSudo));

            // Assert
            string registro = await LeerRegistroAsync();
            salida.WriteLine($"preparar: {preparar.Estado} {preparar.Aviso}\nguardia: {guardia.Estado} [{guardia.Salida}]\nreemplazo: {reemplazada?.Mensaje ?? error?.Message}\nregistro ({registro.Length} caracteres):\n{Argv(registro)}");
            _ = registro.Should().Contain("ARGV printf GUARDIA_%s", "el envoltorio anota un programa lanzado por su nombre (si no, la prueba no vería nada)");
            _ = error.Should().BeNull("el reemplazo se hizo: si fallara, el registro no diría nada de su contenido");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be(escrito);
            _ = registro.Split("ARGV base64").Length.Should().BeGreaterThan(2, "la lectura previa (codifica el archivo) y la escritura (decodifica el contenido nuevo) pasan por los envoltorios");
            _ = registro.Should().Contain("ARGV base64 -d", "la escritura pasa por los envoltorios");
            _ = registro.Should().MatchRegex("ARGV (sha256sum|cksum) ''\\n", "el script comprobó lo leído y lo escrito con un programa lanzado por su nombre");
            _ = registro.Should().Contain("ARGV env-medido -i", "lo lanzado por la ruta medida de env pasa por su grabador");
            if (isSudo)
                _ = registro.Split("ARGV sudo --").Length.Should().BeGreaterThan(2, "la lectura y la escritura con sudo=true pasaron por el sudo de la prueba");
            _ = Vistos(registro, [secretoViejo, secretoNuevo], Encoding.UTF8.GetBytes(leido), Encoding.UTF8.GetBytes(escrito)).Should().BeEmpty("ni lo leído, ni lo escrito, ni sus huellas van NUNCA en los argumentos ni en el entorno de un proceso");
        }

        // ssh_upload_file por canales exec (el sshd de la prueba no tiene sftp): la preparación y los trozos (dd) van por
        // canales exec, cuya orden es el argv del shell que lanza sshd, y la colocación (verificación del temporal, copia y
        // renombrado) por el shell, con la huella del archivo entero entre sus argumentos de protocolo. Ni el contenido ni la
        // huella del archivo o de un trozo pasan por los argumentos ni por el entorno de un proceso.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Subida_NiElContenidoNiSusHuellasVanEnLosArgumentosNiEnElEntorno(bool isSudo)
        {
            // Arrange
            const int Trozo = 256 * 1024;
            HerramientasSsh h = Herramientas(trozo: Trozo);
            string destino = _sshd!.Sshd.Destino.Clave;
            string envoltorios = CrearEnvoltorios();
            string secreto = $"SECRETO_SUBIDO_{Guid.NewGuid():N}";
            byte[] contenido = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(secreto + "\n", (600 * 1024 / (secreto.Length + 1)) + 1)));
            BandejaLocal.Crear(_opciones!.RutaBandeja, Path.GetTempPath(), Environment.UserName).Asegurar();
            await File.WriteAllBytesAsync(Path.Combine(_opciones.RutaBandeja!, BandejaLocal.NombreEnvio, "subido.txt"), contenido);
            string archivo = Path.Combine(_directorio, "subido.txt");
            ResultadoComando preparar = await PrepararAsync(h, destino, envoltorios);
            ResultadoComando guardia = await h.EjecutarAsync(destino, "printf 'GUARDIA_%s\\n' visible", 20, 20).ComoComando();

            // Act
            ResultadoComando subida = await h.SubirArchivoAsync(destino, "subido.txt", archivo, sudo: isSudo, esperarSegundos: 60).ComoComando();

            // Assert
            string registro = await LeerRegistroAsync();
            string ordenes = OrdenesExec();
            salida.WriteLine($"preparar: {preparar.Estado} {preparar.Aviso}\nguardia: {guardia.Estado} [{guardia.Salida}]\nsubida: {subida.Estado} {subida.Salida}\ncanales exec: {_fabrica!.Exec.Count} ({ordenes.Length} caracteres)\nregistro ({registro.Length} caracteres):\n{Argv(registro)}");
            _ = registro.Should().Contain("ARGV printf GUARDIA_%s", "el envoltorio anota un programa lanzado por su nombre (si no, la prueba no vería nada)");
            _ = subida.Estado.Should().Be(EstadoPeticionEnum.Completado, subida.Salida);
            _ = (await File.ReadAllBytesAsync(archivo)).Should().Equal(contenido);
            _ = subida.Salida.Should().Contain("Vía exec", "la subida fue por canales exec");
            _ = _fabrica.Exec.Count(e => e.IsConEntrada).Should().BeGreaterThanOrEqualTo(3, "cada trozo fue por un canal exec con sus datos por la entrada");
            _ = ordenes.Should().Contain("subidas", "las órdenes de los canales exec que se miran son las de la preparación y los trozos");
            _ = registro.Should().MatchRegex("ARGV (sha256sum|cksum) ''\\n", "la colocación verificó el temporal con un programa lanzado por su nombre");
            _ = registro.Should().Contain("ARGV cat -- ", "la colocación copió el temporal subido con un programa lanzado por su nombre");
            _ = registro.Should().Contain("ARGV env-medido -i", "lo lanzado por la ruta medida de env pasa por su grabador");
            if (isSudo)
                _ = registro.Should().Contain("ARGV sudo --", "la colocación con sudo=true pasó por el sudo de la prueba");
            byte[][] huellas = ConSusTrozos(contenido, Trozo);
            _ = Vistos(registro, [secreto], huellas).Should().BeEmpty("ni el contenido de una subida ni sus huellas van NUNCA en los argumentos ni en el entorno de un proceso");
            _ = Vistos(ordenes, [secreto], huellas).Should().BeEmpty("ni el contenido de una subida ni sus huellas van NUNCA en la orden de un canal exec");
        }

        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        // El camino real de las escrituras grandes cuando el servidor no admite otro canal (MaxSessions 1): el contenido volcado
        // se sube por el shell en trozos (HerramientasSsh.SubirPorElShellAsync), cada uno con el envoltorio y sus datos. Ningún
        // trozo va en los argumentos ni en el entorno de un proceso: con printf desactivado y los envoltorios en el PATH, el
        // registro no lleva el contenido ni en claro ni en base64.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_SuContenidoNoVaEnLosArgumentosNiEnElEntorno()
        {
            // Arrange
            HerramientasSsh h = Herramientas("MaxSessions 1");
            string destino = _sshd!.Sshd.Destino.Clave;
            string envoltorios = CrearEnvoltorios();
            string secreto = $"SECRETO_VOLCADO_{Guid.NewGuid():N}";
            string contenido = string.Concat(Enumerable.Repeat(secreto + "\n", (1200 * 1024 / (secreto.Length + 1)) + 1));
            string archivo = Path.Combine(_directorio, "volcado.txt");
            OpcionesNativeSsh opciones = _opciones!;
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName), 1024);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"x\",\"ruta\":\"y\",\"contenido\":{JsonSerializer.Serialize(contenido)}}}}}}}");
            int longitud = mensaje.Length;
            ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(9), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(9));
            ResultadoComando preparar = await PrepararAsync(h, destino, envoltorios);
            ResultadoComando guardia = await h.EjecutarAsync(destino, "printf 'GUARDIA_%s\\n' visible", 20, 20).ComoComando();

            // Act
            ResultadoEscritura escrita = await h.EscribirArchivoAsync(destino, archivo, volcado.Marca, contexto: contexto);

            // Assert
            string registro = File.Exists(Registro) ? await File.ReadAllTextAsync(Registro) : string.Empty;
            salida.WriteLine($"preparar: {preparar.Estado} {preparar.Aviso}\nguardia: {guardia.Estado}\nescritura: {escrita.Mensaje}\nregistro: {registro.Length} caracteres");
            _ = registro.Should().Contain("ARGV printf GUARDIA_%s", "el envoltorio anota un programa lanzado por su nombre");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be(contenido, "la escritura volcada por el shell funcionó");
            _ = registro.Split("ARGV base64 -d").Length.Should().BeGreaterThan(2, "la subida fue por el shell, en trozos (cada uno, un 'base64 -d' del script)");
            _ = registro.Should().MatchRegex("ARGV (sha256sum|cksum) ''\\n", "la colocación verificó el temporal con un programa lanzado por su nombre");
            _ = Vistos(registro, [secreto], ConSusTrozos(Encoding.UTF8.GetBytes(contenido), opciones.TamanoTrozoTransferencia)).Should().BeEmpty("ni el contenido de una escritura ni sus huellas van NUNCA en los argumentos ni en el entorno de un proceso");
            _ = Vistos(OrdenesExec(), [secreto], ConSusTrozos(Encoding.UTF8.GetBytes(contenido), opciones.TamanoTrozoTransferencia)).Should().BeEmpty("ni en la orden de un canal exec");
            contenidos.Soltar(volcado);
        }
    }
}

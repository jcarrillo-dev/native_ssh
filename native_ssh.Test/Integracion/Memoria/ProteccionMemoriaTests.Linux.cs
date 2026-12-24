using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Sistema;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Memoria
{
    // En Linux, al arrancar el binario se marca como no volcable (PR_SET_DUMPABLE = 0): otro proceso del mismo usuario no
    // puede abrir /proc/<pid>/mem ni /proc/<pid>/environ (ni /maps ni /fd), los ficheros de /proc/<pid> pasan a ser de root
    // (o del overflowuid dentro de un espacio de nombres sin el uid 0 del anfitrión), y el propio binario sigue pudiendo
    // resolver nombres en su hijo interno y leer /proc/version. Con el interruptor de pruebas en "1", el escáner de memoria
    // puede inspeccionar el proceso.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ProteccionMemoriaTests
    {
        private const string VariablePermitirVolcados = ProteccionMemoria.VariablePermitirVolcadosPrueba;

        // Lo que el servidor escribe en su salida de errores al arrancar con el interruptor en "1", literal.
        private const string AvisoInterruptor = "NATIVE_SSH_PRUEBAS_PERMITIR_VOLCADOS=1 (el interruptor de las pruebas): native_ssh no se marca como no volcable, y otros procesos de este usuario pueden leer su memoria y su entorno, donde están las credenciales. Quítala si no estás pasando las pruebas.";

        // Un envoltorio que instala un filtro seccomp que rechaza con EPERM solo prctl(PR_SET_DUMPABLE, …) (como un sandbox que
        // no deja tocar ese atributo) y ejecuta el binario en el mismo proceso (execv): python3 con ctypes, en x86-64 y aarch64.
        private const string FiltroSinDumpable = """
            import ctypes, os, platform, struct, sys
            libc = ctypes.CDLL(None, use_errno=True)
            arquitectura, prctl = {'x86_64': (0xC000003E, 157), 'aarch64': (0xC00000B7, 167)}[platform.machine()]
            i = lambda codigo, si, no, k: struct.pack('HBBI', codigo, si, no, k)
            programa = b''.join([i(0x20, 0, 0, 4), i(0x15, 0, 5, arquitectura), i(0x20, 0, 0, 0), i(0x15, 0, 3, prctl), i(0x20, 0, 0, 16), i(0x15, 0, 1, 4), i(0x06, 0, 0, 0x00050001), i(0x06, 0, 0, 0x7FFF0000)])
            bufer = ctypes.create_string_buffer(programa)
            class Filtro(ctypes.Structure):
                _fields_ = [('n', ctypes.c_ushort), ('f', ctypes.c_void_p)]
            filtro = Filtro(len(programa) // 8, ctypes.cast(bufer, ctypes.c_void_p))
            u = ctypes.c_ulong
            if libc.prctl(38, u(1), u(0), u(0), u(0)) != 0 or libc.prctl(22, u(2), ctypes.byref(filtro), u(0), u(0)) != 0:
                sys.exit(f'no se pudo instalar el filtro: errno {ctypes.get_errno()}')
            os.execv(sys.argv[1], sys.argv[1:])
            """;

        // En el anfitrión, el dueño de /proc/<pid>/* de un proceso no volcable es 0 (root). En un espacio de nombres de usuario
        // donde el uid 0 del anfitrión no está mapeado en /proc/self/uid_map, el núcleo muestra /proc/sys/kernel/overflowuid.
        private static uint UidRootEsperado()
        {
            foreach (string linea in File.ReadAllLines("/proc/self/uid_map"))
            {
                string[] partes = linea.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (partes.Length == 3
                    && uint.TryParse(partes[0], NumberStyles.None, CultureInfo.InvariantCulture, out uint dentro)
                    && uint.TryParse(partes[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint fuera)
                    && ulong.TryParse(partes[2], NumberStyles.None, CultureInfo.InvariantCulture, out ulong longitud)
                    && fuera == 0 && longitud > 0)
                    return dentro;
            }

            return (uint)SudoSimulado.LeerDesbordamiento("/proc/sys/kernel/overflowuid");
        }

        [Fact]
        public async Task Binario_SinInterruptor_BloqueaMemYEnvironYDejaProcDeRoot()
        {
            // Arrange
            string canario = $"CANARIO_ENVIRON_BLOQUEADO_{Guid.NewGuid():N}";
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_PASSWORD"] = canario
            });
            int pid = cliente.Pid;
            uint rootEsperado = UidRootEsperado();
            uint usuarioActual = InteropLinux.UsuarioEfectivo();

            // Act
            Action abrirMem = () => { using FileStream _ = File.OpenRead($"/proc/{pid}/mem"); };
            Action leerEnviron = () => _ = File.ReadAllBytes($"/proc/{pid}/environ");
            Action leerMaps = () => _ = File.ReadAllText($"/proc/{pid}/maps");
            Action listarFd = () => _ = Directory.GetFileSystemEntries($"/proc/{pid}/fd");
            bool isDirectorioExiste = Directory.Exists($"/proc/{pid}");
            string stat = File.ReadAllText($"/proc/{pid}/stat");

            // Assert
            _ = abrirMem.Should().Throw<UnauthorizedAccessException>("otro proceso del mismo usuario no debe poder abrir /proc/<pid>/mem");
            _ = leerEnviron.Should().Throw<UnauthorizedAccessException>("otro proceso del mismo usuario no debe poder leer /proc/<pid>/environ");
            _ = leerMaps.Should().Throw<UnauthorizedAccessException>("otro proceso del mismo usuario no debe poder leer /proc/<pid>/maps");
            _ = listarFd.Should().Throw<UnauthorizedAccessException>("otro proceso del mismo usuario no debe poder listar /proc/<pid>/fd");
            foreach (string ruta in (string[])[$"/proc/{pid}/mem", $"/proc/{pid}/environ", $"/proc/{pid}/maps", $"/proc/{pid}/fd", $"/proc/{pid}/status"])
            {
                bool isLeido = InteropLinux.TryLeerEstadoRuta(ruta, out InteropLinux.Estado estado, out int error, isSeguirEnlace: false);
                _ = isLeido.Should().BeTrue($"statx debe poder inspeccionar {ruta} (errno={error})");
                _ = estado.Dueno.Should().Be(rootEsperado, $"{ruta} debe pertenecer a root (o overflowuid en un espacio de nombres sin uid 0)");
                if (usuarioActual != 0)
                    _ = estado.Dueno.Should().NotBe(usuarioActual, $"{ruta} ya no debe pertenecer al usuario del proceso");
            }

            _ = isDirectorioExiste.Should().BeTrue();
            _ = stat.Should().StartWith(pid.ToString(CultureInfo.InvariantCulture) + " ");
        }

        [Theory]
        [InlineData("")]
        [InlineData("0")]
        [InlineData("true")]
        [InlineData("yes")]
        public async Task Binario_ConInterruptorDistintoDeUno_SigueBloqueado(string valor)
        {
            // Arrange
            string canario = $"CANARIO_ENVIRON_NOVALIDO_{Guid.NewGuid():N}";
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_PASSWORD"] = canario,
                [VariablePermitirVolcados] = valor
            });
            int pid = cliente.Pid;

            // Act
            Action abrirMem = () => { using FileStream _ = File.OpenRead($"/proc/{pid}/mem"); };
            Action leerEnviron = () => _ = File.ReadAllBytes($"/proc/{pid}/environ");

            // Assert
            _ = abrirMem.Should().Throw<UnauthorizedAccessException>("solo el valor exacto '1' desactiva el bloqueo para las pruebas");
            _ = leerEnviron.Should().Throw<UnauthorizedAccessException>("solo el valor exacto '1' desactiva el bloqueo para las pruebas");
        }

        [Fact]
        public async Task Binario_ConInterruptorEnUno_PermiteEscanerDeMemoriaYEnviron()
        {
            // Arrange
            string canario = $"CANARIO_ENVIRON_PERMITIDO_{Guid.NewGuid():N}";
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_PASSWORD"] = canario,
                [VariablePermitirVolcados] = "1"
            });
            int pid = cliente.Pid;

            // Act
            List<string> apariciones = EscanerMemoria.Buscar(pid, "native_ssh");
            string environ = File.ReadAllText($"/proc/{pid}/environ");
            string[] descriptores = Directory.GetFileSystemEntries($"/proc/{pid}/fd");
            bool isLeido = InteropLinux.TryLeerEstadoRuta($"/proc/{pid}/mem", out InteropLinux.Estado estado, out int error, isSeguirEnlace: false);

            // Assert
            _ = apariciones.Should().NotBeEmpty("el escáner de memoria debe poder leer la memoria del binario con el interruptor activo");
            _ = environ.Should().Contain(canario);
            _ = descriptores.Should().NotBeEmpty();
            _ = isLeido.Should().BeTrue($"statx debe leer /proc/<pid>/mem (errno={error})");
            _ = estado.Dueno.Should().Be(InteropLinux.UsuarioEfectivo());
        }

        [Fact]
        public async Task Binario_SinInterruptor_VersionResolutorInternoYEstadoSiguenFuncionando()
        {
            // Arrange
            string directorioSsh = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_p1_ssh_{Guid.NewGuid():N}")).FullName;
            try
            {
                string knownHosts = Path.Combine(directorioSsh, "known_hosts");
                await File.WriteAllTextAsync(knownHosts, string.Empty);
                File.SetUnixFileMode(knownHosts, UnixFileMode.UserRead | UnixFileMode.UserWrite);

                // Act 1: --version sin interruptor.
                (int codigoVersion, string salidaVersion, _) = await EjecutarBinarioAsync(["--version"]);

                // Act 2: --resolver-interno directo con el pid de este proceso como padre.
                (int codigoResolutor, string salidaResolutor, _) = await EjecutarBinarioAsync(["--resolver-interno", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), "4", "localhost"]);

                // Act 3: servidor MCP con NATIVE_SSH_SOLO_LECTURA=localhost (lanza /proc/self/exe --resolver-interno) y ssh_status.
                await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
                {
                    ["NATIVE_SSH_DIRECTORIO_SSH"] = directorioSsh,
                    ["NATIVE_SSH_SOLO_LECTURA"] = "localhost"
                });
                (bool isErrorEstado, string estado) = await cliente.LlamarAsync("ssh_status", []);
                (bool isErrorExec, string rechazoSoloLectura) = await cliente.LlamarAsync("ssh_exec", new JsonObject
                {
                    ["destino"] = "prueba@localhost",
                    ["comando"] = "true"
                });

                // Assert
                _ = codigoVersion.Should().Be(0);
                _ = salidaVersion.Should().StartWith("native_ssh ");
                _ = codigoResolutor.Should().Be(0);
                _ = salidaResolutor.Should().Contain("127.0.0.1");
                _ = isErrorEstado.Should().BeFalse(estado);
                _ = isErrorExec.Should().BeTrue();
                _ = rechazoSoloLectura.Should().Contain("solo lectura").And.NotContain("no se pudo lanzar el proceso de resolución");
            }
            finally
            {
                Directory.Delete(directorioSsh, recursive: true);
            }
        }

        // Un lanzador que deja el binario vivo justo al escribir su salida: su stdout es una tubería ya llena, así que la primera
        // escritura (la versión o lo resuelto) se queda esperando hasta que la prueba la vacía. Mientras, la prueba mira el dueño
        // de /proc/<pid>/status. {PADRE} en los argumentos es el pid del lanzador, el padre de verdad del binario.
        private const string LanzadorTuberiaLlena = """
            import fcntl, os, sys
            r, w = os.pipe()
            modo = fcntl.fcntl(w, fcntl.F_GETFL)
            fcntl.fcntl(w, fcntl.F_SETFL, modo | os.O_NONBLOCK)
            lleno = 0
            try:
                while True:
                    lleno += os.write(w, b'x' * 4096)
            except BlockingIOError:
                pass
            fcntl.fcntl(w, fcntl.F_SETFL, modo)
            argumentos = [a.replace('{PADRE}', str(os.getpid())) for a in sys.argv[1:]]
            pid = os.fork()
            if pid == 0:
                os.dup2(w, 1)
                os.close(r)
                os.close(w)
                os.execv(argumentos[0], argumentos)
            os.close(w)
            print(pid, flush=True)
            sys.stdin.readline()
            datos = b''
            while True:
                trozo = os.read(r, 65536)
                if not trozo:
                    break
                datos += trozo
            _, estado = os.waitpid(pid, 0)
            print(os.waitstatus_to_exitcode(estado), flush=True)
            sys.stdout.write(datos[lleno:].decode('utf-8', 'replace'))
            """;

        // --version y el hijo de resolución (--resolver-interno) también se marcan como no volcables, antes de hacer nada:
        // mientras escriben, sus /proc/<pid>/* ya son de root. Sin el interruptor de volcados: nada muere aquí.
        [Theory]
        [InlineData("--version")]
        [InlineData("--resolver-interno")]
        public async Task Binario_VersionYResolutorInterno_TambienSeMarcanNoVolcables(string modo)
        {
            // Arrange
            string[] argumentos = modo == "--version" ? [ClienteMcpBinario.RutaBinario, "--version"] : [ClienteMcpBinario.RutaBinario, "--resolver-interno", "{PADRE}", "4", "localhost"];
            ProcessStartInfo inicio = new("/usr/bin/python3", ["-I", "-c", LanzadorTuberiaLlena, .. argumentos])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            _ = inicio.Environment.Remove(VariablePermitirVolcados);
            inicio.Environment["NATIVE_SSH_CONFIG_SSH"] = "none";
            uint rootEsperado = UidRootEsperado();
            using Process lanzador = Process.Start(inicio)!;
            Task<string> errores = lanzador.StandardError.ReadToEndAsync();
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(60));
            string? lineaPid = await lanzador.StandardOutput.ReadLineAsync(plazo.Token);
            int pid = int.Parse(lineaPid!, NumberStyles.None, CultureInfo.InvariantCulture);
            uint? dueno = null;

            // Act: el dueño de /proc/<pid>/status mientras el binario espera a escribir (hasta que pase a root, o el plazo).
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() =>
                {
                    dueno = InteropLinux.TryLeerEstadoRuta($"/proc/{pid}/status", out InteropLinux.Estado estado, out _, isSeguirEnlace: false) ? estado.Dueno : null;
                    return dueno == rootEsperado;
                }, TimeSpan.FromSeconds(20));
            }
            catch (TimeoutException)
            {
                // El dueño que quedó lo dice la aserción.
            }
            finally
            {
                await lanzador.StandardInput.WriteLineAsync();
                await lanzador.StandardInput.FlushAsync();
            }

            string? lineaCodigo = await lanzador.StandardOutput.ReadLineAsync(plazo.Token);
            string salida = await lanzador.StandardOutput.ReadToEndAsync(plazo.Token);
            await lanzador.WaitForExitAsync(plazo.Token);

            // Assert
            _ = dueno.Should().Be(rootEsperado, $"{modo}: /proc/<pid>/status debe ser de root mientras escribe (errores del lanzador: {await errores})");
            _ = lineaCodigo.Should().Be("0", salida);
            _ = salida.Should().Contain(modo == "--version" ? "native_ssh " : "127.0.0.1");
        }

        // El binario publicado (AOT) no abre el servidor de diagnóstico de .NET: por su socket (dotnet-diagnostic-<pid>-…-socket,
        // en el temporal del proceso) otro proceso del mismo usuario le pide el entorno (GetProcessEnvironment), con
        // NATIVE_SSH_PASSWORD, sin pasar por /proc: PR_SET_DUMPABLE no lo cierra. Solo lo enlaza el AOT con EventSource
        // (EventSourceSupport, que el SDK web activa con PublishAot). El de Debug corre en CoreCLR, cuyo servidor de diagnóstico
        // solo se apaga con DOTNET_EnableDiagnostics=0 en el entorno de arranque: con él se comprueba que el interruptor de
        // EventSource llega apagado a su runtimeconfig; la conducta, con el AOT (NATIVE_SSH_BINARIO).
        [Fact]
        public async Task Binario_NoAbreElSocketDeDiagnosticoDeDotnet()
        {
            // Arrange
            string temporal = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_diag_{Guid.NewGuid():N}")).FullName;
            try
            {
                string configuracion = Path.ChangeExtension(ClienteMcpBinario.RutaBinario, ".runtimeconfig.json");
                bool isAot = !File.Exists(Path.ChangeExtension(ClienteMcpBinario.RutaBinario, ".dll"));
                await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
                {
                    ["TMPDIR"] = temporal,
                    ["NATIVE_SSH_PASSWORD"] = $"CANARIO_DIAGNOSTICO_{Guid.NewGuid():N}"
                });

                // Act
                _ = await cliente.ListarHerramientasAsync();
                string[] sockets = Directory.GetFileSystemEntries(temporal, $"dotnet-diagnostic-{cliente.Pid.ToString(CultureInfo.InvariantCulture)}-*");

                // Assert
                if (isAot)
                    _ = sockets.Should().BeEmpty("el binario publicado no debe abrir el servidor de diagnóstico de .NET, que entrega su entorno a cualquier proceso del mismo usuario");
                else
                    _ = (JsonNode.Parse(await File.ReadAllTextAsync(configuracion))?["runtimeOptions"]?["configProperties"]?["System.Diagnostics.Tracing.EventSource.IsSupported"]?.GetValue<bool>())
                        .Should().BeFalse("native_ssh.csproj debe apagar EventSource (EventSourceSupport), que en el AOT enlaza el servidor de diagnóstico");
            }
            finally
            {
                Directory.Delete(temporal, recursive: true);
            }
        }

        // Si el sistema no deja marcar el proceso como no volcable (un filtro seccomp que rechaza prctl(PR_SET_DUMPABLE)), el
        // servidor arranca igual pero lo dice en su salida de errores: la protección no está y otro proceso del mismo usuario
        // puede leer su memoria y su entorno.
        [Fact]
        public async Task Binario_SiElSistemaRechazaMarcarloNoVolcable_ArrancaYLoDice()
        {
            // Arrange
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>(), envoltorio: ["/usr/bin/python3", "-I", "-c", FiltroSinDumpable]);
            int pid = cliente.Pid;

            // Act: /proc/<pid>/mem con el servidor aún vivo (TerminarAsync lo cierra).
            Exception? alAbrirMem = Record.Exception(() => { using FileStream _ = File.OpenRead($"/proc/{pid}/mem"); });
            (bool isError, string _) = await cliente.LlamarAsync("ssh_status", []);
            string errores = await cliente.TerminarAsync();

            // Assert
            _ = alAbrirMem.Should().BeNull("con prctl(PR_SET_DUMPABLE) rechazado el proceso sigue siendo volcable");
            _ = isError.Should().BeFalse("el servidor arranca y responde igual");
            _ = errores.Should().Contain("No se pudo marcar el proceso de native_ssh como no volcable (prctl(PR_SET_DUMPABLE, 0) falló con errno 1)");
        }

        // Con el interruptor en "1" el proceso no se marca como no volcable, y el servidor lo dice al arrancar en su salida de
        // errores, una vez y en su propia línea: una configuración copiada de las pruebas no deja la protección apagada sin
        // que nadie lo vea.
        [Fact]
        public async Task Binario_ConInterruptorEnUno_LoDiceUnaVezEnSuSalidaDeErrores()
        {
            // Arrange
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                [VariablePermitirVolcados] = "1"
            });

            // Act
            (bool isError, string _) = await cliente.LlamarAsync("ssh_status", []);
            string errores = await cliente.TerminarAsync();

            // Assert
            _ = isError.Should().BeFalse("el servidor arranca y responde igual");
            _ = errores.Split('\n').Count(linea => linea.TrimEnd('\r') == AvisoInterruptor).Should().Be(1, $"el aviso del interruptor va una vez, en su propia línea (salida de errores: «{errores}»)");
        }

        // Lo mismo con el servidor en --http: el aviso sale antes de que escuche.
        [Fact]
        public async Task Binario_ConInterruptorEnUnoEnHttp_LoDiceAntesDeEscuchar()
        {
            // Arrange
            await using ServidorHttpBinario servidor = await ServidorHttpBinario.ArrancarEnPuertoLibreAsync(new Dictionary<string, string>
            {
                [TokenHttp.VariableToken] = $"token-del-interruptor-{Guid.NewGuid():N}",
                [VariablePermitirVolcados] = "1"
            });

            // Act: la salida de errores hasta la línea de listo; el servidor se para al terminar la prueba (con SIGTERM, y tiene
            // que salir limpio).
            await servidor.EsperarListoAsync();
            string[] lineas = servidor.Errores.Split('\n');

            // Assert
            _ = lineas.Should().Contain(linea => linea.Contains("MCP escuchando en", StringComparison.Ordinal), "el servidor HTTP arranca igual");
            _ = lineas.Count(linea => linea == AvisoInterruptor).Should().Be(1, $"el aviso del interruptor va una vez, en su propia línea (salida de errores: «{string.Join('\n', lineas)}»)");
        }

        // Sin el interruptor, o con un valor que no es exactamente "1", la protección sigue y no hay aviso del interruptor.
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("0")]
        [InlineData("2")]
        [InlineData("true")]
        [InlineData(" 1")]
        public async Task Binario_SinInterruptorEnUno_NoAvisaDelInterruptor(string? valor)
        {
            // Arrange
            Dictionary<string, string> entorno = [];
            if (valor is not null)
                entorno[VariablePermitirVolcados] = valor;
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            int pid = cliente.Pid;

            // Act
            Exception? alAbrirMem = Record.Exception(() => { using FileStream _ = File.OpenRead($"/proc/{pid}/mem"); });
            (bool isError, string _) = await cliente.LlamarAsync("ssh_status", []);
            string errores = await cliente.TerminarAsync();

            // Assert
            _ = alAbrirMem.Should().BeOfType<UnauthorizedAccessException>("solo el valor exacto '1' desactiva el bloqueo para las pruebas");
            _ = isError.Should().BeFalse();
            _ = errores.Should().NotContain(VariablePermitirVolcados).And.NotContain("no se marca como no volcable");
        }

        // --version y el modo interno de la resolución no escriben en su salida de errores (como con un prctl rechazado):
        // tampoco el aviso del interruptor.
        [Fact]
        public async Task Binario_ConInterruptorEnUno_VersionYResolutorInternoNoAvisan()
        {
            // Arrange
            Dictionary<string, string> entorno = new() { [VariablePermitirVolcados] = "1" };

            // Act
            (int codigoVersion, string salidaVersion, string erroresVersion) = await EjecutarBinarioAsync(["--version"], entorno);
            (int codigoResolutor, string salidaResolutor, string erroresResolutor) = await EjecutarBinarioAsync(["--resolver-interno", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), "4", "localhost"], entorno);

            // Assert
            _ = codigoVersion.Should().Be(0);
            _ = salidaVersion.Should().StartWith("native_ssh ");
            _ = erroresVersion.Should().NotContain(VariablePermitirVolcados);
            _ = codigoResolutor.Should().Be(0);
            _ = salidaResolutor.Should().Contain("127.0.0.1");
            _ = erroresResolutor.Should().NotContain(VariablePermitirVolcados);
        }

        // entorno: variables que se ponen al lanzarlo (sin ellas, el binario arranca sin el interruptor).
        private static async Task<(int Codigo, string Salida, string Errores)> EjecutarBinarioAsync(string[] argumentos, IReadOnlyDictionary<string, string>? entorno = null)
        {
            ProcessStartInfo inicio = new(ClienteMcpBinario.RutaBinario, argumentos)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            _ = inicio.Environment.Remove(VariablePermitirVolcados);
            inicio.Environment["NATIVE_SSH_CONFIG_SSH"] = "none";
            foreach ((string clave, string valor) in entorno ?? new Dictionary<string, string>())
                inicio.Environment[clave] = valor;
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = await proceso.StandardOutput.ReadToEndAsync();
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(15));
            await proceso.WaitForExitAsync(plazo.Token);
            return (proceso.ExitCode, salida, await errores);
        }
    }
}

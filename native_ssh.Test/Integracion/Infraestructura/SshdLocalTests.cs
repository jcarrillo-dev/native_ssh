using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Lectura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // La infraestructura de sshd de las pruebas, con instancias propias en puertos libres (no toca las de las colecciones).
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    public sealed class SshdLocalTests
    {
        private static int PuertoLibre() => PuertosPruebas.Libre();

        private static void BorrarEstado(string directorioEstado)
        {
            string ruta = Path.Combine(SshdLocal.BuscarDirectorioPruebas(), directorioEstado);
            if (Directory.Exists(ruta))
                Directory.Delete(ruta, recursive: true);
        }

        // preparar_home, sin NATIVE_SSH_HOME_PRUEBAS, crea el home de prueba con mktemp en TMPDIR y después lo valida: si no pasa la
        // validación (aquí, un TMPDIR con un espacio, que ruta_segura no admite), lo borra antes de fallar. Antes quedaba un
        // ns_home_* vacío en TMPDIR. El script falla antes de arrancar nada (sin sshd ni biblioteca).
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task Iniciar_ConElHomeCreadoQueNoPasaLaValidacion_LoBorraYFalla()
        {
            // Arrange
            string raiz = Path.Combine(Path.GetTempPath(), $"ns_validacion_home_{Guid.NewGuid():N}");
            string temporal = Path.Combine(raiz, "con espacio");
            string estado = Path.Combine(raiz, "estado");
            _ = Directory.CreateDirectory(temporal);
            try
            {
                ProcessStartInfo inicio = new("bash", [Path.Combine(SshdLocal.BuscarDirectorioPruebas(), "sshd-local.sh"), "iniciar"])
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                inicio.Environment.Clear();
                inicio.Environment["PATH"] = "/usr/bin:/bin";
                inicio.Environment["HOME"] = raiz;
                inicio.Environment["HISTFILE"] = "/dev/null";
                inicio.Environment["TMPDIR"] = temporal;
                inicio.Environment["NATIVE_SSH_DIR_ESTADO"] = estado;

                // Act
                using Process proceso = Process.Start(inicio)!;
                Task<string> salida = proceso.StandardOutput.ReadToEndAsync();
                string errores = await proceso.StandardError.ReadToEndAsync();
                bool isTerminado = proceso.WaitForExit(TimeSpan.FromSeconds(60));
                if (!isTerminado)
                {
                    proceso.Kill(entireProcessTree: true);
                    proceso.WaitForExit();
                }

                string textoSalida = await salida;

                // Assert
                using AssertionScope condiciones = new();
                _ = isTerminado.Should().BeTrue("el script falla antes de arrancar nada");
                _ = proceso.ExitCode.Should().NotBe(0, textoSalida + errores);
                _ = errores.Should().Contain("lleva caracteres que no se admiten", "precondición: falló la validación del home creado");
                _ = Directory.EnumerateFileSystemEntries(temporal).Should().BeEmpty("el home de prueba que creó y no pasó la validación se borra");
            }
            finally
            {
                Directory.Delete(raiz, recursive: true);
            }
        }

        // Confinado salvo que la prueba pida la vista del anfitrión: la variable va siempre, vacía o con 1, para no heredar la
        // de quien lanza las pruebas.
        [Theory]
        [InlineData(false, "")]
        [InlineData(true, "1")]
        public void EntornoDelScript_VistaDelAnfitrion_SoloSiSePide(bool isVista, string esperado) =>
            _ = SshdLocal.EntornoScript("/e", null, null, null, "/tmp/ns_home_z", isVista)["NATIVE_SSH_SSHD_VISTA_ANFITRION"].Should().Be(esperado);

        // sshd-local.sh hace caso de NATIVE_SSH_DIR_ESTADO, NATIVE_SSH_FORCE_COMMAND y NATIVE_SSH_SSHD_EXTRA: si el fixture
        // no las fijara, las heredaría del entorno de quien lanza las pruebas (el script dejaría la clave y known_hosts en
        // otro directorio que el que lee C#, o forzaría otro shell). Vacías, el script usa sus valores por defecto.
        [Fact]
        public void EntornoDelScript_SinValoresPropios_FijaElDirectorioDeEstadoDeCSharpYLosValoresPorDefecto()
        {
            // Act
            Dictionary<string, string> entorno = SshdLocal.EntornoScript("/ruta/del/estado", null, null, null, "/tmp/ns_home_x");

            // Assert
            _ = entorno.Should().Equal(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIR_ESTADO"] = "/ruta/del/estado",
                ["NATIVE_SSH_FORCE_COMMAND"] = string.Empty,
                ["NATIVE_SSH_SSHD_EXTRA"] = string.Empty,
                ["NATIVE_SSH_HOME_PRUEBAS"] = "/tmp/ns_home_x",
                ["NATIVE_SSH_CUENTA_USUARIO"] = string.Empty,
                ["NATIVE_SSH_SSHD_VISTA_ANFITRION"] = string.Empty,
                ["NATIVE_SSH_SSHD_TMP_VISIBLES"] = ArnesProgramas.Raiz
            });
        }

        [Fact]
        public void EntornoDelScript_ConValoresPropios_LosPasaTodos()
        {
            // Act
            Dictionary<string, string> entorno = SshdLocal.EntornoScript("/e", "22500", "/bin/sh", "MaxSessions 2", "/tmp/ns_home_y");

            // Assert
            _ = entorno.Should().Equal(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIR_ESTADO"] = "/e",
                ["NATIVE_SSH_FORCE_COMMAND"] = "/bin/sh",
                ["NATIVE_SSH_SSHD_EXTRA"] = "MaxSessions 2",
                ["NATIVE_SSH_HOME_PRUEBAS"] = "/tmp/ns_home_y",
                ["NATIVE_SSH_CUENTA_USUARIO"] = string.Empty,
                ["NATIVE_SSH_SSHD_VISTA_ANFITRION"] = string.Empty,
                ["NATIVE_SSH_SSHD_TMP_VISIBLES"] = ArnesProgramas.Raiz,
                ["NATIVE_SSH_PUERTO_PRUEBAS"] = "22500"
            });
        }

        // Sin su variable, los sshd de las colecciones con login lento y restringido siguen al bloque de la ejecución
        // (antes, 25022 y 26022 fijos: dos ejecuciones en paralelo con NATIVE_SSH_PUERTO_PRUEBAS distintos chocaban).
        [Theory]
        [InlineData(null, 22042, PuertosPruebas.DesplazamientoLento, "22242")]
        [InlineData("", 22042, PuertosPruebas.DesplazamientoLento, "22242")]
        [InlineData(null, 21042, PuertosPruebas.DesplazamientoRestringido, "21342")]
        [InlineData("25022", 22042, PuertosPruebas.DesplazamientoLento, "25022")]
        public void PuertoColeccion_SinSuVariable_SeDerivaDelPuertoDePruebas(string? variable, int puertoPruebas, int desplazamiento, string esperado)
        {
            // Act
            string puerto = PuertosPruebas.PuertoColeccion(variable, puertoPruebas, desplazamiento);

            // Assert
            _ = puerto.Should().Be(esperado);
        }

        // El sshd en español (antes en X+400, dentro del rango X400–X999 del que PuertosPruebas.Libre() elige los sshd
        // manuales: una prueba que eligiera ese puerto mientras la colección lo usaba no arrancaba su sshd, «Address already
        // in use») queda fuera de ese rango y no coincide con el de ningún otro sshd de colección ni con el HTTP de los humos.
        [Theory]
        [InlineData(22022)]
        [InlineData(26072)]
        public void PuertoIdioma_FueraDelRangoManualYDeLosDemasPuertosDerivados(int puertoPruebas)
        {
            // Arrange
            int bloque = puertoPruebas / 1000 * 1000;
            int[] otros = [puertoPruebas, puertoPruebas + 100, puertoPruebas + PuertosPruebas.DesplazamientoLento, puertoPruebas + PuertosPruebas.DesplazamientoRestringido];

            // Act
            int puerto = int.Parse(SshdLocalIdioma.Puerto(null, puertoPruebas), CultureInfo.InvariantCulture);

            // Assert
            _ = puerto.Should().BeInRange(bloque, bloque + 399);
            _ = otros.Should().NotContain(puerto);
        }

        // Los puertos derivados de NATIVE_SSH_PUERTO_PRUEBAS (X: X+50 español, X+100 HTTP, X+200 lento, X+300 restringido) solo
        // quedan fuera del rango manual X400–X999 si las tres últimas cifras de X están entre 000 y 099 (convención X0nn).
        [Theory]
        [InlineData(22022)]
        [InlineData(26022)]
        [InlineData(28072)]
        [InlineData(22099)]
        public void BloqueDePuertos_ConX0nn_SeAdmite(int puertoPruebas)
        {
            // Act
            Action derivar = () =>
            {
                _ = PuertosPruebas.PuertoColeccion(null, puertoPruebas, PuertosPruebas.DesplazamientoRestringido);
                _ = PuertosPruebas.RangoManualDe(puertoPruebas);
            };

            // Assert
            _ = derivar.Should().NotThrow();
        }

        [Theory]
        [InlineData(22100)]
        [InlineData(22360)]
        [InlineData(24542)]
        [InlineData(22950)]
        public void BloqueDePuertos_ConDerivadosEnElRangoManual_FallaConUnMensajeClaro(int puertoPruebas)
        {
            // Act
            Action derivarLento = () => PuertosPruebas.PuertoColeccion(null, puertoPruebas, PuertosPruebas.DesplazamientoLento);
            Action rango = () => PuertosPruebas.RangoManualDe(puertoPruebas);

            // Assert
            _ = derivarLento.Should().Throw<InvalidOperationException>().WithMessage($"*NATIVE_SSH_PUERTO_PRUEBAS={puertoPruebas}*0nn*");
            _ = rango.Should().Throw<InvalidOperationException>().WithMessage($"*NATIVE_SSH_PUERTO_PRUEBAS={puertoPruebas}*0nn*");
        }

        // Con un bloque de 65000 o más, el rango manual (y los derivados de 65535 en adelante) pasaría del último puerto, 65535.
        [Theory]
        [InlineData(65022)]
        [InlineData(65099)]
        [InlineData(65435)]
        public void BloqueDePuertos_QuePasaDe65535_FallaConUnMensajeClaro(int puertoPruebas)
        {
            // Act
            Action derivar = () => PuertosPruebas.PuertoColeccion(null, puertoPruebas, PuertosPruebas.DesplazamientoLento);
            Action rango = () => PuertosPruebas.RangoManualDe(puertoPruebas);

            // Assert
            _ = derivar.Should().Throw<InvalidOperationException>().WithMessage($"*NATIVE_SSH_PUERTO_PRUEBAS={puertoPruebas}*65535*");
            _ = rango.Should().Throw<InvalidOperationException>().WithMessage($"*NATIVE_SSH_PUERTO_PRUEBAS={puertoPruebas}*65535*");
        }

        [Fact]
        public void BloqueDePuertos_UltimoBloqueQueCabe_SeAdmite() =>
            _ = PuertosPruebas.RangoManualDe(64022).Should().Be((64400, 64999));

        // Con su variable fijada, el puerto de la colección no se deriva y no depende del bloque.
        [Fact]
        public void BloqueDePuertos_ConLaVariableDeLaColeccion_NoSeComprueba() =>
            _ = PuertosPruebas.PuertoColeccion("25022", 22360, PuertosPruebas.DesplazamientoLento).Should().Be("25022");

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void PuertoLibre_EsDelRangoManualDelBloqueDeLasPruebasYNoEsEfimero()
        {
            // Arrange: NATIVE_SSH_PUERTO_PRUEBAS (X022) fija el bloque de mil puertos de esta ejecución; los sshd manuales
            // usan X400–X999.
            string? variable = Environment.GetEnvironmentVariable("NATIVE_SSH_PUERTO_PRUEBAS");
            int bloque = (variable is null ? 22022 : int.Parse(variable, CultureInfo.InvariantCulture)) / 1000 * 1000;
            string[] efimero = File.ReadAllText("/proc/sys/net/ipv4/ip_local_port_range").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

            // Act
            int puerto = PuertoLibre();

            // Assert
            _ = puerto.Should().BeInRange(bloque + 400, bloque + 999);
            _ = puerto.Should().NotBeInRange(int.Parse(efimero[0], CultureInfo.InvariantCulture), int.Parse(efimero[1], CultureInfo.InvariantCulture));
        }

        // Entre la sonda y la escucha, nadie más ve el puerto ocupado: dos pruebas en paralelo no pueden recibir el mismo. Con
        // 150 de los 600 puertos del rango, elegir al azar repetiría casi siempre.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void PuertoLibre_EnLlamadasSimultaneas_NoRepiteNinguno()
        {
            // Arrange
            int[] puertos = new int[150];

            // Act
            _ = Parallel.For(0, puertos.Length, i => puertos[i] = PuertoLibre());

            // Assert
            _ = puertos.Should().OnlyHaveUniqueItems();
        }

        // Ocupar devuelve la escucha ya abierta aunque otros hilos de este proceso estén lanzando hijos a la vez. Un hijo se lleva
        // una copia de los descriptores del proceso desde que se crea hasta su exec (el cierre en el exec no actúa antes): si
        // la ocupación fuera la sonda de Libre() y otra escucha después, el hijo de otro hilo podía conservar el socket de la
        // sonda tras cerrarlo y esa escucha daba «address already in use». 150 llamadas, como la de arriba: un cuarto del rango.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task Ocupar_ConHijosLanzandoseALaVez_DevuelveSiempreLaEscuchaAbierta()
        {
            // Arrange: cuatro hilos que lanzan /bin/true sin parar, ya en marcha antes de la primera ocupación.
            using CancellationTokenSource fin = new();
            using CountdownEvent enMarcha = new(4);
            Task[] lanzadores = new Task[4];
            for (int i = 0; i < lanzadores.Length; i++)
                lanzadores[i] = Task.Factory.StartNew(() => LanzarHijos(enMarcha, fin.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            List<string> fallos = [];

            // Act
            try
            {
                _ = enMarcha.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("los cuatro hilos lanzan su primer hijo");
                for (int i = 0; i < 150; i++)
                    try
                    {
                        using TcpListener escucha = PuertosPruebas.Ocupar(IPAddress.Loopback);
                        _ = escucha.Server.IsBound.Should().BeTrue();
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                    {
                        // Flujo de la prueba: se cuentan y se comprueban abajo.
                        fallos.Add(ex.Message);
                    }
            }
            finally
            {
                await fin.CancelAsync();
                await Task.WhenAll(lanzadores);
            }

            // Assert
            _ = fallos.Should().BeEmpty();
        }

        // Lanza /bin/true sin parar hasta 'fin' y avisa a 'enMarcha' tras el primero.
        private static void LanzarHijos(CountdownEvent enMarcha, CancellationToken fin)
        {
            bool isPrimero = true;
            while (!fin.IsCancellationRequested)
            {
                using (Process hijo = Process.Start(new ProcessStartInfo("/bin/true"))!)
                    hijo.WaitForExit();
                if (isPrimero)
                    _ = enMarcha.Signal();
                isPrimero = false;
            }
        }

        // Un puerto ocupado solo en [::1] no está libre: el modo HTTP no podría abrir esa escucha. Que en 127.0.0.1 no escucha
        // nadie se mira en /proc/net/tcp, sin abrir otro socket en ese puerto: su sonda la podría conservar un hijo de otro hilo
        // (Ocupar) y la de IsLibre la vería ocupada.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void PuertoLibre_OcupadoSoloEnIpv6_NoEstaLibre()
        {
            // Arrange
            using TcpListener ocupante = PuertosPruebas.Ocupar(IPAddress.IPv6Loopback);
            int puerto = ((IPEndPoint)ocupante.LocalEndpoint).Port;
            bool isEscuchaIpv4 = HasEscuchaIpv4(puerto);

            // Act
            bool isLibre = PuertosPruebas.IsLibre(puerto);

            // Assert
            _ = isEscuchaIpv4.Should().BeFalse("el puerto solo está ocupado en [::1]");
            _ = isLibre.Should().BeFalse();
        }

        // Si /proc/net/tcp (IPv4) tiene una escucha (estado 0A) en ese puerto local, en cualquier dirección.
        private static bool HasEscuchaIpv4(int puerto)
        {
            string sufijo = $":{puerto:X4}";
            foreach (string linea in File.ReadLines("/proc/net/tcp").Skip(1))
            {
                string[] campos = linea.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (campos[1].EndsWith(sufijo, StringComparison.Ordinal) && campos[3] == "0A")
                    return true;
            }

            return false;
        }

        // La vista del anfitrión solo la piden las clases de la lista de docs/pruebas.md: desde esta, que no está, Exigir lanza y
        // SshdLocal no arranca nada. El sí a la vista va sin nombre de parámetro a propósito: la guarda estática de
        // LanzamientosSshdTests busca «isVistaDelAnfitrion:» en el código (su límite: lee el texto), y lo que se prueba aquí es
        // la guarda al arrancar.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void VistaDelAnfitrion_DesdeUnaClaseQueNoEstaEnLaLista_FallaSinArrancarNada()
        {
            // Arrange
            string estado = Path.Combine(Path.GetTempPath(), $"ns_vista_{Guid.NewGuid():N}");
            SshdLocal? arrancado = null;
            Action exigir = VistaDelAnfitrion.Exigir;
            Action arrancar = () => arrancado = new SshdLocal(PuertoLibre().ToString(CultureInfo.InvariantCulture), estado, null, null, true);

            try
            {
                // Act y Assert
                _ = VistaDelAnfitrion.Documentadas(VistaDelAnfitrion.RutaPruebasMd()).Should().NotContain(nameof(SshdLocalTests));
                _ = exigir.Should().Throw<InvalidOperationException>().WithMessage($"*Arnés de pruebas cerrado*{nameof(SshdLocalTests)}*no está en la lista*");
                _ = arrancar.Should().Throw<InvalidOperationException>().WithMessage($"*Arnés de pruebas cerrado*{nameof(SshdLocalTests)}*");
                _ = Directory.Exists(estado).Should().BeFalse("no arrancó nada: ni el directorio de estado");
            }
            finally
            {
                // Si la guarda fallara y llegara a arrancar, se para aquí.
                arrancado?.Dispose();
                if (Directory.Exists(estado))
                    Directory.Delete(estado, recursive: true);
            }
        }

        // Cerrado por defecto: si sshd-local.sh arranca el sshd sin confinar (sin DIR/confinado) y la prueba no pidió la vista
        // del anfitrión, SshdLocal lo para y falla. Aquí se le da al script la variable de la vista por detrás de SshdLocal (la
        // de quien lanza las pruebas, que EntornoScript vacía, aquí puesta a propósito), como un script que dejara de confinar.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void SshdQueArrancaSinConfinarSinPedirLaVista_SeParaYFalla()
        {
            // Arrange
            string estado = Path.Combine(Path.GetTempPath(), $"ns_sinconfinar_{Guid.NewGuid():N}");
            Dictionary<string, string> entorno = new() { [SshdLocal.VariableVista] = "1" };
            SshdLocal? arrancado = null;
            Action arrancar = () => arrancado = SshdLocal.EnPuertoLibre(puerto => new SshdLocal(puerto, estado, null, null, isVistaDelAnfitrion: false, entorno));

            try
            {
                // Act y Assert
                _ = arrancar.Should().Throw<InvalidOperationException>().WithMessage("*arrancó sin confinar*");
                _ = File.Exists(Path.Combine(estado, "sshd.pid")).Should().BeFalse("lo paró antes de fallar");
                _ = File.Exists(Path.Combine(estado, "confinado")).Should().BeFalse();
            }
            finally
            {
                // Si SshdLocal no lo cerrara, se para aquí.
                arrancado?.Dispose();
                if (Directory.Exists(estado))
                    Directory.Delete(estado, recursive: true);
            }
        }

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void Parar_ConElMaestroQueNoAtiendeTerm_EsperaASuFinYDejaElPuertoLibre()
        {
            // Arrange: detenido con SIGSTOP, el sshd no atiende el TERM de 'parar' (como uno que tarda en salir).
            string estado = $".estado-parada-{Guid.NewGuid():N}";
            SshdLocal sshd = SshdLocal.EnPuertoLibre(puerto => new SshdLocal(puerto, estado, null));
            int puerto = sshd.Puerto;
            string pid = sshd.PidMaestro;

            try
            {
                _ = BashLocal.Ejecutar($"kill -STOP {pid}");

                // Act
                sshd.Dispose();
                string estadoProceso = BashLocal.Ejecutar($"ps -o stat= -p {pid} || true");
                using TcpListener nuevo = new(IPAddress.Loopback, puerto);
                Action escuchar = nuevo.Start;

                // Assert: ni vivo ni detenido (como mucho, pendiente de que su padre lo recoja), y el puerto libre.
                _ = estadoProceso.Should().Match(e => e.Length == 0 || e.StartsWith('Z'));
                _ = escuchar.Should().NotThrow();
            }
            finally
            {
                _ = BashLocal.Ejecutar($"kill -KILL {pid} 2>/dev/null || true");
                BorrarEstado(estado);
            }
        }

        private static async Task<(int Codigo, string Salida, string Errores)> PararAsync(string estado)
        {
            ProcessStartInfo inicio = new("bash", [Path.Combine(SshdLocal.BuscarDirectorioPruebas(), "sshd-local.sh"), "parar"]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            inicio.Environment.Clear();
            inicio.Environment["PATH"] = "/usr/bin:/bin";
            inicio.Environment["HOME"] = estado;
            inicio.Environment["NATIVE_SSH_DIR_ESTADO"] = estado;
            using Process proceso = Process.Start(inicio)!;
            Task<string> salida = proceso.StandardOutput.ReadToEndAsync();
            string errores = await proceso.StandardError.ReadToEndAsync();
            await proceso.WaitForExitAsync().WaitAsync(EsperasPrueba.LimiteShell);
            return (proceso.ExitCode, await salida, errores);
        }

        // El sshd.pid de una pasada cortada (KILL, un corte de luz) se queda en disco. Lo corriente es que ese proceso ya no exista.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task Parar_ConUnPidQueYaNoExiste_BorraElArchivoSinDecirNada()
        {
            // Arrange
            string estado = Directory.CreateTempSubdirectory("ns_pid_muerto_").FullName;
            try
            {
                using Process acabado = Process.Start(new ProcessStartInfo("true") { UseShellExecute = false })!;
                await acabado.WaitForExitAsync();
                await File.WriteAllTextAsync(Path.Combine(estado, "sshd.pid"), $"{acabado.Id}\n");

                // Act
                (int codigo, string salida, string errores) = await PararAsync(estado);

                // Assert
                using AssertionScope condiciones = new();
                _ = codigo.Should().Be(0);
                _ = (salida + errores).Should().BeEmpty();
                _ = File.Exists(Path.Combine(estado, "sshd.pid")).Should().BeFalse("el archivo viejo se borra");
            }
            finally
            {
                Directory.Delete(estado, recursive: true);
            }
        }

        // Pero ese pid puede ser ya de otro proceso del usuario cuando lo mira la pasada siguiente: 'parar', lo primero que hace
        // 'iniciar', lo mataba, a él y a lo que colgara de él. Tampoco es el suyo el sshd de otro directorio de estado, aunque se
        // parezca. Que al suyo sí lo para lo exigen las dos pruebas de alrededor.
        [Theory]
        [InlineData("ajeno")]
        [InlineData("/otro{0}/sshd_config")]
        [InlineData("{0}/sshd_config.otro")]
        [Trait("Categoria", "SoloLinux")]
        public async Task Parar_ConUnPidViejoQueYaEsDeOtroProceso_NoLoMataYBorraElArchivo(string argumento)
        {
            // Arrange: un proceso propio con un hijo y, en el directorio de estado, un sshd.pid con su pid.
            string estado = Directory.CreateTempSubdirectory("ns_pid_viejo_").FullName;
            string ficheroHijo = Path.Combine(estado, "hijo");
            using Process ajeno = Process.Start(new ProcessStartInfo("bash", ["--norc", "--noprofile", "-c", "sleep 60 & echo $! > \"$1.t\" && mv \"$1.t\" \"$1\"; wait", "ajeno", ficheroHijo, "-f", string.Format(CultureInfo.InvariantCulture, argumento, estado), "fin"]) { UseShellExecute = false })!;
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => File.Exists(ficheroHijo), EsperasPrueba.LimiteShell);
                string hijo = (await File.ReadAllTextAsync(ficheroHijo)).Trim();
                await File.WriteAllTextAsync(Path.Combine(estado, "sshd.pid"), $"{ajeno.Id}\n");

                // Act
                (int codigo, string salida, string errores) = await PararAsync(estado);

                // Assert
                using AssertionScope condiciones = new();
                _ = codigo.Should().Be(0, errores);
                _ = ajeno.HasExited.Should().BeFalse("no es el sshd de ese directorio");
                _ = File.Exists($"/proc/{hijo}/cmdline").Should().BeTrue("lo que cuelga de él tampoco se toca");
                _ = File.Exists(Path.Combine(estado, "sshd.pid")).Should().BeFalse("el archivo viejo se borra");
                _ = salida.Should().BeEmpty("quien lanza el script lee el puerto en su salida");
                _ = errores.Should().Be($"no se para el proceso {ajeno.Id}: es el de un sshd.pid viejo y ya no es el sshd de {estado}\n");
            }
            finally
            {
                if (!ajeno.HasExited)
                    ajeno.Kill(entireProcessTree: true);
                await ajeno.WaitForExitAsync();
                Directory.Delete(estado, recursive: true);
            }
        }

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task Parar_ConSesionesDetenidasConSigstop_NoLasDejaVivas()
        {
            // Arrange: una conexión con sus sshd-session detenidos, como los deja una prueba que muere antes de reanudarlos.
            string estado = $".estado-sesiones-{Guid.NewGuid():N}";
            SshdLocal sshd = SshdLocal.EnPuertoLibre(puerto => new SshdLocal(puerto, estado, null));
            string[] sesiones = [];

            try
            {
                await using (SesionShell sesion = sshd.Sesion())
                {
                    _ = await sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None);
                    sesiones = sshd.ProcesosDeConexion();
                    _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', sesiones)}");

                    // Act
                    sshd.Dispose();
                }

                string restos = BashLocal.Ejecutar($"for p in {string.Join(' ', sesiones)}; do ps -o pid=,stat= -p $p; done; true");

                // Assert: ni detenidas ni vivas (como mucho, pendientes de que alguien las recoja).
                _ = sesiones.Should().NotBeEmpty();
                _ = restos.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().NotContain(l => !l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[1].StartsWith('Z'));
            }
            finally
            {
                _ = BashLocal.Ejecutar($"for p in {string.Join(' ', sesiones)}; do kill -CONT $p; kill -KILL $p; done 2>/dev/null; true");
                BorrarEstado(estado);
            }
        }

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void Iniciar_DesdeUnProcesoConfinadoAUnaCpu_ElServidorPuedeUsarTodasLasCpu()
        {
            // Arrange: como las pruebas de estrés, que confinan su proceso y su carga con taskset; el sshd lo heredaría y,
            // con su sshd-session en planificación 'idle' (ananicy lo hace), no recibiría CPU mientras dure la carga.
            string directorioPruebas = SshdLocal.BuscarDirectorioPruebas();
            string estado = Path.Combine(Path.GetTempPath(), $"ns_afinidad_{Guid.NewGuid():N}");
            string home = Path.Combine(Path.GetTempPath(), $"ns_home_{Guid.NewGuid():N}");
            string entorno = string.Empty;

            try
            {
                // Act: en otro puerto si sshd no pudo escuchar en el que dio Libre() porque ya estaba en uso.
                entorno = PuertosPruebas.EnPuertoLibre(puerto =>
                {
                    string conPuerto = $"NATIVE_SSH_DIR_ESTADO='{estado}' NATIVE_SSH_HOME_PRUEBAS='{home}' NATIVE_SSH_CUENTA_USUARIO= NATIVE_SSH_PUERTO_PRUEBAS={puerto.ToString(CultureInfo.InvariantCulture)}";
                    entorno = conPuerto;
                    _ = BashLocal.Ejecutar($"{conPuerto} taskset -c 0 bash '{directorioPruebas}/sshd-local.sh' iniciar");
                    return conPuerto;
                }, SshdLocal.IsPuertoTomado, "sshd de la prueba de afinidad");
                string permitidas = BashLocal.Ejecutar($"grep Cpus_allowed_list /proc/$(cat '{estado}/sshd.pid')/status | cut -f2");
                string todas = BashLocal.Ejecutar("echo 0-$(( $(nproc --all) - 1 ))");

                // Assert
                _ = permitidas.Should().Be(todas);
            }
            finally
            {
                if (entorno.Length > 0)
                    _ = BashLocal.Ejecutar($"{entorno} bash '{directorioPruebas}/sshd-local.sh' parar");
                if (Directory.Exists(estado))
                    Directory.Delete(estado, recursive: true);
                if (Directory.Exists(home))
                    Directory.Delete(home, recursive: true);
            }
        }

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void Restringido_SiSshdNoArranca_NoDejaSuGranjaDeBinarios()
        {
            // Arrange: el puerto ya está ocupado, así que sshd no puede escuchar en él.
            using TcpListener ocupante = PuertosPruebas.Ocupar(IPAddress.Loopback);
            string puerto = ((IPEndPoint)ocupante.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
            string granja = Path.Combine(Path.GetTempPath(), $"ns_login_{Guid.NewGuid():N}");
            string estado = $".estado-fallo-{Guid.NewGuid():N}";

            try
            {
                // Act
                Action arrancar = () => _ = new SshdLocalRestringido(puerto, estado, granja);

                // Assert
                _ = arrancar.Should().Throw<InvalidOperationException>();
                _ = Directory.Exists(granja).Should().BeFalse();
            }
            finally
            {
                if (Directory.Exists(granja))
                    Directory.Delete(granja, recursive: true);
                BorrarEstado(estado);
            }
        }
    }
}

using System.Diagnostics;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.CanalesExec
{
    // El programa de los canales exec ejecutado con bash local, como lo haría el shell de login del servidor.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ProgramaExecTests : IDisposable
    {
        // Tras salir bash, lo que tarde en cerrarse su salida: solo un proceso que sobreviva al script (p. ej. un watchdog
        // que no muere) la mantiene abierta.
        private static readonly TimeSpan CierreSalida = TimeSpan.FromSeconds(5);

        // Shells de login con los que se prueban los cortes del comando (los que no estén instalados se omiten).
        // fish tarda unos 20 ms en arrancar: con él, uno de cada 7 cortes.
        private static readonly CortesComandoExec.ShellCortes[] ShellsDeLogin = [new("/usr/bin/sh", 1), new("/usr/bin/bash", 1), new("/usr/bin/zsh", 1), new("/usr/bin/fish", 7)];

        // El nonce de las llamadas de estas pruebas.
        private const string Nonce = "0123456789abcdef0123456789abcdef";

        private readonly string _raiz = Path.Combine(Path.GetTempPath(), $"ns_programa_{Guid.NewGuid():N}");
        private readonly string _sinTimeout;

        public ProgramaExecTests() => _sinTimeout = GranjaBinarios.Crear(Path.Combine(_raiz, "sin-timeout"), "timeout");

        public void Dispose()
        {
            if (Directory.Exists(_raiz))
                Directory.Delete(_raiz, recursive: true);
        }

        private static (int Codigo, string Salida, string Errores, TimeSpan Duracion) Ejecutar(string comando, string path, TimeSpan limite)
        {
            ProcessStartInfo inicio = new("/usr/bin/bash", ["-c", comando]) { RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.Environment["PATH"] = path;
            Stopwatch reloj = Stopwatch.StartNew();
            using Process proceso = Process.Start(inicio)!;
            Task<string> salida = proceso.StandardOutput.ReadToEndAsync();
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            bool isTerminado = proceso.WaitForExit(limite);
            if (!isTerminado)
            {
                proceso.Kill(entireProcessTree: true);
                proceso.WaitForExit();
            }

            // Leer hasta el final sin límite colgaría la suite si sobrevive un proceso con la salida abierta.
            return Task.WaitAll([salida, errores], CierreSalida)
                ? (isTerminado ? proceso.ExitCode : -1, salida.Result, errores.Result, reloj.Elapsed)
                : throw new TimeoutException($"La salida del programa no se cerró {CierreSalida.TotalSeconds:0} s después de salir bash: sigue vivo un proceso que la mantiene abierta (¿el watchdog?).");
        }

        [Fact]
        public void SinTimeout_ConservaSalidaErroresYCodigoSinRuidoDelControlDeTrabajos()
        {
            // Act
            (int codigo, string salida, string errores, _) = Ejecutar(ConstructorComandoExec.Construir("echo fuera; echo error >&2; exit 7", null, TimeSpan.FromSeconds(30), Nonce, null, isConEntrada: false), _sinTimeout, TimeSpan.FromSeconds(20));

            // Assert: en stderr y en stdout, antes que nada del script, las marcas de que el programa arrancó con todos sus
            // argumentos (el adaptador recorta stdout y SesionShell.EjecutarExecAsync quita la de stderr).
            _ = codigo.Should().Be(7);
            _ = salida.Should().Be(ConstructorComandoExec.LineaInicio(Nonce) + "fuera\n" + ConstructorComandoExec.LineaFin(Nonce, 7, "fuera\n".Length));
            _ = errores.Should().Be(ConstructorComandoExec.LineaErrores(Nonce) + "error\n" + ConstructorComandoExec.LineaFinErrores(Nonce));
        }

        // Con el bash de Git Bash, MSYS2 o Cygwin (OSTYPE cygwin o msys; bash conserva el OSTYPE que recibe en el entorno,
        // así se simula aquí), el programa sale con CodigoWindows y su marca antes de sus marcas y del script: no se ejecuta
        // nada. Con el de Linux, como siempre. OSTYPE viene del entorno (un OSTYPE=linux-gnu heredado
        // lo ocultaría), así que cuenta también 'uname -s' (MINGW*, MSYS*, CYGWIN*), simulado con un uname falso en el PATH:
        // cualquiera de las dos señales basta.
        [Theory]
        [InlineData("cygwin", null, true)]
        [InlineData("msys", null, true)]
        [InlineData("linux-gnu", null, false)]
        [InlineData("linux-gnu", "MINGW64_NT-10.0-26100", true)]
        [InlineData("linux-gnu", "MSYS_NT-10.0-26100", true)]
        [InlineData("linux-gnu", "CYGWIN_NT-10.0-26100", true)]
        [InlineData("linux-gnu", "Linux", false)]
        [InlineData("msys", "Linux", true)]
        public void ConElBashDeWindows_NoEjecutaNadaYLoDice(string ostype, string? uname, bool isWindows)
        {
            // Arrange
            _ = Directory.CreateDirectory(_raiz);
            string efecto = Path.Combine(_raiz, $"efecto_{ostype}_{uname}");
            string comando = ConstructorComandoExec.Construir($"touch '{efecto}'; echo hecho", null, TimeSpan.FromSeconds(30), Nonce, null, isConEntrada: false);
            string path = "/usr/local/bin:/usr/bin:/bin";
            if (uname is not null)
            {
                string falsos = Directory.CreateDirectory(Path.Combine(_raiz, $"uname_{uname}")).FullName;
                string programa = Path.Combine(falsos, "uname");
                File.WriteAllText(programa, $"#!/bin/sh\necho '{uname}'\n");
                ArchivoEjecutable.Reinstalar(programa, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                path = falsos + ":" + path;
            }

            // Act
            (int codigo, string salida, string errores, _) = Ejecutar($"export OSTYPE={ostype}; {comando}", path, TimeSpan.FromSeconds(20));

            // Assert
            _ = File.Exists(efecto).Should().Be(!isWindows);
            _ = ConstructorComandoExec.IsWindows(codigo, System.Text.Encoding.UTF8.GetBytes(salida), System.Text.Encoding.UTF8.GetBytes(errores)).Should().Be(isWindows);
            _ = salida.Should().Be(isWindows ? string.Empty : ConstructorComandoExec.LineaInicio(Nonce) + "hecho\n" + ConstructorComandoExec.LineaFin(Nonce, 0, "hecho\n".Length));
        }

        // WS2: el comando cortado en cada posición, con sh y bash (y zsh y fish si están): ningún corte ejecuta nada.
        [Fact]
        public async Task Truncado_EnCualquierPosicion_NoEjecutaNadaDelScript()
        {
            // Arrange
            _ = Directory.CreateDirectory(_raiz);
            string efecto = Path.Combine(_raiz, "efecto");
            string comando = ConstructorComandoExec.Construir(CortesComandoExec.Script(efecto), null, TimeSpan.FromSeconds(30));
            CortesComandoExec.ShellCortes[] shells = [.. ShellsDeLogin.Where(s => File.Exists(s.Ruta))];
            ProcessStartInfo inicio = new("/usr/bin/bash", ["-c", CortesComandoExec.Conductor, "ns", comando, efecto, .. shells.Select(s => s.Argumento)]) { RedirectStandardOutput = true, RedirectStandardError = true };

            // Act
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = await proceso.StandardOutput.ReadToEndAsync();
            await proceso.WaitForExitAsync();

            // Assert
            _ = proceso.ExitCode.Should().Be(0, await errores);
            CortesComandoExec.Comprobar(comando, CortesComandoExec.Leer(salida), shells);
        }

        [Fact]
        public async Task SinTimeout_ElWatchdogMataElGrupoDelScriptAunqueIgnoreTermYDevuelve124()
        {
            // Arrange
            long hijo = 600_000 + Random.Shared.Next(100_000);
            long principal = hijo + 100_000;
            using ProcesosAnotados anotados = new();
            string comando = ConstructorComandoExec.Construir($"{anotados.AnotarGrupo}sleep {hijo} & trap '' TERM; sleep {principal}; wait", null, TimeSpan.FromSeconds(1));

            try
            {
                // Act
                (int codigo, _, _, TimeSpan duracion) = Ejecutar(comando, _sinTimeout, TimeSpan.FromSeconds(20));
                string vivos = await CanalesExecIntegracionTests.EsperarSinProcesosSleepAsync(hijo, principal);

                // Assert: TERM al grupo al vencer el plazo y KILL 2 s después.
                _ = codigo.Should().Be(124);
                _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(10));
                _ = vivos.Should().BeEmpty();
            }
            finally
            {
                anotados.Matar();
            }
        }

        [Fact]
        public void ConPathDeLogin_ElScriptYLaBusquedaDeTimeoutLoUsan()
        {
            // Arrange: el PATH del canal (el del proceso) tiene 'timeout'; el del login, un programa propio y no 'timeout'.
            string login = Directory.CreateDirectory(Path.Combine(_raiz, "login")).FullName;
            string sonda = Path.Combine(login, "ns_sonda_path");
            File.WriteAllText(sonda, "#!/usr/bin/bash\necho sonda\n");
            ArchivoEjecutable.Reinstalar(sonda, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string comando = ConstructorComandoExec.Construir("ns_sonda_path; command -v timeout || echo sin-timeout; echo \"$PATH\"", null, TimeSpan.FromSeconds(30), Nonce, $"{login}:{_sinTimeout}", isConEntrada: false);

            // Act
            (int codigo, string salida, _, _) = Ejecutar(comando, Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin", TimeSpan.FromSeconds(20));

            // Assert
            _ = codigo.Should().Be(0);
            _ = salida.Should().Be($"{ConstructorComandoExec.LineaInicio(Nonce)}sonda\nsin-timeout\n{login}:{_sinTimeout}\n{ConstructorComandoExec.LineaFin(Nonce, 0, $"sonda\nsin-timeout\n{login}:{_sinTimeout}\n".Length)}");
        }

        // Otro proceso con la misma salida (un trabajo en segundo plano de ~/.bashrc) escribe en ella
        // mientras corre el script. La línea de fin lleva los bytes que escribió el script, no los del otro: SesionShell ve que no
        // cuadran. Con 'timeout' y sin él (watchdog), con el código del script.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void OtroProcesoEscribeMientrasCorre_LaLineaDeFinSoloCuentaLoDelScript(bool isConTimeout)
        {
            // Arrange
            string path = isConTimeout ? Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin" : _sinTimeout;
            string comando = "( sleep 0.2; echo durante-FALSO ) & " + ConstructorComandoExec.Construir("echo a; sleep 1; echo b; exit 3", null, TimeSpan.FromSeconds(30), Nonce, null, isConEntrada: false) + "; c=$?; wait; exit $c";

            // Act
            (int codigo, string salida, _, _) = Ejecutar(comando, path, TimeSpan.FromSeconds(20));

            // Assert
            _ = codigo.Should().Be(3);
            _ = salida.Should().Be(ConstructorComandoExec.LineaInicio(Nonce) + "a\ndurante-FALSO\nb\n" + ConstructorComandoExec.LineaFin(Nonce, 3, "a\nb\n".Length));
        }

        // Un perfil que exporta SHELLOPTS y BASHOPTS ('set -k', 'shopt -s nullglob') no cambia la
        // semántica del script: 'echo a=1 b' sigue escribiendo 'a=1 b' y un patrón sin coincidencias se queda como está.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void OpcionesDelPerfilExportadas_NoAlcanzanAlScript(bool isConTimeout)
        {
            // Arrange
            _ = Directory.CreateDirectory(_raiz);
            string path = isConTimeout ? Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin" : _sinTimeout;
            string comando = "set -k; shopt -s nullglob; export SHELLOPTS BASHOPTS; " + ConstructorComandoExec.Construir("echo a=1 b; echo ninguno*", _raiz, TimeSpan.FromSeconds(30), Nonce, null, isConEntrada: false);

            // Act
            (int codigo, string salida, _, _) = Ejecutar(comando, path, TimeSpan.FromSeconds(20));

            // Assert
            _ = codigo.Should().Be(0);
            _ = salida.Should().Be(ConstructorComandoExec.LineaInicio(Nonce) + "a=1 b\nninguno*\n" + ConstructorComandoExec.LineaFin(Nonce, 0, "a=1 b\nninguno*\n".Length));
        }

        // Con stdout cerrado (un perfil con 'exec >&-') el programa no arranca el contador y termina enseguida con el código del
        // script, que se ejecuta; la línea de fin de stderr llega. Con el contador arrancado sobre el descriptor 1 libre se quedaba
        // esperando el recuento para siempre.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ConStdoutCerrado_TerminaConElCodigoDelScript(bool isConTimeout)
        {
            // Arrange
            _ = Directory.CreateDirectory(_raiz);
            string efecto = Path.Combine(_raiz, "efecto");
            string path = isConTimeout ? Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin" : _sinTimeout;
            string comando = ConstructorComandoExec.Construir($"touch '{efecto}'; exit 5", null, TimeSpan.FromSeconds(30), Nonce, null, isConEntrada: false) + " >&-";

            // Act
            (int codigo, _, string errores, TimeSpan duracion) = Ejecutar(comando, path, TimeSpan.FromSeconds(20));

            // Assert
            _ = codigo.Should().Be(5);
            _ = File.Exists(efecto).Should().BeTrue();
            _ = errores.Should().Be(ConstructorComandoExec.LineaErrores(Nonce) + ConstructorComandoExec.LineaFinErrores(Nonce));
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(10));
        }

        // Cualquier combinación de entrada, salida y errores cerrados por el perfil, en las dos vías (con /dev/null en la entrada y
        // con la del canal): el script se ejecuta con su código y, si la salida está abierta, la línea de fin lleva sus bytes. Con
        // la entrada y los errores cerrados a la vez, las tuberías del contador caían en el 0 y el 2 y el recuento se perdía.
        [Theory]
        [InlineData("<&-", false)]
        [InlineData("2>&-", false)]
        [InlineData("<&- 2>&-", false)]
        [InlineData("<&- >&- 2>&-", false)]
        [InlineData("<&-", true)]
        [InlineData("2>&-", true)]
        [InlineData("<&- 2>&-", true)]
        [InlineData("<&- >&-", true)]
        [InlineData("<&- >&- 2>&-", true)]
        public void ConDescriptoresCerrados_ElScriptCorreYLaLineaDeFinLlevaSusBytes(string cerrados, bool isConEntrada)
        {
            // Arrange
            _ = Directory.CreateDirectory(_raiz);
            string efecto = Path.Combine(_raiz, "efecto");
            string comando = ConstructorComandoExec.Construir($"touch '{efecto}'; echo hecho; exit 4", null, TimeSpan.FromSeconds(30), Nonce, null, isConEntrada);
            comando = (isConEntrada ? comando : comando[..comando.LastIndexOf(" </dev/null", StringComparison.Ordinal)]) + " " + cerrados;

            // Act
            (int codigo, string salida, _, TimeSpan duracion) = Ejecutar(comando, Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin", TimeSpan.FromSeconds(20));

            // Assert
            _ = codigo.Should().Be(4);
            _ = File.Exists(efecto).Should().BeTrue();
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(10));
            _ = salida.Should().Be(cerrados.Split(' ').Contains(">&-") ? "" : ConstructorComandoExec.LineaInicio(Nonce) + "hecho\n" + ConstructorComandoExec.LineaFin(Nonce, 4, "hecho\n".Length));
        }

        // Con un límite de descriptores bajo en el perfil ('ulimit -n N'), el programa nunca se
        // queda esperando: termina enseguida con el código del script y, si no pudo arrancar el contador, la línea de fin lleva
        // '-' (SesionShell da el error que nombra el límite); desde 9 cuenta (medido con bash 5.3: el contador necesita la copia de
        // la salida, las 4 de sus tuberías y uno libre). Con 11, antes se quedaba esperando el recuento para siempre.
        [Theory]
        [InlineData(7, true)]
        [InlineData(8, true)]
        [InlineData(9, true)]
        [InlineData(10, true)]
        [InlineData(11, true)]
        [InlineData(12, true)]
        [InlineData(13, true)]
        [InlineData(14, true)]
        [InlineData(15, true)]
        [InlineData(16, true)]
        [InlineData(8, false)]
        [InlineData(9, false)]
        [InlineData(11, false)]
        [InlineData(12, false)]
        public void ConLimiteDeDescriptoresBajo_NuncaSeQuedaEsperando(int limite, bool isConTimeout)
        {
            // Arrange: sin los descriptores que deja heredar el proceso de las pruebas (en la suite, uno de dotnet).
            string path = isConTimeout ? Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin" : _sinTimeout;
            const string CerrarHeredados = "for f in /proc/$$/fd/*; do n=${f##*/}; [ \"$n\" -gt 2 ] && eval \"exec $n>&-\" 2>/dev/null; done; ";
            string comando = $"{CerrarHeredados}ulimit -n {limite}; " + ConstructorComandoExec.Construir("seq 1 3; exit 3", null, TimeSpan.FromSeconds(30), Nonce, null, isConEntrada: false);

            // Act
            (int codigo, string salida, string errores, TimeSpan duracion) = Ejecutar(comando, path, TimeSpan.FromSeconds(20));

            // Assert
            string datos = ConstructorComandoExec.LineaInicio(Nonce) + "1\n2\n3\n";
            string sinRecuento = datos + ConstructorComandoExec.LineaFin(Nonce, 3, 0).Replace(":0\n", ":-\n", StringComparison.Ordinal);
            _ = codigo.Should().Be(3, errores);
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(10));
            _ = salida.Should().Be(limite >= 9 ? datos + ConstructorComandoExec.LineaFin(Nonce, 3, 6) : sinRecuento, errores);
            _ = errores.Should().Be(ConstructorComandoExec.LineaErrores(Nonce) + ConstructorComandoExec.LineaFinErrores(Nonce));
        }

        // Con los descriptores del 4 al 9 heredados abiertos y un límite de 11 a 16, la copia
        // de la salida cae en el 10 o más y la comprobación de que quedan 5 libres (antes solo con la copia por debajo del 10)
        // se saltaba: el script corría con la entrada cerrada. Ahora el script ve siempre su entrada (/dev/null) y la línea de
        // fin lleva el recuento si quedan 5 libres (aquí, el 3 y del 11 al 14: desde 15) o '-' si no.
        [Theory]
        [InlineData(11, true)]
        [InlineData(12, true)]
        [InlineData(13, true)]
        [InlineData(14, true)]
        [InlineData(15, true)]
        [InlineData(16, true)]
        [InlineData(12, false)]
        [InlineData(13, false)]
        [InlineData(16, false)]
        public void DelCuatroAlNueveHeredadosYLimiteBajo_ElScriptVeSuEntrada(int limite, bool isConTimeout)
        {
            // Arrange
            string path = isConTimeout ? Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin" : _sinTimeout;
            const string CerrarHeredados = "for f in /proc/$$/fd/*; do n=${f##*/}; [ \"$n\" -gt 2 ] && eval \"exec $n>&-\" 2>/dev/null; done; ";
            string comando = $"{CerrarHeredados}exec 4</dev/null 5</dev/null 6</dev/null 7</dev/null 8</dev/null 9</dev/null; ulimit -n {limite}; " + ConstructorComandoExec.Construir("[ -e /dev/fd/0 ] && echo entrada || echo sin-entrada; exit 3", null, TimeSpan.FromSeconds(30), Nonce, null, isConEntrada: false);

            // Act
            (int codigo, string salida, string errores, TimeSpan duracion) = Ejecutar(comando, path, TimeSpan.FromSeconds(20));

            // Assert
            string datos = ConstructorComandoExec.LineaInicio(Nonce) + "entrada\n";
            string conRecuento = datos + ConstructorComandoExec.LineaFin(Nonce, 3, 8);
            string sinRecuento = conRecuento.Replace(":8\n", ":-\n", StringComparison.Ordinal);
            _ = codigo.Should().Be(3, errores);
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(10));
            _ = salida.Should().Be(limite >= 15 ? conRecuento : sinRecuento, errores);
        }

        // Al vencer el plazo, un huérfano que sale del grupo del script (como los que deja el
        // 'timeout' de busybox, que no mata el grupo; aquí con setsid) y conserva su stdout ya no retiene al programa esperando el
        // recuento: termina enseguida con 124 y la línea de fin lleva '-'. Antes esperaba a que el huérfano terminara.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void PlazoVencidoConUnHuerfanoQueConservaLaSalida_NoEsperaElRecuento(bool isConTimeout)
        {
            // Arrange: el huérfano termina solo a los 15 s; su stderr va a /dev/null para que solo retenga la salida (con el stderr del
            // canal lo retendría también sin el contador).
            string path = isConTimeout ? Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin" : _sinTimeout;
            string comando = ConstructorComandoExec.Construir("echo antes; setsid sleep 15 2>/dev/null & sleep 60", null, TimeSpan.FromSeconds(1), Nonce, null, isConEntrada: false);

            // Act
            (int codigo, string salida, _, TimeSpan duracion) = Ejecutar(comando, path, TimeSpan.FromSeconds(20));

            // Assert
            _ = codigo.Should().Be(124);
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(10));
            _ = salida.Should().Be(ConstructorComandoExec.LineaInicio(Nonce) + "antes\n" + ConstructorComandoExec.LineaFin(Nonce, 124, 0).Replace(":0\n", ":-\n", StringComparison.Ordinal));
        }

        // Los descriptores que herede del shell de login (aquí el 7 y el 8) le llegan al script igual
        // que sin el contador; antes los cerraba (la copia en el 7 y las sondas en el 8).
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void DescriptoresHeredadosDelShellDeLogin_LleganAlScript(bool isConTimeout)
        {
            // Arrange
            string path = isConTimeout ? Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin" : _sinTimeout;
            const string CerrarHeredados = "for f in /proc/$$/fd/*; do n=${f##*/}; [ \"$n\" -gt 2 ] && eval \"exec $n>&-\" 2>/dev/null; done; ";
            string comando = CerrarHeredados + "exec 7</dev/null 8</dev/null; " + ConstructorComandoExec.Construir("ls /proc/$$/fd; true", null, TimeSpan.FromSeconds(30), Nonce, null, isConEntrada: false);

            // Act
            (int codigo, string salida, _, _) = Ejecutar(comando, path, TimeSpan.FromSeconds(20));

            // Assert
            _ = codigo.Should().Be(0);
            _ = salida.Should().Be(ConstructorComandoExec.LineaInicio(Nonce) + "0\n1\n2\n7\n8\n" + ConstructorComandoExec.LineaFin(Nonce, 0, "0\n1\n2\n7\n8\n".Length));
        }

        // Con 'set -a' exportado por el perfil, las variables del programa no llegan al entorno del
        // script.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AllexportDelPerfil_LasVariablesDelProgramaNoLleganAlScript(bool isConTimeout)
        {
            // Arrange
            string path = isConTimeout ? Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin" : _sinTimeout;
            string comando = "set -a; export SHELLOPTS; " + ConstructorComandoExec.Construir("env | grep -cE '^(s|k|a|c0|cp|o0|o1|z|e|r|l|f|n|rc|vencido|p|w)='", null, TimeSpan.FromSeconds(30), Nonce, null, isConEntrada: false);

            // Act
            (_, string salida, _, _) = Ejecutar(comando, path, TimeSpan.FromSeconds(20));

            // Assert
            _ = salida.Should().Be(ConstructorComandoExec.LineaInicio(Nonce) + "0\n" + ConstructorComandoExec.LineaFin(Nonce, 1, 2));
        }

        // El script no hereda los descriptores del contador (ni la salida del canal en el 7): solo 0, 1 y 2.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ElScriptSoloHeredaSusTresSalidas(bool isConTimeout)
        {
            // Arrange: el 'true' del final evita que bash haga exec de 'ls' (que listaría sus propios descriptores). Antes del programa
            // se cierran los descriptores de más de 2 que el proceso de las pruebas deja heredar (en la suite completa, uno de dotnet).
            string path = isConTimeout ? Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin" : _sinTimeout;
            const string CerrarHeredados = "for f in /proc/$$/fd/*; do n=${f##*/}; [ \"$n\" -gt 2 ] && eval \"exec $n>&-\" 2>/dev/null; done; ";

            // Act
            (int codigo, string salida, _, _) = Ejecutar(CerrarHeredados + ConstructorComandoExec.Construir("ls /proc/$$/fd; true", null, TimeSpan.FromSeconds(30), Nonce, null, isConEntrada: false), path, TimeSpan.FromSeconds(20));

            // Assert
            _ = codigo.Should().Be(0);
            _ = salida.Should().Be(ConstructorComandoExec.LineaInicio(Nonce) + "0\n1\n2\n" + ConstructorComandoExec.LineaFin(Nonce, 0, "0\n1\n2\n".Length));
        }

        [Fact]
        public async Task SinTimeout_UnScriptRapidoNoDejaElWatchdogVivo()
        {
            // Arrange: el plazo (único) es lo que duerme el watchdog. Si sobreviviera (la prueba fallaría), termina solo al
            // vencer: el watchdog no lo lanza el script de la prueba y no hay pid propio que anotar para matarlo.
            int plazo = 5_000 + Random.Shared.Next(1_000);

            // Act
            (int codigo, string salida, _, TimeSpan duracion) = Ejecutar(ConstructorComandoExec.Construir("echo rapido", null, TimeSpan.FromSeconds(plazo), Nonce, null, isConEntrada: false), _sinTimeout, TimeSpan.FromSeconds(20));
            string vivos = await CanalesExecIntegracionTests.EsperarSinProcesosSleepAsync(plazo, plazo);

            // Assert
            _ = codigo.Should().Be(0);
            _ = salida.Should().Be(ConstructorComandoExec.LineaInicio(Nonce) + "rapido\n" + ConstructorComandoExec.LineaFin(Nonce, 0, "rapido\n".Length));
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(5));
            _ = vivos.Should().BeEmpty();
        }
    }
}

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // Quién cuenta como lector del terminal de la sesión (ConstructorComando.ScriptOtroLector), con el bash, el terminal y los procesos de un
    // sshd propio. Contar a quien no lee cierra un shell sano con lo que tenga en marcha; no ver a quien lee le da lo que escriba native_ssh.
    // Qué se hace con la respuesta, en SesionShellTests; el camino entero, en CancelarSinContestarTests y, en las siete distribuciones, en
    // ContenedorSudoTests.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class OtroLectorDelTerminalTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const int Nadie = 0;
        private const int NoSeSabe = 1;

        // El núcleo que se imita: el de esta máquina; uno que da un 0 de quien espera los datos o a un hijo, pero no de quien espera su turno (medido en
        // 4.18); uno que lo da de cualquiera que espere (medido en 5.10), y uno que llama n_tty_read a las dos esperas, con otro nombre para la de un socket, la
        // de un inotify y la de quien escribe en un terminal lleno (los de NoLeen), y lo dice también de quien no se deja mirar (medido en 3.10).
        private const string Normal = "";
        private const string AMedias = "wait_woken|do_wait";
        private const string Mudo = "*_*";
        private const string Antiguo = "wait_woken) [[ $(ls -l $h/fd)$(< $h/cmdline) == *@(socket:|inotify|%4000s)* ]] || e=n_tty_read ;; 0) [[ ! $h || -e $h/cwd ]] || e=n_tty_read ;; nada";

        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;
        private HerramientasSsh? _herramientas;
        private IdentidadShell _identidad;

        // Lo que escribió la última mirada: nada, salvo lo que le pida la prueba.
        private string _escrito = "";

        private string Destino => _sshd!.Sshd.Destino.Clave;

        public async Task InitializeAsync()
        {
            _sshd = new SshdPropio(string.Empty);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
            string[] ids = (await _herramientas.EjecutarAsync(Destino, "echo $$ $PPID $__NS_TESTIGO", 20, 20).ComoComando()).Salida.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
            _identidad = new IdentidadShell(int.Parse(ids[0], CultureInfo.InvariantCulture), int.Parse(ids[1], CultureInfo.InvariantCulture), Guid.ParseExact(ids[2], "N"));
        }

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
            }
        }

        // Deja 'orden' en segundo plano, hasta que escribe PUESTO. El terminal lo lee entonces la cola de esa orden, como tras interrumpirla.
        private async Task DejarAsync(string orden)
        {
            ResultadoComando r = await _herramientas!.EjecutarAsync(Destino, orden.Replace("PUERTO", _sshd!.Sshd.Puerto.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) + " until [ -e \"$HOME/puesto\" ]; do sleep 0.02; done; rm -f \"$HOME/puesto\"", 20, 20).ComoComando();
            _ = r.CodigoSalida.Should().Be(0, r.Salida + r.Aviso);
        }

        // En centésimas. deLaOrden: lo que cuenta como suyo, hacia atrás desde que acabó; 0, nada de lo que se dejó.
        private async Task<(int? Codigo, TimeSpan Duracion)> MirarAsync(IdentidadShell? identidad = null, int hasta = 10, int dudas = 10, int deLaOrden = 0, string delante = "", string nucleo = Normal)
        {
            if (nucleo != Normal)
                delante += $"read() {{ builtin read \"$@\"; local r=$?; [[ ${{!#}} == e ]] && case $e in {nucleo}) e=0 ;; esac; return $r; }}\n";
            long desde = Stopwatch.GetTimestamp();
            ResultadoCanalExec r = await _gestor!.EjecutarExecAsync(Destino, delante + ConstructorComando.ScriptOtroLector(identidad ?? _identidad, hasta, dudas, deLaOrden), EsperasPrueba.LimiteShell, CancellationToken.None);
            TimeSpan duracion = Stopwatch.GetElapsedTime(desde);
            _escrito = Encoding.UTF8.GetString(r.Salida.Span);
            salida.WriteLine($"código {r.CodigoSalida} en {duracion.TotalMilliseconds:0} ms {_escrito}");
            return (r.CodigoSalida, duracion);
        }

        // Cada orden, en los cuatro núcleos: vale la misma regla.
        private static TheoryData<string, string> EnLosCuatro(params string[] ordenes)
        {
            TheoryData<string, string> casos = [];
            foreach (string orden in ordenes)
                foreach (string nucleo in (string[])[Normal, AMedias, Mudo, Antiguo])
                    casos.Add(orden, nucleo);
            return casos;
        }

        public static TheoryData<string, string> NoLeen() => EnLosCuatro(
            "sleep 300 & bash -c ': >~/puesto; sleep 300; :' &",
            "sleep 300 | bash -c ': >~/puesto; read -r x' &",
            "sleep 300 & bash -c 'exec 3<>/dev/tcp/127.0.0.1/PUERTO; read -r -u 3 x; : >~/puesto; read -r -u 3 x; read -r -u 3 x' &",
            "sleep 300 & bash -c 'exec 0<>/dev/tcp/127.0.0.1/PUERTO; read -r x; : >~/puesto; read -r x; read -r x' &",
            "sleep 300 & bash -c 'exec 3<>/dev/ptmx; : >~/puesto; read -r -u 3 x' &",
            "sleep 300 & bash -c 'exec 3<>/dev/ptmx; ( read -r -u 3 x ) & ( read -r -u 3 x ) & : >~/puesto; wait' &",
            "sleep 300 & python3 -c 'import ctypes, os; c = ctypes.CDLL(None); f = c.inotify_init(); c.inotify_add_watch(f, b\"/\", 256); open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); os.read(f, 1)' &",
            "sleep 300 & bash -c ': >~/puesto; while :; do printf %4000s; done' &");

        public static TheoryData<string, string> Leen() => EnLosCuatro(
            "bash -c ': >~/puesto; read -r x' </dev/tty &",
            "bash -c ': >~/puesto; read -r x' <\"$(tty)\" &",
            "bash -c 'exec 7</dev/tty; : >~/puesto; read -r -u 7 x' >/dev/null 2>&1 &",
            "python3 -c 'import os, threading; t = os.open(\"/dev/tty\", os.O_RDONLY); h = threading.Thread(target=os.read, args=(t, 1)); h.start(); open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); h.join()' &");

        public static TheoryData<string, string> DeFondo() => EnLosCuatro(
            "bash -c ': >~/puesto; sleep 300; :' &",
            "python3 -c 'import os, signal, time; h = os.fork(); h or (signal.signal(signal.SIGINT, signal.SIG_DFL), os._exit(0)); os.waitid(os.P_PID, h, os.WEXITED | os.WNOWAIT); open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); time.sleep(300)' &");

        // Se ponen a leer cuando la cola ya lee, y de ninguno se ve en qué espera: uno que no se deja mirar, como el de otro usuario (sudo); uno en otra sesión, que
        // es donde los ponen setsid y 'su -c'; uno que además no se deja mirar, como el de 'sudo su -c'; y uno que, mientras espera, se queda en otro grupo del
        // terminal, como con 'set -m'.
        public static TheoryData<string, string> EsperanDetras() => EnLosCuatro(
            "python3 -c 'import ctypes, os, time; h = os.environ[\"HOME\"]; t = os.open(\"/dev/tty\", os.O_RDONLY); ctypes.CDLL(None).prctl(4, 0, 0, 0, 0); open(h + \"/puesto\", \"w\").close(); time.sleep(0.6); open(h + \"/leyendo\", \"w\").close(); os.read(t, 1)' &",
            "setsid bash -c ': >~/puesto; sleep 0.6; : >~/leyendo; read -r x' <\"$(tty)\" &",
            "setsid python3 -c 'import ctypes, os, time; h = os.environ[\"HOME\"]; ctypes.CDLL(None).prctl(4, 0, 0, 0, 0); open(h + \"/puesto\", \"w\").close(); time.sleep(0.6); open(h + \"/leyendo\", \"w\").close(); os.read(0, 1)' <\"$(tty)\" &",
            "python3 -c 'import os, threading, time; h = os.environ[\"HOME\"]; t = os.open(\"/dev/tty\", os.O_RDONLY); open(h + \"/puesto\", \"w\").close(); time.sleep(0.6); x = threading.Thread(target=os.read, args=(t, 1)); x.start(); time.sleep(0.1); os.setpgid(0, 0); open(h + \"/leyendo\", \"w\").close(); x.join()' &",
            "python3 -c 'import ctypes, os, threading, time; h = os.environ[\"HOME\"]; t = os.open(\"/dev/tty\", os.O_RDONLY); ctypes.CDLL(None).prctl(4, 0, 0, 0, 0); open(h + \"/puesto\", \"w\").close(); time.sleep(0.6); x = threading.Thread(target=os.read, args=(t, 1)); x.start(); time.sleep(0.1); os.setpgid(0, 0); open(h + \"/leyendo\", \"w\").close(); x.join()' &");

        // Tienen el terminal abierto (el segundo de 'a & b &' lo conserva en el descriptor 0) y ninguno lo lee. Los demás esperan en la
        // misma función del núcleo que quien lo lee, solo: un socket, otro terminal (también dos a la vez), un inotify y un terminal lleno. Si los hubiera dejado la
        // orden que se interrumpe, podrían leerlo, salvo el que tiene un socket en el 0.
        [Theory]
        [MemberData(nameof(NoLeen))]
        public async Task LoQueNoLeeElTerminal_NoCuenta(string orden, string nucleo)
        {
            // Arrange
            await DejarAsync(orden);

            // Act
            List<int?> codigos = [];
            for (int i = 0; i < 6; i++)
                codigos.Add((await MirarAsync(nucleo: nucleo)).Codigo);
            int? deLaOrden = (await MirarAsync(deLaOrden: int.MaxValue, nucleo: nucleo)).Codigo;

            // Assert
            _ = codigos.Should().AllBeEquivalentTo((int?)Nadie);
            _ = deLaOrden.Should().Be(orden.Contains("exec 0<>", StringComparison.Ordinal) ? Nadie : ConstructorComando.CodigoPuedeLeer);
        }

        // Por el descriptor 0 o por otro, abierto como /dev/tty o por su nombre, y desde un hilo que no es el principal.
        [Theory]
        [MemberData(nameof(Leen))]
        public async Task QuienLeeElTerminal_Cuenta(string orden, string nucleo)
        {
            // Arrange
            await DejarAsync(orden);

            // Act
            (int? una, TimeSpan duracion) = await MirarAsync(nucleo: nucleo);
            (int? varias, TimeSpan duracionVarias) = await MirarAsync(hasta: 120, nucleo: nucleo);

            // Assert
            _ = (una, varias).Should().Be((ConstructorComando.CodigoOtroLector, ConstructorComando.CodigoOtroLector));
            _ = (duracionVarias - duracion).Should().BeGreaterThan(TimeSpan.FromMilliseconds(700), "se le espera 1,2 s, y a la otra mirada, 0,1");
        }

        // De quien espera detrás de la cola no hace falta saber quién es: se le hace a ella soltar el turno, y se lo queda él. Donde no se ve quién lo tiene, se le ve
        // esperar a él; en otra sesión, si es de la orden.
        [Theory]
        [MemberData(nameof(EsperanDetras))]
        public async Task QuienEsperaDetrasDeLaCola_Cuenta(string orden, string nucleo)
        {
            // Arrange
            await DejarAsync(orden);
            await EsperarALeerAsync();

            // Act
            (int? codigo, _) = await MirarAsync(deLaOrden: nucleo == Antiguo ? int.MaxValue : 0, nucleo: nucleo);

            // Assert
            _ = codigo.Should().Be(ConstructorComando.CodigoOtroLector);
        }

        // También si delante hay dos de los nuestros.
        [Fact]
        public async Task QuienEsperaDetrasDeDosDeLosNuestros_Cuenta()
        {
            // Arrange
            await DejarAsync($"bash -c ': >~/puesto; read -r x' {_identidad.Testigo:N} </dev/tty &");
            await DejarAsync("setsid bash -c ': >~/puesto; sleep 0.6; : >~/leyendo; read -r x' <\"$(tty)\" &");
            await EsperarALeerAsync();

            // Act
            (int? codigo, _) = await MirarAsync();

            // Assert
            _ = codigo.Should().Be(ConstructorComando.CodigoOtroLector);
        }

        // Lo que la orden dejó vivo fuera de este terminal ('su -c' y setsid le dan otra sesión) puede leerlo si lo tiene abierto, y no en el 1 ni en el 2, que son para
        // escribir; o si no se deja mirar, que no se sabe. Queda dicho, y nunca cuenta como quien lee. Lo de una orden anterior, no. Tenerlo abierto vale también si
        // se abrió como /dev/tty: en otra sesión ya no se puede abrir así, pero el descriptor se hereda. Un minuto, y no más: al cerrarse el
        // terminal no les llega el SIGHUP, y siguen vivos después de la prueba.
        [Theory]
        [InlineData("setsid bash -c ': >~/puesto; sleep 60; :' <\"$(tty)\" &", int.MaxValue, ConstructorComando.CodigoPuedeLeer)]
        [InlineData("setsid bash -c ': >~/puesto; sleep 60; :' 7<\"$(tty)\" >/dev/null 2>&1 &", int.MaxValue, ConstructorComando.CodigoPuedeLeer)]
        [InlineData("setsid bash -c ': >~/puesto; sleep 60; :' </dev/tty &", int.MaxValue, ConstructorComando.CodigoPuedeLeer)]
        [InlineData("exec 7<>/dev/tty; setsid bash -c ': >~/puesto; sleep 60; :' >/dev/null 2>&1 & exec 7>&-;", int.MaxValue, ConstructorComando.CodigoPuedeLeer)]
        [InlineData("setsid bash -c ': >~/puesto; sleep 60; :' >/dev/tty 2>&1 &", int.MaxValue, Nadie)]
        [InlineData("setsid python3 -c 'import ctypes, os, time; ctypes.CDLL(None).prctl(4, 0, 0, 0, 0); open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); time.sleep(60)' &", int.MaxValue, ConstructorComando.CodigoPuedeLeer)]
        [InlineData("setsid bash -c ': >~/puesto; sleep 60; :' &", int.MaxValue, Nadie)]
        [InlineData("setsid bash -c ': >~/puesto; sleep 60; :' <\"$(tty)\" &", 0, Nadie)]
        [InlineData("setsid python3 -c 'import ctypes, os, time; ctypes.CDLL(None).prctl(4, 0, 0, 0, 0); open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); time.sleep(60)' &", 0, Nadie)]
        public async Task LoQueLaOrdenDejaEnOtraSesion_PuedeLeerSiTieneElTerminal(string orden, int deLaOrden, int esperado)
        {
            // Arrange
            await DejarAsync(orden);

            // Act
            (int? codigo, _) = await MirarAsync(hasta: 60, dudas: 30, deLaOrden: deLaOrden);

            // Assert
            _ = codigo.Should().Be(esperado);
        }

        // Uno que no se deja mirar solo cuenta si está en el grupo de control de la sesión: el de otro usuario que nace mientras tanto (una tarea de cron, un servicio) no
        // es de la orden. Aquí el suyo parece otro.
        [Fact]
        public async Task LoQueNoSeDejaMirarDeOtroGrupoDeControl_NoEsDeLaOrden()
        {
            // Arrange
            await DejarAsync("setsid python3 -c 'import ctypes, os, time; ctypes.CDLL(None).prctl(4, 0, 0, 0, 0); open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); time.sleep(60)' &");

            // Act
            (int? codigo, _) = await MirarAsync(hasta: 60, dudas: 30, deLaOrden: int.MaxValue, delante: "read() { builtin read \"$@\"; local r=$?; [[ ${!#} == c && $c ]] && c+=otro; return $r; }\n");

            // Assert
            _ = codigo.Should().Be(Nadie);
        }

        // Lo que corre por otro canal de la conexión (una lectura, esta misma mirada) no es de la orden, aunque haya empezado después y tenga abierto el terminal.
        [Fact]
        public async Task LoQueCorrePorOtroCanal_NoEsDeLaOrden()
        {
            // Arrange
            using CancellationTokenSource fin = new();
            Task lectura = _gestor!.EjecutarExecAsync(Destino, $"exec 7<>\"$(readlink /proc/{_identidad.Pid}/fd/0)\"; : >~/leyendo; sleep 60", TimeSpan.FromMinutes(2), fin.Token);
            await EsperarALeerAsync();

            // Act
            (int? codigo, _) = await MirarAsync(deLaOrden: int.MaxValue);
            await fin.CancelAsync();
            _ = await FluentActions.Awaiting(() => lectura).Should().ThrowAsync<OperationCanceledException>();

            // Assert
            _ = codigo.Should().Be(Nadie);
        }

        // Hasta que el que deja DejarAsync va a leer.
        private async Task EsperarALeerAsync() =>
            _ = (await _gestor!.EjecutarExecAsync(Destino, "until [ -e ~/leyendo ]; do sleep 0.02; done; sleep 0.1; rm -f ~/leyendo", EsperasPrueba.LimiteShell, CancellationToken.None)).CodigoSalida.Should().Be(0);

        // Lo que bash deja con '&' a secas no cuenta ni siendo de la orden: tiene /dev/null en el descriptor 0, y como ignora SIGINT, el Ctrl+C no lo
        // ha movido de donde estuviera. Tampoco uno que ya ha acabado y al que nadie ha recogido.
        [Theory]
        [MemberData(nameof(DeFondo))]
        public async Task LoQueSeDejaDeFondo_NoCuentaNiSiendoDeLaOrden(string orden, string nucleo)
        {
            // Arrange
            await DejarAsync(orden);

            // Act
            (int? codigo, _) = await MirarAsync(deLaOrden: int.MaxValue, nucleo: nucleo);

            // Assert
            _ = codigo.Should().Be(Nadie);
        }

        // Uno de la orden que aún no lee: si acaba leyendo, se ve, aunque tarde; si no, se le deja de mirar pasado 'dudas'.
        [Theory]
        [InlineData("sleep 300 & bash -c ': >~/puesto; sleep 1.5; read -r x' &", ConstructorComando.CodigoOtroLector)]
        [InlineData("sleep 300 & python3 -c 'import os, threading, time; h = threading.Thread(target=lambda: (time.sleep(1.5), os.read(0, 1))); h.start(); open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); h.join()' &", ConstructorComando.CodigoOtroLector)]
        [InlineData("sleep 300 & bash -c ': >~/puesto; sleep 300; :' &", ConstructorComando.CodigoPuedeLeer)]
        // Sin el terminal en el descriptor 0: lo abre al preguntar. Atrapa SIGINT, así que el Ctrl+C le llega, y puede estar en su manejador.
        [InlineData("python3 -c 'import os, signal, time; signal.signal(signal.SIGINT, lambda *_: None); open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); time.sleep(1.5); os.read(os.open(\"/dev/tty\", os.O_RDONLY), 1)' &", ConstructorComando.CodigoOtroLector)]
        [InlineData("python3 -c 'import os, signal, time; signal.signal(signal.SIGINT, lambda *_: None); open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); time.sleep(300)' &", ConstructorComando.CodigoPuedeLeer)]
        // Ignora SIGINT, como todo lo que se lanza con '&', y tiene el terminal en la entrada con su otro nombre.
        [InlineData("bash -c ': >~/puesto; while :; do sleep 0.2; done' </dev/tty &", ConstructorComando.CodigoPuedeLeer)]
        public async Task QuienPuedeLeerYNoLee_SeSigueMirandoUnRato(string orden, int esperado)
        {
            // Arrange
            await DejarAsync(orden);

            // Act
            (int? codigo, TimeSpan duracion) = await MirarAsync(hasta: 400, dudas: 200, deLaOrden: int.MaxValue);

            // Assert
            _ = codigo.Should().Be(esperado);
            _ = duracion.Should().BeGreaterThan(TimeSpan.FromSeconds(esperado == ConstructorComando.CodigoOtroLector ? 4 : 2));
        }

        // Con espacios en el nombre, que en /proc/<pid>/stat va delante de lo que se mira. Solo la primera mirada parte ese archivo en campos, y no decide hasta
        // 0,15 s después de arrancar la cola: por eso se mira dos veces, y la segunda ya encuentra la cola de antes.
        [Fact]
        public async Task QuienPuedeLeerConEspaciosEnElNombre_SeVe()
        {
            // Arrange
            await DejarAsync("python3 -c 'import ctypes, os, signal, time; ctypes.CDLL(None).prctl(15, b\"npm run dev\", 0, 0, 0); signal.signal(signal.SIGINT, lambda *_: None); open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); time.sleep(300)' &");

            // Act
            (int? primera, _) = await MirarAsync(dudas: 20, deLaOrden: int.MaxValue);
            (int? segunda, _) = await MirarAsync(dudas: 20, deLaOrden: int.MaxValue);

            // Assert
            _ = (primera, segunda).Should().Be((ConstructorComando.CodigoPuedeLeer, ConstructorComando.CodigoPuedeLeer));
        }

        // La mirada que contesta en cuanto ve leer a otro (hasta: 0) no por eso deja de esperar a quien puede leer.
        [Fact]
        public async Task QuienPuedeLeerYNoLee_SeMiraIgualSiNoSeEsperaAQuienLee()
        {
            // Arrange
            await DejarAsync("sleep 300 & bash -c ': >~/puesto; sleep 300; :' &");

            // Act
            (int? codigo, TimeSpan duracion) = await MirarAsync(hasta: 0, dudas: 100, deLaOrden: int.MaxValue);

            // Assert
            _ = codigo.Should().Be(ConstructorComando.CodigoPuedeLeer);
            _ = duracion.Should().BeGreaterThan(TimeSpan.FromSeconds(1));
        }

        // Según cómo se compiló el núcleo, el nombre de la función lleva un añadido. Aquí se lo pone un 'read' de mentira a lo que da /proc.
        [Theory]
        [InlineData(".cold")]
        [InlineData(".isra.0")]
        [InlineData(".llvm.1234567890")]
        public async Task NombreDeLaFuncionConSufijo_SeReconoceIgual(string sufijo)
        {
            // Arrange
            string leer = $"read() {{ builtin read \"$@\"; local r=$?; case ${{!#}} in *[!a-z]*) ;; *) local v=${{!#}}; case ${{!v}} in n_tty_read|wait_woken) printf -v \"$v\" %s \"${{!v}}{sufijo}\" ;; esac ;; esac; return $r; }}\n";

            // Act
            (int? nadie, _) = await MirarAsync(delante: leer);
            await DejarAsync("bash -c ': >~/puesto; read -r x' </dev/tty &");
            (int? otro, _) = await MirarAsync(delante: leer);

            // Assert
            _ = (nadie, otro).Should().Be((Nadie, ConstructorComando.CodigoOtroLector));
        }

        // Uno de la orden que duerme y despierta sin parar sigue contando en todas las vueltas. Su /proc/<pid>/status cambia de largo cada vez que
        // pasa de dormir a correr, y leerlo línea a línea lo daba a veces por uno de fondo: bastaba una vuelta para contestar que no queda nadie.
        [Fact]
        public async Task QuienDuermeYDespiertaSinParar_CuentaEnTodasLasVueltas()
        {
            // Arrange
            await DejarAsync("python3 -c 'import os, signal, time; signal.signal(signal.SIGINT, lambda *_: None); signal.signal(signal.SIGQUIT, signal.SIG_DFL); open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); exec(\"while True:\\n time.sleep(0.0003)\\n for _ in range(3000): pass\")' &");

            // Act
            List<int?> codigos = [];
            for (int i = 0; i < 6; i++)
                codigos.Add((await MirarAsync(hasta: 500, dudas: 400, deLaOrden: int.MaxValue)).Codigo);

            // Assert
            _ = codigos.Should().AllBeEquivalentTo((int?)ConstructorComando.CodigoPuedeLeer);
        }

        // Lo que lanza sin parar un bucle que dejó una orden anterior acaba de arrancar, y no es de la que se cancela: cuenta cuándo arrancó lo que cuelga
        // del bash de la sesión, que es el bucle. Contar el proceso alargaba 1,5 s cada cancelación. Con SIGINT por defecto, como lo deja a esos hijos el
        // bash de varias distribuciones.
        [Fact]
        public async Task LoQueLanzaUnBucleDeUnaOrdenAnterior_NoEsDeLaOrden()
        {
            // Arrange: otra orden después, de un segundo; la cola que lee ahora es la suya.
            await DejarAsync(": >~/puesto; while :; do env --default-signal=INT sleep 0.3; done &");
            _ = await _herramientas!.EjecutarAsync(Destino, "sleep 1", 20, 20).ComoComando();

            // Act: es de la orden lo que arrancó, como mucho, medio segundo antes que esa cola.
            List<int?> codigos = [];
            for (int i = 0; i < 3; i++)
                codigos.Add((await MirarAsync(deLaOrden: 50)).Codigo);

            // Assert
            _ = codigos.Should().AllBeEquivalentTo((int?)Nadie);
        }

        // Donde quien espera los datos y quien espera su turno dan lo mismo, la cola lo da siempre, también cuando no lee nadie más: contarla cerraría todos los shells.
        [Fact]
        public async Task EnUnNucleoQueNoDistingueElTurno_LaColaSolaNoCuenta()
        {
            // Act
            (int? codigo, _) = await MirarAsync(deLaOrden: int.MaxValue, nucleo: Antiguo);

            // Assert
            _ = codigo.Should().Be(Nadie);
        }

        // Ahí basta con esperar así para contar como quien lee, también en otra sesión. Pero no a quien lee otro terminal, el suyo, como lo que corre dentro de un
        // tmux: si no se deja mirar ('sudo tmux'), se sabe por el que tiene. Queda dicho que puede leer, como en los demás núcleos. Un minuto, y no más: tiene los
        // dos extremos de su terminal, así que su lectura no acaba al cerrarse el de la sesión.
        [Theory]
        [InlineData(Normal)]
        [InlineData(Antiguo)]
        public async Task QuienLeeSuPropioTerminalSinDejarseMirar_NoCuentaComoQuienLee(string nucleo)
        {
            // Arrange
            await DejarAsync("setsid python3 -c 'import ctypes, fcntl, os, signal, termios; signal.alarm(60); m, e = os.openpty(); fcntl.ioctl(e, termios.TIOCSCTTY, 0); ctypes.CDLL(None).prctl(4, 0, 0, 0, 0); open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); os.read(e, 1)' &");

            // Act
            (int? codigo, _) = await MirarAsync(hasta: 60, dudas: 30, deLaOrden: int.MaxValue, nucleo: nucleo);

            // Assert
            _ = codigo.Should().Be(ConstructorComando.CodigoPuedeLeer);
        }

        // En uno que da un 0 de los dos, quién tiene el turno se ve tocando el terminal. Si no se puede tocar sin esperar a que salga lo escrito, porque el stty no lo
        // admite, o si el toque no despierta a nadie, no se sabe, lea otro o no. Tampoco si hay uno con el terminal abierto que despierta por su cuenta.
        [Theory]
        [InlineData("", "stty() { [[ $* != *-drain* ]] && command stty \"$@\"; }\n")]
        [InlineData("bash -c ': >~/puesto; read -r x' </dev/tty &", "stty() { [[ $* != *-drain* ]] && command stty \"$@\"; }\n")]
        [InlineData("", "stty() { :; }\n")]
        [InlineData("bash -c ': >~/puesto; read -r x' </dev/tty &", "stty() { :; }\n")]
        [InlineData("python3 -c 'import os, time; open(os.environ[\"HOME\"] + \"/puesto\", \"w\").close(); exec(\"while True: time.sleep(0.004)\")' </dev/tty &", "stty() { sleep 0.01; }\n")]
        public async Task EnUnNucleoMudo_SinVerDespertarANadie_NoSeSabe(string orden, string delante)
        {
            // Arrange
            if (orden.Length > 0)
                await DejarAsync(orden);

            // Act
            (int? codigo, TimeSpan duracion) = await MirarAsync(delante: delante, nucleo: Mudo);

            // Assert
            _ = codigo.Should().Be(NoSeSabe);
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(3));
        }

        // Si el toque no despierta a ninguno de los que había en la primera mirada, se vuelve a ver quiénes hay: aquí, el que lee nace un segundo después.
        [Fact]
        public async Task EnUnNucleoMudo_QuienNaceDespuesDeLaPrimeraMirada_Cuenta()
        {
            // Arrange
            await DejarAsync("bash -c ': >~/puesto; sleep 1; bash -c \"read -r x; :\"; :' </dev/tty &");

            // Act
            (int? codigo, _) = await MirarAsync(hasta: 300, dudas: 300, deLaOrden: int.MaxValue, nucleo: Mudo);

            // Assert
            _ = codigo.Should().Be(ConstructorComando.CodigoOtroLector);
        }

        // La cola puede despertar por otra cosa justo cuando se toca, y no es que tenga el turno: para eso, dos veces seguidas. Aquí, con otro leyendo, la despierta
        // una señal en un toque de cada dos.
        [Fact]
        public async Task EnUnNucleoMudo_UnDespertarQueNoSeRepite_NoEsTenerElTurno()
        {
            // Arrange
            await DejarAsync("bash -c ': >~/puesto; read -r x' </dev/tty &");
            string otraCosa = $"stty() {{ command stty \"$@\"; local r=$? d; (( ++toques % 2 )) && for d in /proc/[0-9]*; do [[ $(tr '\\0' ' ' <$d/cmdline) == *{_identidad.Testigo:N}* ]] && kill -CHLD \"${{d#/proc/}}\"; done; return $r; }}\n";

            // Act
            (int? codigo, _) = await MirarAsync(delante: otraCosa, nucleo: Mudo);

            // Assert
            _ = codigo.Should().Be(NoSeSabe);
        }

        // En los demás núcleos el terminal no se toca, ni aunque lea otro.
        [Theory]
        [InlineData(Normal)]
        [InlineData(AMedias)]
        public async Task EnUnNucleoQueDiceElTurno_NoSeTocaElTerminal(string nucleo)
        {
            // Act
            (int? nadie, _) = await MirarAsync(deLaOrden: int.MaxValue, delante: "stty() { echo TOCA; }\n", nucleo: nucleo);
            string alNoLeerNadie = _escrito;
            await DejarAsync("bash -c ': >~/puesto; read -r x' </dev/tty &");
            (int? otro, _) = await MirarAsync(delante: "stty() { echo TOCA; }\n", nucleo: nucleo);

            // Assert
            _ = (nadie, otro).Should().Be((Nadie, ConstructorComando.CodigoOtroLector));
            _ = (alNoLeerNadie + _escrito).Should().BeEmpty();
        }

        // Si la cola espera su turno y no se llega a saber cómo llama este núcleo a cada espera (aquí, los lectores de prueba no llegan a dormirse), no es que no lea
        // nadie: no se sabe.
        [Fact]
        public async Task SinPoderProbarElNucleo_NoSeSabe()
        {
            // Arrange
            await DejarAsync("bash -c ': >~/puesto; read -r x' </dev/tty &");

            // Act
            (int? codigo, _) = await MirarAsync(delante: "read() { builtin read \"$@\"; local r=$? IFS=' '; [[ ${FUNCNAME[*]} == *' nucleo '* ]] && case ${!#} in e) e=0 ;; s) s=${s/State:?S/State: R} ;; esac; return $r; }\n");

            // Assert
            _ = codigo.Should().Be(NoSeSabe);
        }

        // En uno anterior al 3.19, un lector de prueba que aún no ha llegado a su 'read', con el servidor sin CPU, da un 0 al lado de un n_tty_read, y parece que el
        // núcleo los distingue: la cola sola contaría como quien espera su turno. Vale lo que se ve de los dos en dos vueltas seguidas, y dormidos: tampoco
        // dos iguales con otra en medio en que no dormían. Si no hay dos iguales (aquí, una sí y otra no), no se sabe.
        [Theory]
        [InlineData("(( ++veces == 2 )) && e=0", Nadie)]
        [InlineData("(( ++veces % 2 == 0 && veces < 7 )) && e=0 casi=1", Nadie)]
        [InlineData("(( ++veces == 1 || veces == 4 )) && e=0; (( veces == 3 )) && casi=1", Nadie)]
        [InlineData("(( ++veces % 4 == 3 )) && e=0", NoSeSabe)]
        public async Task UnLectorDePruebaQueAunNoLee_NoEsQueElNucleoDistinga(string tarda, int esperado)
        {
            // Act
            (int? codigo, _) = await MirarAsync(delante: $"read() {{ builtin read \"$@\"; local r=$?; case ${{!#}} in e) [[ $e != wait_woken ]] || e=n_tty_read; [[ ${{FUNCNAME[*]}} == *' nucleo '* ]] && {tarda} ;; s) [[ ! $casi ]] || s=${{s/State:?S/State: R}} casi= ;; esac; return $r; }}\n");

            // Assert
            _ = codigo.Should().Be(esperado);
        }

        // De los dos lectores de prueba tiene el turno el que llega antes a su 'read', que no siempre es el que se lanzó antes: aquí, el segundo.
        [Fact]
        public async Task ElSegundoLectorDePruebaLlegaAntes_ElNucleoSeDistingueIgual()
        {
            // Arrange
            const string Tarda = "read() { [[ ${FUNCNAME[1]} == nucleo && $BASHPID != $$ && ! $a ]] && command sleep 0.005; builtin read \"$@\"; local r=$?; [[ ${!#} == e ]] && case $e in " + AMedias + ") e=0 ;; esac; return $r; }\n";

            // Act
            (int? nadie, _) = await MirarAsync(delante: Tarda);
            await DejarAsync("bash -c ': >~/puesto; read -r x' </dev/tty &");
            (int? otro, _) = await MirarAsync(delante: Tarda);

            // Assert
            _ = (nadie, otro).Should().Be((Nadie, ConstructorComando.CodigoOtroLector));
        }

        // La cola dormida puede dar un 0 suelto también en un núcleo que dice en qué espera (medido en 7.3). No dice nada: se la vuelve a leer. Aquí lo da una vez de
        // cada dos.
        [Theory]
        [InlineData("", Nadie)]
        [InlineData("bash -c ': >~/puesto; read -r x' </dev/tty &", ConstructorComando.CodigoOtroLector)]
        public async Task UnCeroSueltoDeLaCola_SeVuelveALeer(string orden, int esperado)
        {
            // Arrange
            if (orden.Length > 0)
                await DejarAsync(orden);

            // Act
            (int? codigo, _) = await MirarAsync(delante: "read() { builtin read \"$@\"; local r=$?; [[ ${!#} == e && ${FUNCNAME[*]} == *' turno '* && ${FUNCNAME[*]} != *' nucleo '* ]] && (( ++veces % 2 )) && e=0; return $r; }\n");

            // Assert
            _ = codigo.Should().Be(esperado);
        }

        // Un 0 es también lo que se ve de quien está en marcha. Donde es además lo de quien espera los datos, vale solo si no ha corrido mientras se le miraba: aquí,
        // la cola espera su turno y acaba de despertar cuando se la mira, la primera vez o todas.
        [Theory]
        [InlineData("! $ya", ConstructorComando.CodigoOtroLector)]
        [InlineData("-n si", NoSeSabe)]
        public async Task SiLaColaCorreMientrasSeLaMira_NoEsQueTengaElTurno(string cuando, int esperado)
        {
            // Arrange
            await DejarAsync("bash -c ': >~/puesto; read -r x' </dev/tty &");
            string despertarla = $"read() {{ builtin read \"$@\"; local r=$? h c; if [[ ${{!#}} == e ]]; then h=$(readlink /proc/self/fd/0); h=${{h%/wchan}}; "
                + $"if [[ $e == n_tty_read && {cuando} && $(tr '\\0' ' ' <$h/cmdline) == *{_identidad.Testigo:N}* ]]; then ya=1; c=$(grep ^vol $h/status); kill -CHLD \"${{h#/proc/}}\"; until [[ $(grep ^vol $h/status) != \"$c\" ]]; do :; done; e=0; fi; "
                + $"case $e in {AMedias}) e=0 ;; esac; fi; return $r; }}\n";

            // Act
            (int? codigo, _) = await MirarAsync(delante: despertarla);

            // Assert
            _ = codigo.Should().Be(esperado);
        }

        // También da un 0 el bash que espera a un hijo. Si es uno de los nuestros (el que lleva el testigo), no es que esté leyendo él: lee el de otra orden.
        [Theory]
        [InlineData(AMedias)]
        [InlineData(Mudo)]
        public async Task UnoDeLosNuestrosQueEsperaAUnHijo_NoTieneElTurno(string nucleo)
        {
            // Arrange
            await DejarAsync($"bash -c 'sleep 300; :' {_identidad.Testigo:N} </dev/tty & bash -c ': >~/puesto; read -r x' </dev/tty &");

            // Act
            (int? codigo, _) = await MirarAsync(nucleo: nucleo);

            // Assert
            _ = codigo.Should().Be(ConstructorComando.CodigoOtroLector);
        }

        // Si la señal no llega a mover a la cola (aquí, con un 'kill' que no la manda), no se sabe si espera otro detrás. Y si es ella la que no llega a dormirse, con
        // el servidor cargado, tampoco. Se dice enseguida.
        [Theory]
        [InlineData("kill() { :; }\n")]
        [InlineData("read() { builtin read \"$@\"; local r=$?; [[ ${!#} == s ]] && s=${s/State:?S/State: R}; return $r; }\n")]
        public async Task SiLaColaNoSeMueveONoDuerme_NoSeSabe(string delante)
        {
            // Act
            (int? codigo, TimeSpan duracion) = await MirarAsync(delante: delante);

            // Assert
            _ = codigo.Should().Be(NoSeSabe);
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(2.5));
        }

        // Que la cola no duerma cuando vence el plazo, con el servidor cargado, no hace olvidar que queda vivo uno de la orden: se la mira otra vez. Aquí no duerme
        // en las dos que siguen a la primera que vale (i es entonces la hora), que ya pasan del plazo.
        [Fact]
        public async Task SiLaColaNoDuermeAlVencerElPlazo_SeMiraOtraVez()
        {
            // Arrange
            await DejarAsync("sleep 300 & bash -c ': >~/puesto; sleep 300; :' &");

            // Act
            (int? codigo, _) = await MirarAsync(hasta: 20, dudas: 20, deLaOrden: int.MaxValue, delante: "read() { builtin read \"$@\"; local r=$? IFS=' '; case $* in '-r u s') [[ \" ${FUNCNAME[*]} \" == *' mira '* ]] && (( i > 100 && ++miradas )) ;; *' s') (( i > 100 && miradas < 2 )) && s=${s/State:?S/State: R} ;; esac; return $r; }\n");

            // Assert
            _ = codigo.Should().Be(ConstructorComando.CodigoPuedeLeer);
        }

        // Con /proc montado sin uptime (subset=pid) no hay hora con que medir los plazos: no se sabe, y no se espera al tope.
        [Fact]
        public async Task SinHora_SeRindeEnseguida()
        {
            // Arrange
            await DejarAsync("sleep 300 & bash -c ': >~/puesto; sleep 300; :' &");

            // Act
            (int? codigo, TimeSpan duracion) = await MirarAsync(deLaOrden: int.MaxValue, delante: "read() { [[ $* != '-r u s' ]] && builtin read \"$@\"; }\n");

            // Assert
            _ = codigo.Should().Be(NoSeSabe);
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(1.5));
        }

        // Si el servidor no dice en qué espera ningún proceso, y no se puede tocar el terminal, se sabe enseguida que no se sabe.
        [Fact]
        public async Task SinSaberEnQueEsperaNadie_SeRindeEnseguida()
        {
            // Act: el 'read' de mentira da un 0 en lugar de la función, como /proc a quien no puede mirar.
            (int? codigo, TimeSpan duracion) = await MirarAsync(delante: "read() { builtin read \"$@\"; local r=$?; case ${!#} in *[!a-z]*) ;; *) local v=${!#}; case ${!v} in *_*[a-z]) printf -v \"$v\" 0 ;; esac ;; esac; return $r; }\nstty() { return 1; }\n");

            // Assert
            _ = codigo.Should().Be(1);
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(1.5));
        }

        // Si deja de leer mientras se le espera, la respuesta llega entonces, sin agotar el tiempo.
        [Fact]
        public async Task QuienAcabaMientrasSeLeEspera_DejaDeContar()
        {
            // Arrange
            await DejarAsync("bash -c ': >~/puesto; exec timeout --foreground 1.5 cat' </dev/tty >/dev/null &");

            // Act
            (int? una, _) = await MirarAsync();
            (int? varias, TimeSpan duracion) = await MirarAsync(hasta: 2000);

            // Assert
            _ = (una, varias).Should().Be((ConstructorComando.CodigoOtroLector, Nadie));
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(10));
        }

        // Dos de los nuestros a la vez (la cola de la orden, que quedó viva, junto a la red): uno lee y el otro espera su turno, y no hay nadie más.
        // El que se lanza aquí lleva el testigo de la sesión en sus argumentos, como ellos.
        [Theory]
        [InlineData(Normal)]
        [InlineData(AMedias)]
        [InlineData(Mudo)]
        [InlineData(Antiguo)]
        public async Task DosDeLosNuestros_NoCuentan(string nucleo)
        {
            // Arrange
            await DejarAsync($"bash -c ': >~/puesto; read -r x' {_identidad.Testigo:N} </dev/tty &");

            // Act
            (int? codigo, _) = await MirarAsync(deLaOrden: int.MaxValue, nucleo: nucleo);

            // Assert
            _ = codigo.Should().Be(Nadie);
        }

        // Uno de los nuestros en otro grupo del terminal, como queda la cola de una orden que activó 'set -m'. Donde el núcleo no distingue el turno se mira también
        // en esos grupos, y él no es otro.
        [Fact]
        public async Task UnoDeLosNuestrosEnOtroGrupo_NoCuenta()
        {
            // Arrange
            await DejarAsync($"python3 -c 'import os, threading, time; h = os.environ[\"HOME\"]; t = os.open(\"/dev/tty\", os.O_RDONLY); open(h + \"/puesto\", \"w\").close(); time.sleep(0.6); x = threading.Thread(target=os.read, args=(t, 1)); x.start(); time.sleep(0.1); os.setpgid(0, 0); open(h + \"/leyendo\", \"w\").close(); x.join()' {_identidad.Testigo:N} &");
            await EsperarALeerAsync();

            // Act
            (int? codigo, _) = await MirarAsync(nucleo: Antiguo);

            // Assert
            _ = codigo.Should().Be(Nadie);
        }

        // La primera mirada espera a que la cola o la red lleve 0,15 s. Lanzada en cuanto acaba una orden, alguna de ocho tarda al menos eso: la
        // carga solo puede alargarla.
        [Fact]
        public async Task LaPrimeraMirada_DejaTiempoAVolverAPreguntar()
        {
            // Act
            List<TimeSpan> tardaron = [];
            for (int i = 0; i < 8; i++)
            {
                _ = await _herramientas!.EjecutarAsync(Destino, ":", 20, 20).ComoComando();
                tardaron.Add((await MirarAsync()).Duracion);
            }

            // Assert
            _ = tardaron.Should().Contain(t => t > TimeSpan.FromMilliseconds(135));
        }

        // Sin la cola ni la red de esta sesión para comparar, o con otro proceso en el sitio de su shell, no se sabe, aunque alguien lea.
        [Fact]
        public async Task SinElShellDeLaSesion_NoSeSabe()
        {
            // Arrange
            await DejarAsync("bash -c ': >~/puesto; read -r x' </dev/tty &");

            // Act
            int?[] codigos =
            [
                (await MirarAsync(_identidad with { PidPadre = _identidad.PidPadre + 1 })).Codigo,
                (await MirarAsync(_identidad with { Testigo = Guid.NewGuid() })).Codigo,
                (await MirarAsync(_identidad with { Pid = int.MaxValue })).Codigo
            ];

            // Assert
            _ = codigos.Should().AllBeEquivalentTo((int?)NoSeSabe);
        }
    }
}

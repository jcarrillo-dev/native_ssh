using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // Interrumpir una orden (ssh_cancel o su plazo) no contesta a nadie. Si lo que corría atrapa el Ctrl+C y acaba bien, el shell
    // sigue con el resto de la línea, y lo que native_ssh teclee entonces lo lee quien venga detrás: a los 300 ms del Ctrl+C
    // mandaba una línea que empieza por un salto, y ese salto contestaba que sí a un '¿Borrar? [S/n]'. Tras el Ctrl+C no se
    // escribe nada en el terminal hasta que consta quién lo lee: la cola de la orden o la red del prompt. Si no consta, el canal
    // se cierra. Con sshd propio (bash y terminal reales).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class CancelarSinContestarTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        // Lo que atrapa el Ctrl+C y acaba bien (el trap corre al morir el 'sleep'): el shell sigue con lo que haya detrás.
        private const string LoAtrapaYAcabaBien = "bash -c 'trap \"exit 0\" INT; echo PUESTO; sleep 30'";

        // Para ScriptColgar, delante del guion. Una señal que se apunta y no se manda (el shell sigue vivo), un SIGINT pendiente en lo que dice
        // /proc de él (el que gira sin fin) y, desde la segunda vez que se mira, otro proceso en su pid o un zombi.
        private const string NoMata = "kill() { apunta \"$@\"; }; ";
        private const string Gira = "read() { builtin read \"$@\"; local r=$?; b=${b/ShdPnd:$'\\t'0000000000000000/ShdPnd:$'\\t'0000000000000002}; return $r; }; ";
        private const string YaEsOtro = "read() { builtin read \"$@\" || return; [[ $1$2 == -rs ]] && ((++vueltas > 1)) && s='0 (bash) S 1 1 1 1 1'; return 0; }; ";
        private const string YaEsZombi = "read() { builtin read \"$@\" || return; [[ $1$2 == -rs ]] && ((++vueltas > 1)) && s=\"${s%) *}) Z ${s##*) ? }\"; return 0; }; ";

        // El terminal, sin un grupo en primer plano que se vea. Con 0 y no con 1: si el guion no lo mirara, un 1 sería 'kill -- -1', a todo lo del usuario.
        private const string SinGrupoDelante = "read() { builtin read \"$@\" || return; [[ $1$2 == -rs ]] && { local a=(${s##*) }); a[5]=0; s=\"${s%) *}) ${a[*]}\"; }; return 0; }; ";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cancelar_{Guid.NewGuid():N}")).FullName;

        // Todo lo que native_ssh escribe en el terminal, en orden.
        private readonly ConcurrentQueue<SesionShell.EscrituraEnum?> _escrituras = new();
        private SshdPropio? _sshd;
        private RelevoLejano? _relevo;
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
                if (_relevo is not null)
                    await _relevo.DisposeAsync();
                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        // La espera de serie tras el Ctrl+C, no la corta de las pruebas: hay órdenes que tardan 2 s en acabar.
        // isLejano: a través de un relevo (RelevoLejano) que después puede retrasar cada envío.
        private HerramientasSsh Herramientas(TimeSpan? esperaTrasCtrlC = null, bool isLejano = false, string configuracionSshd = "", string? shell = null)
        {
            _sshd = new SshdPropio(configuracionSshd, shell);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { EsperaTrasCtrlC = esperaTrasCtrlC ?? new OpcionesNativeSsh().EsperaTrasCtrlC, AntesDeEscribirEnElShellPrueba = (tipo, _) => _escrituras.Enqueue(tipo) };
            string? knownHosts = null;
            if (isLejano)
            {
                _relevo = new RelevoLejano(_sshd.Sshd.Puerto);
                knownHosts = Path.Combine(_directorio, "known_hosts");
                File.WriteAllLines(knownHosts, File.ReadLines(_sshd.Sshd.RutaKnownHosts).Select(l => l.Replace($"]:{_sshd.Sshd.Puerto} ", $"]:{_relevo.Puerto} ", StringComparison.Ordinal)));
            }

            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones, knownHosts), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        private string Destino => _relevo is null ? _sshd!.Sshd.Destino.Clave : $"{_sshd!.Sshd.Usuario}@127.0.0.1:{_relevo.Puerto}";

        private SesionShell.EscrituraEnum?[] TrasElCtrlC() => [.. _escrituras.SkipWhile(e => e != SesionShell.EscrituraEnum.CtrlC).Skip(1)];

        // La orden, hasta que escribe PUESTO; se interrumpe con ssh_cancel o la interrumpe su plazo; y su final.
        private async Task<ResultadoComando> InterrumpirAsync(HerramientasSsh h, string orden, bool isPlazo = false)
        {
            string id = (await h.EjecutarAsync(Destino, orden, isPlazo ? 6 : 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, id, "PUESTO");
            if (!isPlazo)
                _ = await h.CancelarAsync(id).ComoComando();
            ResultadoComando r = await h.LeerSalidaAsync(id, desdeByte: 0, esperarSegundos: 30).ComoComando();
            salida.WriteLine($"{r.Estado} rc={r.CodigoSalida} [{r.Salida}] {r.Aviso}\nescrito tras el Ctrl+C: {string.Join(' ', TrasElCtrlC())}");
            return r;
        }

        // También si entre lo interrumpido y la pregunta corre otra orden: lo escrito mientras tanto se quedaba en el terminal. Con '&&'
        // solo borra si alguien contesta; que la lista no siga al cerrarse el canal lo mira CerrarElCanalConUnaPregunta_….
        [Theory]
        [InlineData(false, "")]
        [InlineData(true, "")]
        [InlineData(false, "sleep 0.7; ")]
        public async Task PreguntaTrasLoInterrumpido_NadieLaContesta(bool isPlazo, string entre)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string valioso = Path.Combine(_directorio, "valioso");
            await File.WriteAllTextAsync(valioso, "datos\n");

            // Act
            ResultadoComando r = await InterrumpirAsync(h, $"{LoAtrapaYAcabaBien}; {entre}read -r -p '¿Borrar? [S/n] ' r && case $r in n|N) ;; *) rm -f '{valioso}' ;; esac", isPlazo);

            // Assert
            _ = r.Estado.Should().Be(isPlazo ? EstadoPeticionEnum.TiempoAgotado : EstadoPeticionEnum.Cancelado);
            _ = r.Salida.Should().Contain("¿Borrar? [S/n] ", "el shell llegó a la pregunta: si no, la prueba no mide nada");
            _ = File.Exists(valioso).Should().BeTrue("nadie contestó a la pregunta");
            _ = TrasElCtrlC().Should().BeEmpty();
            _ = r.Aviso.Should().Contain("(native_ssh no ha contestado a nada, pero al cerrarse el terminal ese programa recibe el fin de la entrada: si estaba preguntando algo, compruébalo antes de seguir): se cerró el canal del shell (la conexión TCP sigue abierta). El siguiente comando abrirá un shell nuevo");
        }

        // Cerrar el canal con una pregunta en pantalla no deja seguir a la lista. Al cerrarse el terminal, el 'read' falla antes de que llegue
        // el SIGHUP, que además solo va al líder de la sesión: detrás se ejecutaba el 'rm'. Aquí el líder es otro (un shell de login que
        // lanza bash sin 'exec', como fish); con bash de líder pasaba con el servidor cargado, de 1 a 8 de cada 100. Ahora el SIGHUP va
        // delante. La pregunta la hace el shell de la sesión o un guion, y el shell que lanzó a ese bash puede
        // aguantar el cierre. Con un bash que ignora la señal no basta con ella.
        [Theory]
        [InlineData("/bin/sh -c '/bin/bash -l; exit'", "", false)]
        [InlineData("/bin/sh -c '/bin/bash -l; exit'", "", true)]
        [InlineData("/bin/sh -c 'trap : HUP; /bin/bash -l; sleep 3; :'", "", true)]
        [InlineData(null, "trap '' HUP; ", false)]
        public async Task CerrarElCanalConUnaPregunta_LaListaNoSigue(string? shell, string previa, bool isEnUnGuion)
        {
            // Arrange
            HerramientasSsh h = Herramientas(TimeSpan.FromSeconds(1), shell: shell);
            string valioso = Path.Combine(_directorio, "valioso");
            string rastro = Path.Combine(_directorio, "rastro");
            string guion = Path.Combine(_directorio, "guion");
            await File.WriteAllTextAsync(valioso, "datos\n");
            string pregunta = $"read -r -p '¿Borrar? [S/n] ' r; case $r in n|N) ;; *) echo guion >>'{rastro}'; rm -f '{valioso}' ;; esac";
            await File.WriteAllTextAsync(guion, pregunta + "\n");

            // Act
            ResultadoComando r = await InterrumpirAsync(h, $"{previa}{LoAtrapaYAcabaBien}; {(isEnUnGuion ? $"bash '{guion}'" : pregunta)}; echo lista >>'{rastro}'");
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo SIGUE", 20, 20).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = r.Salida.Should().EndWith("¿Borrar? [S/n] ", "el shell llegó a la pregunta: si no, la prueba no mide nada");
            _ = File.Exists(valioso).Should().BeTrue();
            _ = File.Exists(rastro).Should().BeFalse(File.Exists(rastro) ? await File.ReadAllTextAsync(rastro) : null);
            _ = r.Aviso.Should().Contain("El shell no volvió a su prompt en 1 s").And.Contain("se cerró el canal del shell (la conexión TCP sigue abierta). El siguiente comando abrirá un shell nuevo");
            _ = siguiente.Salida.Should().Be("SIGUE\n");
        }

        // El guion del SIGHUP solo toca al shell de la sesión si su padre es el que native_ssh midió: con el pid de otro no manda nada.
        [Fact]
        public async Task ScriptColgar_SoloConSuPadre()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            (int pid, int padre) = await IdentidadAsync(h);

            // Act
            ResultadoCanalExec ajeno = await _gestor!.EjecutarExecAsync(Destino, ConstructorComando.ScriptColgar(new IdentidadShell(pid, padre + 1, Guid.Empty)), EsperasPrueba.LimiteShell, CancellationToken.None);
            ResultadoComando sigue = await h.EjecutarAsync(Destino, "echo $$", 20, 20).ComoComando();
            ResultadoCanalExec suyo = await _gestor.EjecutarExecAsync(Destino, ConstructorComando.ScriptColgar(new IdentidadShell(pid, padre, Guid.Empty)), EsperasPrueba.LimiteShell, CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => !Directory.Exists($"/proc/{pid}"), EsperasPrueba.LimiteShell);

            // Assert
            _ = ajeno.CodigoSalida.Should().NotBe(0);
            _ = sigue.Salida.Should().Be($"{pid}\n");
            _ = suyo.CodigoSalida.Should().Be(0);
        }

        // Qué señales manda y con qué código sale. SIGKILL, solo al bash de la sesión y solo si no puede atender otra: el que ignora SIGHUP
        // ("trap '' HUP"), en el acto; el que gira sin fin por un fallo de bash de 4.4 a 5.2, pasado el medio segundo de espera. A uno que
        // sigue por otra cosa, una limpieza que tarda, no: sale con 1. Con 0, solo si ya no está. Sin fracciones en 'sleep' espera más, no
        // menos; sin 'sleep', no mata. El shell espera en un 'read': en su prompt, donde nunca se llega a cerrar así, lee la red.
        [Theory]
        [InlineData(":", "", 0, "-HUP -- -GRUPO")]
        [InlineData(":", NoMata, 1, "-HUP -- -GRUPO")]
        [InlineData(":", NoMata + YaEsOtro, 0, "-HUP -- -GRUPO")]
        [InlineData(":", NoMata + YaEsZombi, 0, "-HUP -- -GRUPO")]
        [InlineData("trap '' HUP", "", 0, "-KILL PID|-HUP -- -GRUPO")]
        [InlineData("trap '' HUP", NoMata, 1, "-KILL PID|-HUP -- -GRUPO")]
        [InlineData(":", NoMata + Gira, 1, "-HUP -- -GRUPO|-KILL PID")]
        [InlineData(":", NoMata + Gira + YaEsOtro, 0, "-HUP -- -GRUPO")]
        [InlineData(":", NoMata + Gira + "sleep() { case $1 in *.*) return 1 ;; esac; command sleep \"$1\"; }; ", 1, "-HUP -- -GRUPO|-KILL PID")]
        [InlineData(":", NoMata + Gira + "sleep() { return 127; }; ", 1, "-HUP -- -GRUPO")]
        [InlineData(":", NoMata + SinGrupoDelante, 1, "")]
        public async Task ScriptColgar_SegunComoEsteElShell(string previa, string funciones, int codigo, string senales)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            (int pid, int padre) = await IdentidadAsync(h, previa);
            string id = (await h.EjecutarAsync(Destino, "echo PUESTO; read -r x", 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, id, "PUESTO");
            string estado = await File.ReadAllTextAsync($"/proc/{pid}/stat");
            string grupo = estado[(estado.LastIndexOf(')') + 2)..].Split(' ')[5];
            string llamadas = Path.Combine(_directorio, "llamadas");
            await File.WriteAllTextAsync(llamadas, "");

            // Act
            ResultadoCanalExec r = await _gestor!.EjecutarExecAsync(Destino, $"apunta() {{ [[ $1 == -0 ]] || printf '%s %s\\n' \"$(date +%s%N)\" \"$*\" >>'{llamadas}'; }}; kill() {{ apunta \"$@\"; builtin kill \"$@\"; }}; {funciones}{ConstructorComando.ScriptColgar(new IdentidadShell(pid, padre, Guid.Empty))}", EsperasPrueba.LimiteShell, CancellationToken.None);

            // Assert
            string[][] apuntadas = [.. (await File.ReadAllLinesAsync(llamadas)).Select(l => l.Split(' ', 2))];
            salida.WriteLine($"rc={r.CodigoSalida}; {string.Join(" | ", apuntadas.Select(a => $"{a[0]} {a[1]}"))}");
            _ = r.CodigoSalida.Should().Be(codigo);
            _ = string.Join('|', apuntadas.Select(a => a[1])).Should().Be(senales.Replace("PID", $"{pid}", StringComparison.Ordinal).Replace("GRUPO", grupo, StringComparison.Ordinal));
            if (senales.EndsWith("-KILL PID", StringComparison.Ordinal))
                _ = (long.Parse(apuntadas[1][0], CultureInfo.InvariantCulture) - long.Parse(apuntadas[0][0], CultureInfo.InvariantCulture)).Should().BeGreaterThan(450_000_000, "ns entre el SIGHUP y el SIGKILL");
        }

        // De /proc/<pid>/status, de una vez. Línea a línea, bash vuelve atrás tras cada una y el núcleo lo genera otra vez: si el proceso pasa
        // entretanto de dormir a correr, la que se busca sale corrida (aquí, unas 60 de 3000). Un bash que ignora SIGHUP recibía entonces la señal
        // en lugar del SIGKILL, y el aviso callaba que quedaba un guion sordo.
        [Fact]
        public async Task ScriptColgar_ConUnProcesoQueCambiaDeEstadoSinParar_VeSiempreQueIgnoraLaSenal()
        {
            // Arrange: la función del guion que lo mira y un proceso que duerme y despierta, ignora SIGHUP y acaba al cerrarse su entrada.
            string funcion = ConstructorComando.ScriptColgar(new IdentidadShell(1, 0, Guid.Empty)).Split('\n').Single(l => l.StartsWith("c() {", StringComparison.Ordinal));
            ProcessStartInfo inicio = new("timeout", ["60", "bash", "--norc", "--noprofile", "-c", funcion + "\n" + """
                coproc F { trap '' HUP; while read -r -t 0.0003; (( $? > 128 )); do for (( j = 0; j < 100; j++ )); do :; done; done; }
                until c $F_PID SigIgn 13579bdf; do :; done
                m=0; for (( i = 0; i < 3000; i++ )); do c $F_PID SigIgn 13579bdf || (( ++m )); done; echo "$m"
                """.ReplaceLineEndings("\n")]) { RedirectStandardOutput = true };

            // Act
            using Process bash = Process.Start(inicio)!;
            string malLeidas = await bash.StandardOutput.ReadToEndAsync().WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = malLeidas.Should().Be("0\n");
        }

        // A un descendiente de otro usuario (con sudo delante) no se le puede mandar la señal: no se sabe si seguirá, y lo dice. No al que ha
        // terminado mientras se miraba, que se reconoce por el error de 'kill', en inglés solo con LC_ALL=C.
        [Theory]
        [InlineData("Operation not permitted", 3)]
        [InlineData("No such process", 0)]
        public async Task ScriptColgar_ConUnDescendienteAlQueNoSePuedeSenalar_LoDice(string error, int codigo)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            (int pid, int padre) = await IdentidadAsync(h);
            string id = (await h.EjecutarAsync(Destino, "echo PUESTO; sleep 30", 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, id, "PUESTO");

            // Act
            ResultadoCanalExec r = await _gestor!.EjecutarExecAsync(Destino, $"kill() {{ [[ $1 != -0 ]] || {{ [[ ${{LC_ALL-}} == C ]] && echo \"kill: ($2) - {error}\" >&2; return 1; }}; builtin kill \"$@\"; }}; {ConstructorComando.ScriptColgar(new IdentidadShell(pid, padre, Guid.Empty))}", EsperasPrueba.LimiteShell, CancellationToken.None);

            // Assert
            _ = r.CodigoSalida.Should().Be(codigo);
        }

        // El pid y el del padre del bash de la sesión, que se queda con 'previa' puesta.
        private async Task<(int Pid, int Padre)> IdentidadAsync(HerramientasSsh h, string previa = ":")
        {
            string[] ids = (await h.EjecutarAsync(Destino, $"{previa}; echo $$ $PPID", 20, 20).ComoComando()).Salida.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
            return (int.Parse(ids[0], CultureInfo.InvariantCulture), int.Parse(ids[1], CultureInfo.InvariantCulture));
        }

        // El contenido de 'ruta' cuando ya tiene 'lineas' líneas, o el que tenga al vencer la espera: la aserción dice qué faltó.
        private static async Task<string> LeerCuandoTengaAsync(string ruta, int lineas)
        {
            string Texto() => File.Exists(ruta) ? File.ReadAllText(ruta) : string.Empty;
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => Texto().Count(c => c == '\n') >= lineas, EsperasPrueba.LimiteShell);
            }
            catch (TimeoutException ex)
            {
                DepuracionInterna.Escribir($"{ruta} no llegó a tener {lineas} líneas: {ex.Message}");
            }

            return Texto();
        }

        // Una limpieza puesta en la sesión con trap acaba entera, aunque pase del medio segundo que se espera antes de cerrar: también la que
        // empieza cuando el programa de delante termina de cerrarse. SIGKILL a todo lo que siguiera vivo la cortaba.
        [Fact]
        public async Task CerrarElCanal_LaLimpiezaDeLaSesionAcaba()
        {
            // Arrange
            HerramientasSsh h = Herramientas(TimeSpan.FromSeconds(1));
            string hecho = Path.Combine(_directorio, "hecho");
            string programa = Path.Combine(_directorio, "programa");
            await File.WriteAllTextAsync(programa, $"trap '' INT\ntrap 'sleep 1.2; echo programa >>{hecho}; exit 0' HUP\necho PUESTO\nwhile :; do sleep 0.1; done\n");

            // Act
            ResultadoComando r = await InterrumpirAsync(h, $"trap 'echo sesion >>{hecho}; exit' HUP; bash '{programa}'");

            // Assert
            _ = (await LeerCuandoTengaAsync(hecho, 2)).Should().Be("programa\nsesion\n");
            _ = r.Aviso.Should().Contain("El programa, o parte de lo que va detrás de una orden que espera algo del terminal", "al cerrar, el shell seguía vivo");
        }

        // Un guion que ignora SIGHUP, o que lo atrapa para limpiar, sobrevive al shell, y al cerrarse el terminal sigue con lo que haya detrás de su
        // 'read'. No se mata, es un proceso del usuario, pero el aviso lo dice, también si el servidor ya había cerrado el canal al morir el shell.
        // Con el SIGHUP ignorado en la sesión lo heredan sus programas. El guion lo puede lanzar otro.
        [Theory]
        [InlineData("", "trap '' HUP; ", "bash '{0}'")]
        [InlineData("trap '' HUP; ", "", "bash '{0}'")]
        [InlineData("", "trap '' HUP; ", "bash -c \"bash '{0}'; :\"")]
        [InlineData("", "trap ': limpieza' HUP; ", "bash '{0}'")]
        [InlineData("", "trap '' HUP; ", "bash '{0}' </dev/tty")]
        public async Task CerrarElCanal_UnGuionQueIgnoraSighup_ElAvisoLoDice(string enLaSesion, string enElGuion, string lanzarlo)
        {
            // Arrange
            HerramientasSsh h = Herramientas(TimeSpan.FromSeconds(1));
            string rastro = Path.Combine(_directorio, "rastro");
            string guion = Path.Combine(_directorio, "guion");
            await File.WriteAllTextAsync(guion, $"{enElGuion}read -r -p '¿Borrar? [S/n] ' r; echo guion >>'{rastro}'\n");

            // Act
            ResultadoComando r = await InterrumpirAsync(h, $"{enLaSesion}{LoAtrapaYAcabaBien}; {lanzarlo.Replace("{0}", guion, StringComparison.Ordinal)}; echo lista >>'{rastro}'");

            // Assert
            _ = (await LeerCuandoTengaAsync(rastro, 1)).Should().Be("guion\n", "sigue el guion, no la lista de la sesión");
            _ = r.Aviso.Should().Contain("se cerró el canal del shell (la conexión TCP sigue abierta). El programa, o parte de lo que va detrás de una orden que espera algo del terminal");
        }

        // Un servidor lanzado antes con nohup también ignora SIGHUP y está en el mismo grupo, pero no lee del terminal: el aviso no lo cuenta.
        [Fact]
        public async Task CerrarElCanal_ConUnServidorDeFondoConNohup_ElAvisoNoDiceQueSigaNada()
        {
            // Arrange
            HerramientasSsh h = Herramientas(TimeSpan.FromSeconds(1));
            string vivo = Path.Combine(_directorio, "vivo");
            _ = await h.EjecutarAsync(Destino, $"nohup bash -c 'sleep 4; echo sigue >{vivo}' >/dev/null 2>&1 &", 20, 20).ComoComando();

            // Act
            ResultadoComando r = await InterrumpirAsync(h, $"{LoAtrapaYAcabaBien}; read -r -p '¿Seguir? [S/n] ' r");

            // Assert
            _ = r.Aviso.Should().Contain("se cerró el canal del shell (la conexión TCP sigue abierta). El siguiente comando");
            _ = (await LeerCuandoTengaAsync(vivo, 1)).Should().Be("sigue\n");
        }

        // Con 'exec', el pid de la sesión es ya un programa del usuario. Si ignora SIGHUP a propósito (también con 'exec nohup'), no se mata: no es
        // el bash de native_ssh. Al cerrarse el canal sigue, como con cualquier terminal, y el aviso no lo da por muerto. Aquí el padre de ese pid
        // está en su mismo grupo (lo lanza el shell de login de la cuenta) y muere con la señal: que cambie de padre no es que ya no esté. Espera
        // sin ningún hijo: un 'sleep' también ignoraría la señal, y contaría él. O lee del terminal, y entonces sigue en cuanto sshd lo cierra.
        [Theory]
        [InlineData("read -t 4 x <> <(:)")]
        [InlineData("read -r x")]
        public async Task CerrarElCanal_UnProgramaPuestoConExecQueIgnoraSighup_SigueVivo(string espera)
        {
            // Arrange
            HerramientasSsh h = Herramientas(TimeSpan.FromSeconds(1));
            string vivo = Path.Combine(_directorio, "vivo");

            // Act
            ResultadoComando r = await InterrumpirAsync(h, $"trap '' HUP INT; echo PUESTO; exec bash -c '{espera}; echo sigue >{vivo}'");

            // Assert
            _ = r.Aviso.Should().Contain("El programa, o parte de lo que va detrás de una orden que espera algo del terminal");
            _ = (await LeerCuandoTengaAsync(vivo, 1)).Should().Be("sigue\n");
        }

        // Primero al bash de la sesión y después al grupo de delante. Con el control de trabajos activado ('set -m') no son el mismo, y si lo
        // de delante muriera antes, bash seguiría con la lista. Aquí pasan 0,3 s entre las dos señales.
        [Fact]
        public async Task ScriptColgar_PrimeroElShell_LaListaNoSigue()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string rastro = Path.Combine(_directorio, "rastro");
            (int pid, int padre) = await IdentidadAsync(h);
            string id = (await h.EjecutarAsync(Destino, $"set -m; bash -c 'echo PUESTO; read -r x </dev/tty'; echo lista >>'{rastro}'", 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, id, "PUESTO");

            // Act
            ResultadoCanalExec r = await _gestor!.EjecutarExecAsync(Destino, $"kill() {{ builtin kill \"$@\"; local s=$?; sleep 0.3; return $s; }}; {ConstructorComando.ScriptColgar(new IdentidadShell(pid, padre, Guid.Empty))}", EsperasPrueba.LimiteShell, CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => !Directory.Exists($"/proc/{pid}"), EsperasPrueba.LimiteShell);

            // Assert
            _ = r.CodigoSalida.Should().Be(0);
            _ = File.Exists(rastro).Should().BeFalse();
        }

        // Sin sitio para otro canal (MaxSessions 1: el shell ocupa la única sesión) no hay por dónde mandar el SIGHUP: el canal se cierra igual,
        // y el aviso dice que parte de lo de detrás puede seguir en marcha.
        [Fact]
        public async Task CerrarElCanalConUnaPregunta_SinSitioParaOtroCanal_LoCierraYLoDice()
        {
            // Arrange
            HerramientasSsh h = Herramientas(TimeSpan.FromSeconds(1), configuracionSshd: "MaxSessions 1");

            // Act
            ResultadoComando r = await InterrumpirAsync(h, $"{LoAtrapaYAcabaBien}; read -r -p '¿Seguir? [S/n] ' r");
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo SIGUE", 20, 20).ComoComando();

            // Assert
            _ = r.Aviso.Should().Contain("se cerró el canal del shell (la conexión TCP sigue abierta). El programa, o parte de lo que va detrás de una orden que espera algo del terminal (un read, o un programa que lo lee), puede seguir en marcha: compruébalo con ps. El siguiente comando abrirá un shell nuevo");
            _ = siguiente.Salida.Should().Be("SIGUE\n");
        }

        // Con varias, ninguna: la segunda recibía el centinela de la línea de recuperación.
        [Fact]
        public async Task DosPreguntasTrasLoInterrumpido_NingunaRecibeNada()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string leido = Path.Combine(_directorio, "leido");

            // Act
            ResultadoComando r = await InterrumpirAsync(h, $"{LoAtrapaYAcabaBien}; read -r -p 'una: ' a && printf 'a=<%s>\\n' \"$a\" >>'{leido}'; read -r -p 'dos: ' b && printf 'b=<%s>\\n' \"$b\" >>'{leido}'; :");
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo SIGUE", 20, 20).ComoComando();

            // Assert
            _ = r.Salida.Should().Contain("una: ", "el shell llegó a la primera pregunta: si no, la prueba no mide nada");
            _ = File.Exists(leido).Should().BeFalse();
            _ = siguiente.Salida.Should().Be("SIGUE\n");
        }

        // Cancelar a los pocos milisegundos de mandar la orden, mientras bash la lee y lanza su programa: el shell es el mismo y la orden
        // siguiente va. El programa pregunta, y nadie le contesta. Con el Ctrl+C sin esperar a la marca de inicio, en bash 5.1 a 5.3 se
        // perdía más de uno de cada diez shells, y alguna vez el programa quedaba vivo y se llevaba la línea de recuperación.
        [Fact]
        public async Task CancelarNadaMasMandarLaOrden_ConservaElShellYNadieContesta()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string antes = (await h.EjecutarAsync(Destino, "echo \"$$\"", 20, 20).ComoComando()).Salida;
            string valioso = Path.Combine(_directorio, "valioso");
            await File.WriteAllTextAsync(valioso, "datos\n");
            List<string> distintos = [];

            // Act
            for (int i = 0; i < 40; i++)
            {
                string id = (await h.EjecutarAsync(Destino, $"bash -c 'read -r -p \"[S/n] \" r && case $r in n|N) ;; *) rm -f \"{valioso}\" ;; esac'", 60, 0).ComoComando()).Id;
                // El instante en que cae el Ctrl+C es lo que recorre la prueba.
                await Task.Delay(TimeSpan.FromMilliseconds(i % 20));
                ResultadoComando cancelado = await h.CancelarAsync(id).ComoComando();
                ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo \"$$\"", 20, 20).ComoComando();
                if (siguiente.Salida != antes)
                    distintos.Add($"a los {i % 20} ms: {cancelado.Estado} [{cancelado.Salida}] {cancelado.Aviso} -> [{siguiente.Salida}]");
                antes = siguiente.Salida;
            }

            // Assert
            _ = distintos.Should().BeEmpty();
            _ = File.Exists(valioso).Should().BeTrue("nadie contestó a la pregunta");
        }

        // Un programa que sigue vivo tras el Ctrl+C no recibe nada: uno que lo atrapa y vuelve a leer del terminal, y un shell
        // interactivo anidado.
        [Theory]
        [InlineData("bash -c 'trap : INT; echo PUESTO; while :; do IFS= read -r x && printf \"LEIDO<%s>\\n\" \"$x\"; done'")]
        [InlineData("echo PUESTO; HISTFILE=/dev/null bash --norc --noprofile -i")]
        public async Task ProgramaQueSigueTrasElCtrlC_NoRecibeNada(string orden)
        {
            // Arrange
            HerramientasSsh h = Herramientas();

            // Act
            ResultadoComando r = await InterrumpirAsync(h, orden);
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo SIGUE", 20, 20).ComoComando();

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = r.Salida.Should().NotContain("LEIDO<");
            _ = TrasElCtrlC().TakeWhile(e => e is not SesionShell.EscrituraEnum.Inicializacion).Should().BeEmpty();
            _ = siguiente.Salida.Should().Be("SIGUE\n");
        }

        // El Ctrl+C cae cuando la orden ya ha acabado y el shell lanza la cola del protocolo: el shell vuelve a su prompt, la cancelación
        // termina y la cola, huérfana, arranca después (en un servidor sin CPU libre, más de 300 ms después). Leía del terminal y se comía
        // parte de la orden siguiente, que no empezaba nunca. Aquí se lanza a mano: la misma línea de órdenes que tiene la cola que espera
        // en el shell de la sesión, desde otro proceso y con su terminal.
        [Fact]
        public async Task ColaHuerfanaQueArrancaTarde_LasOrdenesSiguientesSalenLimpias()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string[] sesion = (await h.EjecutarAsync(Destino, "echo $$; tty", 20, 20).ComoComando()).Salida.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            string[] cola = [];
            await EsperasPrueba.EsperarHastaAsync(() => (cola = LineaDeOrdenesDeLaCola(int.Parse(sesion[0], CultureInfo.InvariantCulture))).Length > 0, EsperasPrueba.LimiteShell);

            // Act
            string argumentos = string.Join(' ', cola.Select(a => $"\"$(printf %s {Convert.ToBase64String(Encoding.UTF8.GetBytes(a))} | base64 -d)\""));
            ResultadoCanalExec lanzada = await _gestor!.EjecutarExecAsync(Destino, $"set -- {argumentos}; \"$@\" <'{sesion[1]}' >'{sesion[1]}' 2>/dev/null & echo $!", EsperasPrueba.LimiteShell, CancellationToken.None);
            ResultadoComando una = await h.EjecutarAsync(Destino, "echo $$", 5, 20).ComoComando();
            ResultadoComando otra = await h.EjecutarAsync(Destino, "echo SIGUE", 5, 20).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = lanzada.CodigoSalida.Should().Be(0);
            _ = (una.Estado, una.Salida, una.Aviso).Should().Be((EstadoPeticionEnum.Completado, $"{sesion[0]}\n", null));
            _ = (otra.Estado, otra.Salida, otra.Aviso).Should().Be((EstadoPeticionEnum.Completado, "SIGUE\n", null));
        }

        // La cola que espera en el shell 'pid': su nieta (cuelga de un subshell) que lleva la marca de fin en su guion. Vacía si aún no está.
        private static string[] LineaDeOrdenesDeLaCola(int pid)
        {
            foreach (string directorio in Directory.EnumerateDirectories("/proc"))
                try
                {
                    if (Padre(directorio) is { } padre && Padre($"/proc/{padre}") == pid && File.ReadAllText(Path.Combine(directorio, "cmdline")) is { } linea && linea.Contains("__NSX", StringComparison.Ordinal))
                        return [.. linea.TrimEnd('\0').Split('\0')];
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Flujo normal: el proceso terminó mientras se miraba, o es de otro usuario.
                    DepuracionInterna.Escribir($"{directorio} no se puede leer: {ex.GetType().Name}");
                }

            return [];

            static int? Padre(string directorio) => int.TryParse(Path.GetFileName(directorio), NumberStyles.None, CultureInfo.InvariantCulture, out _)
                && File.ReadAllText(Path.Combine(directorio, "stat")) is { } estado ? int.Parse(estado[(estado.LastIndexOf(')') + 2)..].Split(' ')[1], CultureInfo.InvariantCulture) : null;
        }

        // El shell vuelve a su prompt con un programa de la orden aún vivo, que lee del mismo terminal (uno de fondo; en todas las versiones de
        // bash, también el de un '< <( )', y en 4.4 y 5.0 el de un '$( )' que atrapa el Ctrl+C): no recibe nada, ni la línea de recuperación ni
        // la orden siguiente. 'dd' lee una línea entera de una vez; el 3 mantiene abierta la tubería del '< <( )', que si no se da por acabada.
        [Theory]
        [InlineData("dd bs=4096 count=1 </dev/tty >'{0}' 2>/dev/null & echo PUESTO; sleep 30", false)]
        [InlineData("dd bs=4096 count=1 </dev/tty >'{0}' 2>/dev/null & echo PUESTO; sleep 30", true)]
        [InlineData("read -r x < <(exec 3>&1; echo PUESTO >/dev/tty; dd bs=4096 count=1 </dev/tty >'{0}' 2>/dev/null)", false)]
        public async Task ProgramaDeLaOrdenQueSigueLeyendoDelTerminal_NoRecibeNada(string orden, bool isPlazo)
        {
            // Arrange
            HerramientasSsh h = Herramientas(TimeSpan.FromSeconds(3));
            string leido = Path.Combine(_directorio, "leido");
            string antes = (await h.EjecutarAsync(Destino, "echo \"$$\"", 20, 20).ComoComando()).Salida;

            // Act
            ResultadoComando r = await InterrumpirAsync(h, string.Format(CultureInfo.InvariantCulture, orden, leido), isPlazo);
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo \"$$\"", 20, 20).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = new FileInfo(leido).Length.Should().Be(0);
            _ = r.Aviso.Should().EndWith("se envió Ctrl+C al proceso. El shell volvió a su prompt tras el Ctrl+C, pero un programa de la orden, o uno en segundo plano, seguía leyendo del terminal (native_ssh no le ha escrito nada, pero al cerrarse el terminal recibe el fin de la entrada: si estaba preguntando algo, compruébalo antes de seguir): se cerró el canal del shell (la conexión TCP sigue abierta). El siguiente comando abrirá un shell nuevo sobre la misma conexión y las variables exportadas se perderán.");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = siguiente.Salida.Should().NotBe(antes);
        }

        // El bash de la sesión acaba con el Ctrl+C (sale en su trampa INT, o la orden puso otro programa en su sitio con 'exec'), y su terminal se cierra con él.
        // Un programa de la orden que atrapa las dos señales y sigue preguntando lee el fin de la entrada, y el aviso lo dice. En modo POSIX, una señal atrapada
        // corta el 'read'; la pausa es para no volver a abrir el terminal mientras aún se está cerrando. Con 'env', como en LoQueSigueVivoSinLeer_….
        [Theory]
        [InlineData("trap 'exit 3' INT; cat < <(env --default-signal=INT bash '{0}')")]
        [InlineData("exec cat < <(env --default-signal=INT bash '{0}')")]
        public async Task ElShellAcabaConElCtrlC_ElAvisoDiceQueElProgramaRecibeElFinDeLaEntrada(string orden)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string guion = Path.Combine(_directorio, "guion");
            await File.WriteAllTextAsync(guion, "set -o posix; trap : INT HUP; echo PUESTO\nwhile IFS= read -r -p '¿Borrar? [S/n] ' r </dev/tty; s=$?; ((s > 128)); do sleep 0.2; done\necho \"$s [$r]\" >\"$0.parcial\"; mv \"$0.parcial\" \"$0.leido\"\n");

            // Act
            ResultadoComando r = await InterrumpirAsync(h, string.Format(CultureInfo.InvariantCulture, orden, guion));
            await EsperasPrueba.EsperarHastaAsync(() => File.Exists($"{guion}.leido"));
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo SIGUE", 20, 20).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = (await File.ReadAllTextAsync($"{guion}.leido")).Should().Be("1 []\n", "el programa leyó el fin de la entrada: si no, la prueba no mide nada");
            _ = (r.Estado, r.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso. El shell se cerró al interrumpir; el siguiente comando abrirá uno nuevo y las variables exportadas se perderán. Si un programa de la orden seguía preguntando algo, recibe el fin de la entrada: compruébalo antes de seguir."));
            _ = siguiente.Salida.Should().Be("SIGUE\n");
        }

        // Sin sitio para otro canal (MaxSessions 1) no se puede saber si alguien más lee: se escribe, el shell se conserva y ese programa se
        // lleva la primera línea. No es un Enter, que es el «sí» de un '[S/n]', sino un texto que casi todos rechazan; y el aviso lo dice.
        [Fact]
        public async Task ProgramaDeFondoQueLeeDelTerminal_SinSitioParaOtroCanal_NoRecibeUnEnter()
        {
            // Arrange
            HerramientasSsh h = Herramientas(configuracionSshd: "MaxSessions 1");
            string leido = Path.Combine(_directorio, "leido");
            string antes = (await h.EjecutarAsync(Destino, "echo \"$$\"", 20, 20).ComoComando()).Salida;

            // Act
            ResultadoComando r = await InterrumpirAsync(h, $"dd bs=4096 count=1 </dev/tty >'{leido}' 2>/dev/null & echo PUESTO; sleep 30");
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo \"$$\"", 20, 20).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => new FileInfo(leido).Length > 0, EsperasPrueba.LimiteShell);

            // Assert
            _ = (r.Estado, r.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso. No se pudo comprobar si algún programa de la orden seguía leyendo del terminal (el servidor no admitió otro canal): si la orden estaba preguntando algo, puede haber leído una línea de native_ssh. Compruébalo antes de seguir."));
            _ = (await File.ReadAllTextAsync(leido)).Should().MatchRegex("^#[0-9a-f]{32}\n$");
            _ = (siguiente.Salida, siguiente.Aviso).Should().Be((antes, null));
        }

        // Un servidor lejano, a más de 500 ms de ida y vuelta: la línea de recuperación se reenvía siempre, aunque la primera haya llegado
        // bien. Se ejecutan las dos, y el marcador de la segunda llega con la orden siguiente ya enviada. Varias cancelaciones seguidas, con
        // la orden en marcha o nada más mandarla (mientras aún puede llegar ese marcador): el shell es el mismo y ninguna salida lo enseña.
        [Fact]
        public async Task ConUnServidorLejano_VariasSeguidas_ElReenvioNoDejaNadaEnLasSalidas()
        {
            // Arrange
            HerramientasSsh h = Herramientas(isLejano: true);
            string antes = (await h.EjecutarAsync(Destino, "echo \"$$\"", 20, 20).ComoComando()).Salida;
            _relevo!.Latencia = TimeSpan.FromMilliseconds(350);
            List<ResultadoComando> cancelados = [];

            // Act
            for (int i = 0; i < 6; i++)
            {
                string id = (await h.EjecutarAsync(Destino, LoAtrapaYAcabaBien, 60, 0).ComoComando()).Id;
                await EsperasPrueba.EsperarHastaAsync(() => _escrituras.Count(e => e == SesionShell.EscrituraEnum.Comando) == i + 2);
                if (i % 2 == 0)
                    await EsperasPrueba.EsperarSalidaAsync(_gestor!, id, "PUESTO");
                _ = await h.CancelarAsync(id).ComoComando();
                cancelados.Add(await h.LeerSalidaAsync(id, desdeByte: 0, esperarSegundos: 30).ComoComando());
            }

            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo \"$$\"", 20, 20).ComoComando();
            ResultadoComando ultimo = await h.EjecutarAsync(Destino, "echo SIGUE", 20, 20).ComoComando();

            // Assert
            salida.WriteLine(string.Join('\n', cancelados.Select(c => $"{c.Estado} [{c.Salida}] {c.Aviso}")));
            _ = cancelados.Select(c => (c.Estado, c.Salida, c.Aviso)).Should().AllBeEquivalentTo((EstadoPeticionEnum.Cancelado, "PUESTO\n", "Cancelado: se envió Ctrl+C al proceso."));
            _ = _escrituras.Count(e => e == SesionShell.EscrituraEnum.Recuperacion).Should().Be(2 * cancelados.Count, "con esta latencia cada una se reenvía: si no, la prueba no mide nada");
            _ = (siguiente.Salida, siguiente.Aviso).Should().Be((antes, null));
            _ = (ultimo.Salida, ultimo.Aviso).Should().Be(("SIGUE\n", null));
        }

        // Con una trampa INT en la sesión, con la señal quitada del terminal, con otro proceso de la orden que lee y con otro shell delante:
        // 'previa' es lo que dejó una orden anterior. isConserva: la orden acaba, el shell es el mismo y se le escribe una sola línea; si
        // no, no se escribe nada y el canal se cierra.
        [Theory]
        [InlineData("trap 'echo TRAMPA' INT", "echo PUESTO; sleep 30", true)]
        [InlineData("trap 'echo TRAMPA' INT", LoAtrapaYAcabaBien, true)]
        [InlineData("trap 'echo TRAMPA' INT", "echo PUESTO; sleep 30; read -r x; echo \"LEIDO<$x>\"", false)]
        [InlineData("trap '' INT", "echo PUESTO; sleep 2", true)]
        [InlineData("trap '' INT", "echo PUESTO; sleep 1; read -r x; echo \"LEIDO<$x>\"", false)]
        [InlineData(":", "stty -isig; echo PUESTO; sleep 1; read -r x; echo \"LEIDO<$x>\"", false)]
        [InlineData(":", "stty intr ^X; echo PUESTO; sleep 1; read -r x; echo \"LEIDO<$x>\"", false)]
        [InlineData(":", "echo PUESTO; bash -c 'trap \"\" INT; read -r x </dev/tty; echo \"LEIDO<$x>\" >&2' | sleep 30", false)]
        [InlineData(":", "echo PUESTO; sleep 30 | bash -c 'trap \"\" INT; read -r x </dev/tty; echo \"LEIDO<$x>\"'", false)]
        [InlineData(":", "echo PUESTO; HISTFILE=/dev/null exec bash --noediting --norc --noprofile", false)]
        [InlineData(":", "echo PUESTO; HISTFILE=/dev/null script -q -c 'bash --norc --noprofile -i' /dev/null", false)]
        public async Task SegunQuienLeaElTerminal_SeEscribeUnaLineaONada(string previa, string orden, bool isConserva)
        {
            // Arrange
            HerramientasSsh h = Herramientas(TimeSpan.FromSeconds(4));
            string antes = (await h.EjecutarAsync(Destino, $"{previa}; echo \"$$\"", 20, 20).ComoComando()).Salida;

            // Act
            ResultadoComando r = await InterrumpirAsync(h, orden);
            SesionShell.EscrituraEnum?[] escrito = [.. TrasElCtrlC().TakeWhile(e => e is not (SesionShell.EscrituraEnum.Inicializacion or SesionShell.EscrituraEnum.Comando))];
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo \"$$\"", 20, 20).ComoComando();

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = r.Salida.Should().NotContain("LEIDO<");
            _ = escrito.Should().Equal(isConserva ? [SesionShell.EscrituraEnum.Recuperacion] : []);
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = (siguiente.Salida == antes).Should().Be(isConserva, $"antes [{antes}], después [{siguiente.Salida}]");
        }

        // Lo que acaba, aunque tarde: el shell es el mismo, con sus variables.
        [Theory]
        [InlineData("echo PUESTO; sleep 30")]
        [InlineData("echo PUESTO; while :; do :; done")]
        [InlineData("echo PUESTO; read -r x")]
        [InlineData(LoAtrapaYAcabaBien)]
        [InlineData("bash -c 'trap \"sleep 2; exit 0\" INT; echo PUESTO; sleep 30'")]
        public async Task LoQueAcabaTrasElCtrlC_ConservaElShell(string orden)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string antes = (await h.EjecutarAsync(Destino, "ns_propia=1; echo \"$$\"", 20, 20).ComoComando()).Salida.Trim();

            // Act
            ResultadoComando r = await InterrumpirAsync(h, orden);
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo \"$$ propia=$ns_propia\"", 20, 20).ComoComando();

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = siguiente.Salida.Should().Be($"{antes} propia=1\n");
        }

        // Lo que sigue vivo, sin leer del terminal, cuando el shell vuelve a su prompt: se escribe y el shell se conserva. Si es de la orden y puede
        // volver a leer (duerme en su trampa más de lo que se le mira, o espera con 'select', que no se ve), el aviso lo dice. Lo que se lanza con '&'
        // no puede, salvo si conserva el terminal, como el segundo de 'a & b &', y lo que dejó otra orden no cuenta. 'previa' es esa otra orden, que
        // acaba más de un segundo después de lanzarlo. Con 'env' porque bash 5.3 lanza lo de '< <( )' con SIGINT ignorada, y así no se puede atrapar.
        [Theory]
        [InlineData(":", "echo PUESTO; sleep 30", false)]
        [InlineData(":", "sleep 300 & echo PUESTO; sleep 30", false)]
        [InlineData("sleep 300 & sleep 301 & sleep 1.5", "echo PUESTO; sleep 30", false)]
        [InlineData(":", "sleep 300 & sleep 301 & echo PUESTO; sleep 30", true)]
        [InlineData(":", "read -r x < <(env --default-signal=INT bash -c 'trap \"sleep 20\" INT; echo PUESTO >/dev/tty; read -r y </dev/tty; read -r y </dev/tty')", true)]
        [InlineData(":", "read -r x < <(python3 -c 'import select, signal; signal.signal(signal.SIGINT, lambda *_: None); t = open(\"/dev/tty\", \"r+b\", 0); t.write(b\"PUESTO\\n\"); select.select([t], [], [])')", true)]
        public async Task LoQueSigueVivoSinLeer_ElAvisoLoDiceSiEsDeLaOrdenYPuedeVolverALeer(string previa, string orden, bool isAviso)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string antes = (await h.EjecutarAsync(Destino, "echo \"$$\"", 20, 20).ComoComando()).Salida;
            _ = await h.EjecutarAsync(Destino, previa, 20, 20).ComoComando();

            // Act
            ResultadoComando r = await InterrumpirAsync(h, orden);
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo \"$$\"", 20, 20).ComoComando();

            // Assert
            _ = (r.Estado, r.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso." + (isAviso
                ? " Sigue en marcha algo lanzado con la orden que puede leer del terminal: si estaba preguntando algo, puede haber leído una línea de native_ssh. Compruébalo antes de seguir."
                : "")));
            _ = (siguiente.Salida, siguiente.Aviso).Should().Be((antes, null));
        }
    }
}

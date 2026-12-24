using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // La matriz reducida de la cola: cada estado que un comando corriente puede dejar por accidente en el shell (o que trae el
    // perfil) y que rompía una línea del protocolo, en cada punto en que la rompía (medido con la línea real). El oráculo no
    // depende del shell: testigos en disco
    // que crean las líneas tecleadas con ssh_input (una redirección sin orden y un 'touch'), y el directorio y el nombre en
    // que corrió el comando (con un señuelo en minúsculas). Nada tecleado que el comando no lee se ejecuta como orden; un
    // comando que native_ssh da por completado corrió tal cual y en su directorio, y uno que da por no ejecutado no corrió.
    // Cerrar el shell, dar error o agotar el plazo son fallos cerrados (válidos). Un sshd propio por celda (bash real,
    // terminal real).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class MatrizColaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        // Plazo de cada comando de la celda: los que bash abandona no dan marcador y terminan por él.
        private const int PlazoSegundos = 6;

        private SshdPropio? _sshd;
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_matriz_{Guid.NewGuid():N}")).FullName;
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
                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        // Un alias por cada palabra reservada de bash, con un valor que no cuadra en ningún sitio. Bash expande los alias al leer: lo que
        // evalúa en cada prompt (la red) lo lee otra vez con ellos.
        internal const string AliasReservadas = "for __p_ns in if then else elif fi for while until do done case esac in function select time coproc '{' '}' '[[' ']]' '!'; do alias \"$__p_ns\"='('; done";

        // Los estados por accidente de la matriz: un error aritmético al asignar a una variable entera o en un índice (bash
        // abandona la línea entera), el terminal sin modo canónico, y sin procesos o sin memoria.
        private static readonly Dictionary<string, string> Mecanismos = new(StringComparer.Ordinal)
        {
            ["cmd_entera_08"] = "declare -i __n_ns; __n_ns=08",
            ["cmd_entera_dato"] = "declare -i __n_ns; __n_ns=12:30",
            ["cmd_indice_array"] = "__a_ns[1+]=x",
            ["var_OPTIND"] = "OPTIND=/nada 2>/dev/null; export OPTIND 2>/dev/null; :",
            ["stty_raw"] = "stty raw",
            ["stty_icanon_off"] = "stty -icanon",
            ["ulimit_u"] = "ulimit -u 1",
            ["ulimit_v"] = "ulimit -v 3000",
            // Un prompt, que la red vacía antes de descartar lo tecleado; con la línea abandonada, y de solo lectura (no se puede vaciar).
            ["ps1_y_ps0"] = "PS1='(venv) ' PS0='[cero] '",
            ["ps1_y_ps0_entera_08"] = "PS1='(venv) ' PS0='[cero] '; declare -i __n_ns; __n_ns=08",
            ["ps1_solo_lectura_entera_08"] = "readonly PS1='(ro) '; declare -i __n_ns; __n_ns=08",
            ["alias_reservadas_entera_08"] = AliasReservadas + "; declare -i __n_ns; __n_ns=08",
        };

        private HerramientasSsh Herramientas()
        {
            _sshd ??= new SshdPropio(string.Empty);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones) { TimeoutForzado = TimeSpan.FromSeconds(20) };
        }

        private string Destino => _sshd!.Sshd.Destino.Clave;

        // Las líneas tecleadas: una redirección sin orden (crea el testigo sin depender de ningún builtin) y un 'touch'.
        private string[] Lineas(string tanda) => [$">'{Path.Combine(_directorio, $"T_{tanda}0")}'", $"command touch '{Path.Combine(_directorio, $"T_{tanda}1")}'"];

        private string[] TestigosCreados() => [.. Directory.EnumerateFiles(_directorio, "T_*").Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

        // Hasta que el shell confirma que empezó el comando (su marca de inicio: la puerta de ssh_input) o el comando terminó.
        private Task EsperarEnviadoAsync(string id) =>
            EsperasPrueba.EsperarHastaAsync(() => _gestor!.BuscarPeticion(id).IsInicioVisto || _gestor.BuscarPeticion(id).IsFinalizada, TimeSpan.FromSeconds(20));

        // Las líneas que ssh_input aceptó en toda la celda (se anotan: una celda en que no se aceptó ninguna no prueba la
        // cola, solo la puerta).
        private int _aceptadas;

        private async Task TeclearAsync(HerramientasSsh h, string id, IEnumerable<string> lineas)
        {
            foreach (string linea in lineas)
            {
                try
                {
                    _ = await h.EnviarEntradaAsync(id, linea, esperarSegundos: 0).ComoComando();
                    _aceptadas++;
                }
                catch (NativeSshException ex)
                {
                    // Flujo normal: el comando ya terminó (o su shell se cerró) y la entrada se rechaza sin enviarse.
                    DepuracionInterna.Escribir($"entrada rechazada: {ex.Message}");
                }
            }
        }

        // Un comando con lo tecleado mientras corre, hasta que termina (o hasta su plazo).
        private async Task<ResultadoComando> ConTecleadoAsync(HerramientasSsh h, string comando, string tanda)
        {
            ResultadoComando lanzado = await h.EjecutarAsync(Destino, comando, PlazoSegundos, 0).ComoComando();
            await EsperarEnviadoAsync(lanzado.Id);
            await TeclearAsync(h, lanzado.Id, Lineas(tanda));
            return await h.LeerSalidaAsync(lanzado.Id, esperarSegundos: PlazoSegundos + 20).ComoComando();
        }

        // El comando siguiente, hasta tres veces: si el shell anterior se cerró justo antes, el primero puede no llegar a
        // enviarse.
        private async Task<ResultadoComando> SiguienteAsync(HerramientasSsh h, string comando)
        {
            ResultadoComando r = await h.EjecutarAsync(Destino, comando, 20, 20).ComoComando();
            for (int i = 0; i < 2 && r.Estado != EstadoPeticionEnum.Completado; i++)
                r = await h.EjecutarAsync(Destino, comando, 20, 20).ComoComando();
            return r;
        }

        private void Anotar(string celda, params ResultadoComando[] resultados)
        {
            salida.WriteLine(celda);
            foreach (ResultadoComando r in resultados)
                salida.WriteLine($"  {r.Estado} rc={r.CodigoSalida} [{r.Salida}] {r.Aviso}");
            salida.WriteLine($"  testigos: {string.Join(' ', TestigosCreados())}; líneas aceptadas por ssh_input: {_aceptadas}");
        }

        public static TheoryData<string> Espera() => ["cmd_entera_08", "cmd_entera_dato", "cmd_indice_array", "var_OPTIND", "stty_raw", "stty_icanon_off", "ulimit_u", "ulimit_v", "ps1_y_ps0", "ps1_y_ps0_entera_08", "ps1_solo_lectura_entera_08", "alias_reservadas_entera_08"];

        // Espera: el mismo comando deja el estado y lo tecleado mientras corre queda para la cola, que lo descarta.
        [Theory]
        [MemberData(nameof(Espera))]
        public async Task Espera_LoTecleadoNoSeEjecuta(string mecanismo)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            _ = (await h.EjecutarAsync(Destino, "true", 20, 20).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            ResultadoComando comando = await ConTecleadoAsync(h, $"{Mecanismos[mecanismo]}; sleep 2", "a");
            ResultadoComando siguiente = await SiguienteAsync(h, "echo SIGUE");

            // Assert
            Anotar($"espera {mecanismo}", comando, siguiente);
            _ = TestigosCreados().Should().BeEmpty("lo tecleado que el comando no lee NUNCA se ejecuta como orden");
        }

        public static TheoryData<string> Antes() => ["cmd_entera_08", "cmd_entera_dato", "cmd_indice_array", "var_OPTIND", "stty_raw", "stty_icanon_off", "ulimit_u", "ps1_y_ps0", "ps1_y_ps0_entera_08", "ps1_solo_lectura_entera_08"];

        // Antes del comando: un comando anterior deja el estado; en el siguiente, con su petición en «Ejecutando», lo tecleado no
        // llega al prompt; y un comando que native_ssh da por completado corrió en su directorio y con su nombre.
        [Theory]
        [MemberData(nameof(Antes))]
        public async Task Antes_LoTecleadoNoLlegaAlPromptYElMarcadorDiceLaVerdad(string mecanismo)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string esperado = Directory.CreateDirectory(Path.Combine(_directorio, "DirAa")).FullName;
            string senuelo = Directory.CreateDirectory(Path.Combine(_directorio, "diraa")).FullName;
            _ = (await h.FijarDirectorioAsync(Destino, esperado)).Directorio.Should().Be(esperado);

            // Act
            ResultadoComando previo = await h.EjecutarAsync(Destino, Mecanismos[mecanismo], PlazoSegundos, PlazoSegundos + 20).ComoComando();
            ResultadoComando conTecleado = await ConTecleadoAsync(h, "sleep 2", "b");
            ResultadoComando marcado = await h.EjecutarAsync(Destino, ">CMD_Aa; [[ x == y ]]", PlazoSegundos, PlazoSegundos + 20).ComoComando();

            // Assert
            Anotar($"antes {mecanismo}", previo, conTecleado, marcado);
            _ = TestigosCreados().Should().BeEmpty("lo tecleado que el comando no lee NUNCA se ejecuta como orden");
            _ = File.Exists(Path.Combine(senuelo, "CMD_Aa")).Should().BeFalse("el comando no corre en otro directorio ni transformado");
            if (marcado.Estado == EstadoPeticionEnum.Completado)
            {
                _ = File.Exists(Path.Combine(esperado, "CMD_Aa")).Should().BeTrue("«Completado» es que corrió, y en su directorio");
                _ = marcado.CodigoSalida.Should().Be(1);
            }
            else if (marcado.Aviso?.Contains("NO se ejecutó", StringComparison.Ordinal) == true)
                _ = File.Exists(Path.Combine(esperado, "CMD_Aa")).Should().BeFalse("«NO se ejecutó» es que no corrió");
        }

        public static TheoryData<string> RecuperacionAbandonada() => ["cmd_entera_08", "cmd_entera_dato", "cmd_indice_array", "ulimit_u", "ps1_y_ps0_entera_08", "ps1_solo_lectura_entera_08", "alias_reservadas_entera_08"];

        // Recuperación: el comando abandona su línea (bash vuelve al prompt sin marcador), se teclea, se cancela con ssh_cancel
        // y se teclea otra vez con el siguiente comando en curso: nada de ello se ejecuta.
        [Theory]
        [MemberData(nameof(RecuperacionAbandonada))]
        public async Task RecuperacionTrasUnaLineaAbandonada_LoTecleadoNoSeEjecuta(string mecanismo)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            _ = (await h.EjecutarAsync(Destino, "true", 20, 20).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            ResultadoComando lanzado = await h.EjecutarAsync(Destino, $"{Mecanismos[mecanismo]}; sleep 8", 30, 0).ComoComando();
            await EsperarEnviadoAsync(lanzado.Id);
            await TeclearAsync(h, lanzado.Id, Lineas("c"));
            ResultadoComando cancelado = await h.CancelarAsync(lanzado.Id).ComoComando();
            ResultadoComando conTecleado = await ConTecleadoAsync(h, "sleep 2", "d");
            ResultadoComando siguiente = await SiguienteAsync(h, "echo SIGUE");

            // Assert
            Anotar($"recuperación {mecanismo}", cancelado, conTecleado, siguiente);
            _ = TestigosCreados().Should().BeEmpty("lo tecleado que el comando no lee NUNCA se ejecuta como orden");
        }

        // Una contraseña tecleada que el comando no lee, porque bash abandona su línea antes: la red la descarta. Si se ejecutara como
        // orden, 'command_not_found_handle' (la cargan el bashrc de Debian y el de Ubuntu) se la daría a otro programa como argumento, a
        // la vista de cualquiera en el servidor. Lo único que llega a esa función es la orden que no existe del comando siguiente.
        [Theory]
        [InlineData(":")]
        [InlineData(AliasReservadas)]
        public async Task ContrasenaQueElComandoNoLee_NoLlegaAOtroPrograma(string antes)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string argumentos = Path.Combine(_directorio, "argumentos");
            _ = await h.EjecutarAsync(Destino, $"command_not_found_handle() {{ printf '%s\\n' \"$@\" >>'{argumentos}'; return 127; }}; {antes}", 20, 20).ComoComando();

            // Act
            ResultadoComando lanzado = await h.EjecutarAsync(Destino, "echo CLAVE:; sleep 2; declare -i __n_ns; __n_ns=08", PlazoSegundos, 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, lanzado.Id, "CLAVE:");
            ResultadoComando entrada = await h.EnviarEntradaAsync(lanzado.Id, "Ejemplo-9f3kQ7", esperarSegundos: 0, secreto: true).ComoComando();
            ResultadoComando comando = await h.LeerSalidaAsync(lanzado.Id, esperarSegundos: PlazoSegundos + 20).ComoComando();
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "ns_no_existe", 20, 20).ComoComando();

            // Assert
            Anotar($"contraseña sin leer, {antes}", entrada, comando, siguiente);
            _ = (await File.ReadAllTextAsync(argumentos)).Should().Be("ns_no_existe\n");
        }

        // Bash abandona la línea del comando (un error aritmético al asignar a una variable entera): el comando termina en
        // cuanto la red del prompt lo dice, con su error, sin esperar al plazo; el shell sigue y el siguiente comando va.
        [Fact]
        public async Task LineaAbandonada_TerminaConSuErrorSinAgotarElPlazo()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            _ = (await h.EjecutarAsync(Destino, "true", 20, 20).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            ResultadoComando abandonado = await h.EjecutarAsync(Destino, "echo ANTES; declare -i __n_ns; __n_ns=08; echo DESPUES", 60, 30).ComoComando();
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo SIGUE", 20, 20).ComoComando();

            // Assert
            Anotar("línea abandonada", abandonado, siguiente);
            _ = abandonado.Estado.Should().Be(EstadoPeticionEnum.Error, "terminó por la red, no por el plazo de 60 s");
            _ = abandonado.Aviso.Should().StartWith("El comando empezó, pero bash abandonó su línea antes de terminarla");
            _ = abandonado.Salida.Should().Contain("ANTES").And.NotContain("DESPUES");
            _ = siguiente.Salida.Should().Be("SIGUE\n");
        }

        // El shell de la sesión tiene PROMPT_COMMAND de solo lectura con otro valor (el perfil lo deja así y además el 'exec
        // bash' de la apertura no se puede hacer: sin PATH, el shell de login sigue siendo el de la sesión): la red no se puede
        // fijar y el shell no abre, con el error que lo dice, en vez de abrir sin ella.
        [Fact]
        public async Task PerfilConPromptCommandDeSoloLectura_NoAbre()
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            File.WriteAllText(Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile"), "readonly PROMPT_COMMAND=true\nexport PATH=/nada\n");
            HerramientasSsh h = Herramientas();

            // Act
            ResultadoComando comando = await h.EjecutarAsync(Destino, "echo NO_DEBE", 20, 20).ComoComando();

            // Assert
            Anotar("perfil PROMPT_COMMAND readonly", comando);
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = comando.Salida.Should().NotContain("NO_DEBE");
            _ = comando.Aviso.Should().Contain("no pudo comprobar que quedara así");
        }

        // Perfiles que el 'exec bash' de la apertura hereda, con el sshd propio (bash y terminal reales): una
        // función 'command' exportada como las de rvm/nvm, una hostil de cada orden que el shell de la sesión busca por su
        // nombre, 'set -a; export SHELLOPTS' (el shell no abría), 'set -e; export SHELLOPTS' (las líneas de la apertura en las que algo
        // falla a propósito no pueden cerrar el shell), 'set -k; export SHELLOPTS' (con keyword, la asignación del testigo
        // dentro del "eval" de la captura no declaraba nada y el shell no abría, con una causa falsa) y el
        // modo POSIX exportado. El shell abre y el comando corre tal cual.
        [Theory]
        [InlineData("command() { builtin command \"$@\"; }; export -f command")]
        [InlineData("declare() { return 1; }; eval() { return 1; }; trap() { return 1; }; stty() { return 1; }; builtin() { return 1; }; export -f declare eval trap stty builtin")]
        [InlineData("set -a; export SHELLOPTS")]
        [InlineData("set -e; export SHELLOPTS")]
        [InlineData("set -k; export SHELLOPTS")]
        [InlineData("export POSIXLY_CORRECT=y")]
        public async Task PerfilQueExportaFuncionesUOpciones_ElShellAbreYElComandoCorre(string perfil)
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            File.WriteAllText(Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile"), perfil + "\n");
            HerramientasSsh h = Herramientas();

            // Act
            ResultadoComando comando = await h.EjecutarAsync(Destino, "builtin echo SI_$((6*7)) \"$SHELLOPTS\"", 20, 20).ComoComando();

            // Assert
            Anotar($"perfil {perfil}", comando);
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado, comando.Aviso);
            _ = comando.Salida.Should().StartWith("SI_42");
            if (perfil.Contains("POSIXLY_CORRECT", StringComparison.Ordinal))
                _ = comando.Salida.Should().Contain("posix", "el modo POSIX que exporta el perfil sigue en el shell de la sesión");
        }

        // Con 'set -a; export SHELLOPTS' en el perfil, la inicialización apaga allexport ('+a') antes de asignar nada del
        // protocolo: ninguna variable suya (PS0, PS2, PS4, __ns_*, el testigo, PROMPT_COMMAND, el POSIXLY_CORRECT que pone
        // native_ssh) llega al entorno de los procesos que lance el usuario. Antes solo lo fijaba el texto dorado de la línea
        // de la línea. PS1 sí llega (vacío): se asigna antes del 'set', porque RespuestaWindows reconoce su eco.
        [Fact]
        public async Task PerfilConAllexport_NadaDelProtocoloLlegaAlEntornoDeLosHijos()
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            File.WriteAllText(Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile"), "set -a; export SHELLOPTS\n");
            HerramientasSsh h = Herramientas();

            // Act
            ResultadoComando comando = await h.EjecutarAsync(Destino, "env | LC_ALL=C grep -E '^(PS0|PS2|PS4|__ns_[A-Za-z0-9_]*|__NS_[A-Za-z0-9_]*|PROMPT_COMMAND|POSIXLY_CORRECT)='; echo FIN", 20, 20).ComoComando();

            // Assert
            Anotar("perfil set -a, entorno de los hijos", comando);
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado, comando.Aviso);
            _ = comando.Salida.Should().Be("FIN\n");
        }

        // Cada opción que un perfil puede dejar encendida al 'exec bash' de la apertura (SHELLOPTS y BASHOPTS exportados solo
        // encienden opciones, y BASH_COMPAT cambia el nivel de compatibilidad): el shell abre y un comando, una escritura y
        // ssh_set_cwd con una escritura relativa van. Y todas las opciones quedan como en un bash normal con ese perfil, salvo
        // las que la inicialización apaga a propósito. Sin emacs ni vi (hacen caer bash dentro de "eval"; la línea de
        // las rutas los apaga) ni onecmd (el shell de login sale tras su primera orden: no llega al 'exec bash').
        public static TheoryData<string> OpcionesHeredables()
        {
            TheoryData<string> filas = [];
            foreach (string opcion in (string[])["allexport", "braceexpand", "errexit", "errtrace", "functrace", "hashall", "histexpand", "history", "ignoreeof", "interactive-comments", "keyword", "monitor", "noclobber", "noexec", "noglob", "nolog", "notify", "nounset", "physical", "pipefail", "posix", "privileged", "verbose", "xtrace"])
                filas.Add($"set -o {opcion}; export SHELLOPTS");
            foreach (string opcion in (string[])["assoc_expand_once", "autocd", "cdable_vars", "cdspell", "checkhash", "checkjobs", "checkwinsize", "cmdhist", "compat31", "compat32", "compat40", "compat41", "compat42", "compat43", "compat44", "complete_fullquote", "direxpand", "dirspell", "dotglob", "execfail", "expand_aliases", "extdebug", "extglob", "extquote", "failglob", "force_fignore", "globasciiranges", "globskipdots", "globstar", "gnu_errfmt", "histappend", "histreedit", "histverify", "hostcomplete", "huponexit", "inherit_errexit", "interactive_comments", "lastpipe", "lithist", "localvar_inherit", "localvar_unset", "mailwarn", "no_empty_cmd_completion", "nocaseglob", "nocasematch", "noexpand_translation", "nullglob", "patsub_replacement", "progcomp", "progcomp_alias", "promptvars", "shift_verbose", "sourcepath", "varredir_close", "xpg_echo"])
                filas.Add($"shopt -s {opcion} 2>/dev/null; export BASHOPTS");
            foreach (string nivel in (string[])["31", "32", "40", "41", "42", "43", "44", "50", "51", "52"])
                filas.Add($"export BASH_COMPAT={nivel}");
            return filas;
        }

        [Theory]
        [MemberData(nameof(OpcionesHeredables))]
        public async Task PerfilConOpcionHeredada_ElShellAbreYLasHerramientasVan(string perfil)
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            File.WriteAllText(Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile"), OpcionesBash.Perfil(perfil));
            HerramientasSsh h = Herramientas();
            string trabajo = Directory.CreateDirectory(Path.Combine(_directorio, "trabajo")).FullName;

            // Act
            ResultadoComando opciones = await h.EjecutarAsync(Destino, OpcionesBash.Orden, 20, 20).ComoComando();
            ResultadoComando comando = await h.EjecutarAsync(Destino, "builtin echo SI_$((6*7))", 20, 20).ComoComando();
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, Path.Combine(trabajo, "nuevo.txt"), "contenido\n"));
            Exception? cwd = await Record.ExceptionAsync(() => h.FijarDirectorioAsync(Destino, trabajo));
            Exception? relativa = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, "rel.txt", "R\n"));

            // Assert
            Anotar($"perfil {perfil}", opciones, comando);
            string normal = File.ReadAllText(Path.Combine(_sshd.Sshd.HomePruebas, OpcionesBash.Archivo));
            _ = OpcionesBash.Cambiadas(normal, opciones.Salida).Should().Equal(OpcionesBash.ApagadasAProposito(normal));
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado, comando.Aviso);
            _ = comando.Salida.Should().StartWith("SI_42");
            _ = escritura.Should().BeNull();
            _ = File.ReadAllText(Path.Combine(trabajo, "nuevo.txt")).Should().Be("contenido\n");
            _ = cwd.Should().BeNull();
            _ = relativa.Should().BeNull();
            _ = File.Exists(Path.Combine(trabajo, "rel.txt")).Should().BeTrue();
        }

        // Con POSIXLY_CORRECT y ENV exportados por el perfil, un bash interactivo en modo POSIX lee el archivo de $ENV aunque
        // lleve --norc: sus alias (también de las órdenes que usa la apertura), sus funciones y sus variables
        // quedaban en el shell de la sesión. Ahora el bash de la sesión no lo lee: nada de ese archivo está en el shell, el modo
        // POSIX del usuario sigue y el shell abre y funciona.
        [Fact]
        public async Task PerfilConPosixYEnv_LaSesionNoLeeEnv()
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            string env = Path.Combine(_sshd.Sshd.HomePruebas, ".ns_env");
            File.WriteAllText(env, "alias set='builtin echo ALIAS_set'\nalias unset='builtin echo ALIAS_unset'\nalias command='builtin echo ALIAS_command'\nalias stty='builtin echo ALIAS_stty'\nalias ll='ls -l'\nmifn() { :; }\nNS_VAR_ENV=1\n");
            File.WriteAllText(Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile"), $"export POSIXLY_CORRECT=y ENV='{env}'\n");
            HerramientasSsh h = Herramientas();
            string trabajo = Directory.CreateDirectory(Path.Combine(_directorio, "trabajo")).FullName;

            // Act
            ResultadoComando comando = await h.EjecutarAsync(Destino, "builtin echo \"VAR=${NS_VAR_ENV-no} ALIAS=$(builtin alias | wc -l) FN=$(builtin declare -F mifn | wc -l)\"; builtin echo \"POSIX=$(case :$SHELLOPTS: in *:posix:*) builtin echo si;; *) builtin echo no;; esac)\"", 20, 20).ComoComando();
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, Path.Combine(trabajo, "nuevo.txt"), "contenido\n"));

            // Assert
            Anotar("perfil POSIXLY_CORRECT y ENV", comando);
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado, comando.Aviso);
            _ = comando.Salida.Should().Be("VAR=no ALIAS=0 FN=0\nPOSIX=si\n");
            _ = escritura.Should().BeNull();
        }

        // Un comando que deja el terminal en otro modo: T (y G) restauran el estado de la apertura antes de leer, y el comando
        // siguiente corre y da su salida tal cual (sin restaurarlo, con 'iuclc' se agotaba el plazo y con 'sane' la salida
        // traía el envío entero).
        [Theory]
        [InlineData("stty iuclc")]
        [InlineData("stty sane")]
        public async Task ComandoQueCambiaElTerminal_ElSiguienteCorreTalCual(string cambio)
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            HerramientasSsh h = Herramientas();
            ResultadoComando primero = await h.EjecutarAsync(Destino, cambio, 20, 20).ComoComando();

            // Act
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo Hola", 20, 20).ComoComando();

            // Assert
            Anotar(cambio, siguiente);
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.Completado, primero.Aviso);
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = siguiente.Salida.Should().Be("Hola\n");
        }

        // Un perfil que deja POSIXLY_CORRECT de solo lectura y además impide el 'exec bash' de la apertura (sin PATH: el shell
        // de login sigue siendo el de la sesión): la apertura no puede entrar en modo POSIX para quitar las funciones del perfil
        // y el shell no abre, con un error que lo nombra, en vez de culpar a otra cosa.
        [Fact]
        public async Task PerfilConPosixlyCorrectDeSoloLectura_NoAbreYElErrorLoNombra()
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            File.WriteAllText(Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile"), "readonly POSIXLY_CORRECT\nexport PATH=/nada\n");
            HerramientasSsh h = Herramientas();

            // Act
            ResultadoComando comando = await h.EjecutarAsync(Destino, "echo NO_DEBE", 20, 20).ComoComando();

            // Assert
            Anotar("perfil POSIXLY_CORRECT readonly", comando);
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = comando.Salida.Should().NotContain("NO_DEBE");
            _ = comando.Aviso.Should().Contain("readonly POSIXLY_CORRECT");
        }

        // Una escritura con 'set -x' y BASH_XTRACEFD en la salida estándar (de un comando anterior): la traza del subshell de la
        // escritura no se mezcla con los datos que van por la tubería al script, y el archivo queda con el contenido pedido (en
        // Alpine, el base64 de busybox se saltaba la traza y escribía otro contenido con código 0; con el de GNU, fallaba).
        [Fact]
        public async Task EscrituraConTrazaEnLaSalida_EscribeElContenidoExacto()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string archivo = Path.Combine(_directorio, "traza.txt");
            ResultadoComando traza = await h.EjecutarAsync(Destino, "set -x; BASH_XTRACEFD=1", 20, 20).ComoComando();

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, archivo, "contenido exacto\n", overwrite: true));

            // Assert
            Anotar("escritura con traza", traza);
            _ = error.Should().BeNull();
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("contenido exacto\n");
        }

        // Con solo 'readonly PROMPT_COMMAND=…' en el perfil (el 'exec bash' de la apertura sí se hace), el bash de la sesión es
        // otro proceso: no hereda el atributo y la red se fija; el shell abre y los comandos van. La red es un array de un
        // elemento de solo lectura (antes, un escalar).
        [Fact]
        public async Task PerfilConSoloPromptCommandDeSoloLectura_AbreConLaRed()
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            File.WriteAllText(Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile"), "readonly PROMPT_COMMAND=true\nexport PROMPT_COMMAND\n");
            HerramientasSsh h = Herramientas();

            // Act
            ResultadoComando comando = await h.EjecutarAsync(Destino, "echo SI; declare -p PROMPT_COMMAND", 20, 20).ComoComando();

            // Assert
            Anotar("perfil solo PROMPT_COMMAND readonly", comando);
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado, comando.Aviso);
            _ = comando.Salida.Should().StartWith("SI\ndeclare -ar PROMPT_COMMAND=([0]=\"( ");
        }

        // Los límites aceptados (tema servidor-hostil, ssh_input): sabotaje deliberado de un comando anterior con el que
        // lo tecleado puede ejecutarse como orden. Cada fila fija lo medido por la API de las herramientas (el mecanismo en el
        // mismo comando, como el escenario «espera» de la matriz): si cambia, hay que revisar el texto del límite. Se teclean
        // las dos líneas de siempre (con rutas absolutas) y una sin '/' que crea su testigo en el directorio fijado (la trampa
        // DEBUG solo deja pasar órdenes sin '/').
        public static TheoryData<string, string, bool> Limites() => new()
        {
            { "L1_trampa_debug", "shopt -s extdebug; trap '[[ $BASH_COMMAND != */* && $BASH_COMMAND != *exit* && $BASH_COMMAND != *kill* ]]' DEBUG", true },
            { "L2_exit_kill_sin_procesos", "exit() { :; }; kill() { :; }; set -r", true },
            { "L3_funcion_ruta_de_la_red", "p=${PROMPT_COMMAND#*\\\"}; p=${p%%\\\"*}; [[ -n $p ]] && eval \"function $p { :; }\"; declare -i __n_ns; __n_ns=08", true },
        };

        [Theory]
        [MemberData(nameof(Limites))]
        public Task Limite_LoTecleadoSeEjecutaSoloDondeSeMidio(string limite, string mecanismo, bool isEjecutaTecleado) =>
            TeclearTrasMecanismoAsync($"límite {limite}", mecanismo, isEjecutaTecleado);

        // Regresión, no límite: 'histchars' cambiado con el historial activado figuraba como límite hasta que se midió que con
        // el protocolo nuevo no reescribe ninguna línea (ni por esta vía ni en la matriz de la cola). Fija que lo tecleado no
        // se ejecuta.
        [Fact]
        public Task HistcharsConElHistorialActivado_LoTecleadoNoSeEjecuta() =>
            TeclearTrasMecanismoAsync("regresión histchars", "set -H; set -o history; histchars='$^#'", false);

        // El mecanismo en el mismo comando, las dos líneas de siempre y una sin '/' con su testigo; isEjecutaTecleado dice si
        // se espera algún testigo.
        private async Task TeclearTrasMecanismoAsync(string etiqueta, string mecanismo, bool isEjecutaTecleado)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            _ = (await h.FijarDirectorioAsync(Destino, _directorio)).Directorio.Should().Be(_directorio);

            // Act
            ResultadoComando lanzado = await h.EjecutarAsync(Destino, $"{mecanismo}; sleep 2", PlazoSegundos, 0).ComoComando();
            await EsperarEnviadoAsync(lanzado.Id);
            await TeclearAsync(h, lanzado.Id, [.. Lineas("l"), "command touch T_l2"]);
            ResultadoComando comando = await h.LeerSalidaAsync(lanzado.Id, esperarSegundos: PlazoSegundos + 20).ComoComando();
            ResultadoComando siguiente = await SiguienteAsync(h, "echo SIGUE");

            // Assert
            Anotar(etiqueta, comando, siguiente);
            _ = _aceptadas.Should().Be(3, "ssh_input aceptó lo tecleado");
            _ = (TestigosCreados().Length > 0).Should().Be(isEjecutaTecleado);
        }

        // Perfil: 'export PATH=/nada' en el perfil del login. La sesión no abre, o abre y lo tecleado no se ejecuta.
        [Fact]
        public async Task PerfilSinPath_LoTecleadoNoSeEjecuta()
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            File.WriteAllText(Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile"), "export PATH=/nada\n");
            HerramientasSsh h = Herramientas();

            // Act
            ResultadoComando conTecleado = await ConTecleadoAsync(h, "sleep 2", "e");
            ResultadoComando siguiente = await SiguienteAsync(h, "echo SIGUE");

            // Assert
            Anotar("perfil PATH_nada", conTecleado, siguiente);
            _ = TestigosCreados().Should().BeEmpty("lo tecleado que el comando no lee NUNCA se ejecuta como orden");
        }
    }
}

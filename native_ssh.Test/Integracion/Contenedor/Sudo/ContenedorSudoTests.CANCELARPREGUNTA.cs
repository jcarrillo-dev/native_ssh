using System.Globalization;
using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Interrumpir una orden no contesta a la pregunta que venga detrás, en el bash de Debian, de CentOS 7 (4.2) y de Alpine, y con
    // las dos formas de interrumpir (CancelarSinContestarTests, con el bash de esta máquina).
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, false)]
        [InlineData(ContenedorSudo.Debian, true)]
        [InlineData(CentOs7, false)]
        [InlineData(CentOs7, true)]
        [InlineData(ContenedorSudo.Alpine, false)]
        [InlineData(ContenedorSudo.Alpine, true)]
        public async Task PreguntaTrasLoInterrumpido_NadieLaContesta(string distro, bool isPlazo)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string valioso = $"{entorno.DirectorioUsuario}/valioso";
            _ = entorno.Servidor.ComoUsuario("printf 'datos\\n' > \"$1\"", valioso);

            // Act: lo de delante atrapa el Ctrl+C y acaba bien, así que el shell sigue con la pregunta. Con '&&' solo borra si alguien contesta.
            string id = (await h.EjecutarAsync(entorno.Destino, $"bash -c 'trap \"exit 0\" INT; echo PUESTO; sleep 30'; read -r -p '¿Borrar? [S/n] ' r && case $r in n|N) ;; *) rm -f '{valioso}' ;; esac", isPlazo ? 4 : 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(entorno.Gestor, id, "PUESTO");
            if (!isPlazo)
                _ = await h.CancelarAsync(id).ComoComando();
            ResultadoComando r = await h.LeerSalidaAsync(id, desdeByte: 0, esperarSegundos: 30).ComoComando();
            string queda = entorno.Servidor.ComoUsuario("cat -- \"$1\" 2>&1 || true", valioso);

            // Assert
            salida.WriteLine($"{distro}: {r.Estado} [{r.Salida}] {r.Aviso}\nqueda: {queda}");
            _ = r.Estado.Should().Be(isPlazo ? EstadoPeticionEnum.TiempoAgotado : EstadoPeticionEnum.Cancelado);
            _ = r.Salida.Should().Contain("¿Borrar? [S/n] ", "el shell llegó a la pregunta: si no, la prueba no mide nada");
            _ = queda.Should().Be("datos\n", "nadie contestó a la pregunta");
        }

        // Hasta bash 5.1, el SIGHUP hace correr la trampa EXIT de la sesión. La limpieza que lance tiene que acabar al cerrar el canal: sin
        // SIGKILL, y sin que le llegue el SIGHUP a ella. isPausa: con el guion del cierre a mano y 0,3 s detrás de cada señal; con dos seguidas,
        // la segunda, al grupo, mataba al programa que la limpieza acababa de lanzar.
        [TheoryContenedor]
        [InlineData(CentOs7, false)]
        [InlineData(Rocky8, false)]
        [InlineData(Ubuntu2004, false)]
        [InlineData(ContenedorSudo.Ubi, false)]
        [InlineData(Rocky8, true)]
        [InlineData(ContenedorSudo.Ubi, true)]
        public async Task CerrarElCanal_LaLimpiezaConTrapExitAcaba(string distro, bool isPausa)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string hecho = $"{entorno.DirectorioUsuario}/hecho";
            string[] ids = (await h.EjecutarAsync(entorno.Destino, "echo $$ $PPID", 30, 30).ComoComando()).Salida.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
            string id = (await h.EjecutarAsync(entorno.Destino, $"trap 'bash -c \"sleep 1.2; echo limpio >{hecho}\"' EXIT; bash -c 'trap \"\" INT; echo PUESTO; sleep 30'", 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(entorno.Gestor, id, "PUESTO");

            // Act
            if (isPausa)
                _ = await entorno.Gestor.EjecutarExecAsync(entorno.Destino, $"kill() {{ builtin kill \"$@\"; local s=$?; [[ $1 == -0 ]] || sleep 0.3; return $s; }}; {ConstructorComando.ScriptColgar(new IdentidadShell(int.Parse(ids[0], CultureInfo.InvariantCulture), int.Parse(ids[1], CultureInfo.InvariantCulture), Guid.Empty))}", EsperasPrueba.LimiteShell, CancellationToken.None);
            else
                salida.WriteLine((await h.CancelarAsync(id).ComoComando()).Aviso ?? string.Empty);
            string leido = entorno.Servidor.ComoUsuario("i=0; while [ ! -s \"$1\" ] && [ $i -lt 40 ]; do sleep 0.1; i=$((i+1)); done; cat -- \"$1\" 2>&1 || true", hecho);

            // Assert
            _ = leido.Should().Be("limpio\n");
        }

        // Con sudo delante no se le puede mandar el SIGHUP: al cerrarse el terminal, su 'read' acaba y a veces sigue antes de recibir el del
        // núcleo (medido con carga: 126 de 619). El aviso lo dice.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(CentOs7)]
        public async Task CerrarElCanal_ConSudoDelante_ElAvisoDiceQueAunPuedeSeguir(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            _ = entorno.Servidor.Root("mkdir -p /etc/sudoers.d; printf '%s ALL=(ALL) NOPASSWD: ALL\\n' \"$1\" > /etc/sudoers.d/ns_pregunta; chmod 440 /etc/sudoers.d/ns_pregunta", entorno.Servidor.Usuario);
            try
            {
                // Act
                string id = (await h.EjecutarAsync(entorno.Destino, "bash -c 'trap \"exit 0\" INT; echo PUESTO; sleep 30'; sudo -n bash -c 'read -r -p \"¿Borrar? [S/n] \" r'", 60, 0).ComoComando()).Id;
                await EsperasPrueba.EsperarSalidaAsync(entorno.Gestor, id, "PUESTO");
                _ = await h.CancelarAsync(id).ComoComando();
                ResultadoComando r = await h.LeerSalidaAsync(id, desdeByte: 0, esperarSegundos: 30).ComoComando();

                // Assert
                salida.WriteLine($"{distro}: [{r.Salida}] {r.Aviso}");
                _ = r.Salida.Should().Contain("¿Borrar? [S/n] ", "el shell llegó a la pregunta de sudo: si no, la prueba no mide nada");
                _ = r.Aviso.Should().Contain("El programa, o parte de lo que va detrás de una orden que espera algo del terminal");
            }
            finally
            {
                _ = entorno.Servidor.Root("rm -f /etc/sudoers.d/ns_pregunta");
            }
        }

        // Una orden que deja a la sesión casi sin descriptores: en bash 4.2, la cola no podía abrir /proc para mirar de quién cuelga, se creía
        // huérfana y salía callada. Todas las órdenes siguientes, hechas, se daban por no ejecutadas hasta un reset.
        [TheoryContenedor]
        [InlineData(CentOs7)]
        [InlineData(ContenedorSudo.Debian)]
        public async Task ConPocosDescriptoresEnLaSesion_LasOrdenesDanSuResultado(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            _ = await h.EjecutarAsync(entorno.Destino, "ulimit -n 10", 30, 30).ComoComando();

            // Act
            ResultadoComando[] r = [await h.EjecutarAsync(entorno.Destino, "echo uno", 30, 30).ComoComando(), await h.EjecutarAsync(entorno.Destino, "(exit 3)", 30, 30).ComoComando()];

            // Assert
            _ = r.Select(x => (x.Estado, x.CodigoSalida, x.Salida, x.Aviso)).Should().Equal((EstadoPeticionEnum.Completado, 0, "uno\n", null), (EstadoPeticionEnum.Completado, 3, "", null));
        }

        // El SIGHUP de antes de cerrar llega también al programa de delante. Con una trampa HUP en la sesión, bash no se lo pasa y espera a que
        // acabe para hacerla correr: sin él, seguían los dos vivos y sin terminal hasta que el programa terminara solo (aquí, 30 s).
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(CentOs7)]
        public async Task CerrarElCanal_ElProgramaDeDelanteSeCierraYLaLimpiezaCorre(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string hecho = $"{entorno.DirectorioUsuario}/hecho";
            string programa = $"{entorno.DirectorioUsuario}/programa";
            _ = entorno.Servidor.ComoUsuario("printf '%s\\n' \"trap '' INT\" \"trap 'sleep 1; echo programa >>$2; exit 0' HUP\" 'echo PUESTO' 'i=0; while [ $i -lt 300 ]; do sleep 0.1; i=$((i+1)); done' > \"$1\"", programa, hecho);

            // Act
            string id = (await h.EjecutarAsync(entorno.Destino, $"trap 'echo sesion >>{hecho}; exit' HUP; bash {programa}", 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(entorno.Gestor, id, "PUESTO");
            salida.WriteLine((await h.CancelarAsync(id).ComoComando()).Aviso ?? string.Empty);
            string leido = entorno.Servidor.ComoUsuario("i=0; while ! grep -q sesion \"$1\" 2>/dev/null && [ $i -lt 50 ]; do sleep 0.1; i=$((i+1)); done; cat -- \"$1\" 2>&1 || true", hecho);

            // Assert
            _ = leido.Should().Be("programa\nsesion\n");
        }

        // Un programa del usuario puesto en el pid de la sesión con 'exec' y que ignora SIGHUP a propósito sigue vivo al cerrar el canal, suelte
        // el terminal (nohup) o no. SIGKILL a todo lo que siguiera en ese pid lo mataba. Uno que la atrapa puede seguir en cuanto la atiende (en modo
        // posix corta su 'read') y haber acabado cuando se mira si queda vivo. El aviso dice en los tres que puede seguir en marcha.
        [TheoryContenedor]
        [InlineData("trap '' INT; echo PUESTO; exec nohup bash -c 'sleep 8; echo sigue >{0}' >/dev/null 2>&1")]
        [InlineData("trap '' HUP INT; echo PUESTO; exec bash -c 'sleep 8; echo sigue >{0}'")]
        [InlineData("trap '' INT; echo PUESTO; exec bash --posix -c 'trap : HUP; read -r x; echo sigue >{0}'")]
        public async Task CerrarElCanal_UnProgramaPuestoConExecQueIgnoraSighup_SigueVivo(string orden)
        {
            // Arrange
            await using Entorno entorno = Preparar(ContenedorSudo.Debian);
            HerramientasSsh h = entorno.Herramientas();
            string vivo = $"{entorno.DirectorioUsuario}/vivo";

            // Act
            string id = (await h.EjecutarAsync(entorno.Destino, orden.Replace("{0}", vivo, StringComparison.Ordinal), 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(entorno.Gestor, id, "PUESTO");
            ResultadoComando r = await h.CancelarAsync(id).ComoComando();
            salida.WriteLine(r.Aviso ?? string.Empty);
            string leido = entorno.Servidor.ComoUsuario("i=0; while [ ! -s \"$1\" ] && [ $i -lt 80 ]; do sleep 0.1; i=$((i+1)); done; cat -- \"$1\" 2>&1 || true", vivo);

            // Assert
            _ = leido.Should().Be("sigue\n");
            _ = r.Aviso.Should().Contain("El programa, o parte de lo que va detrás de una orden que espera algo del terminal");
        }

        // Un programa que atrapa el Ctrl+C y vuelve a preguntar, hasta tres veces. A lo que no es un «n» responde como si fuera un sí: con que
        // no le llegue un Enter no basta.
        private const string QuePregunta = """
            trap : INT
            for i in 1 2 3; do
              if read -r -p '¿Borrar? [S/n] ' r </dev/tty 2>/dev/tty; then
                printf '<%s>\n' "$r" >>"$0.leido"
                case $r in n|N) ;; *) : >"$0.borrado" ;; esac
              fi
            done

            """;

        // Las formas en que bash vuelve a su prompt sin esperar a ese programa: dentro de un '$( )', en bash 4.4 y 5.0 (desde la 5.1 lo espera);
        // dentro de un '< <( )' y de fondo, en todas.
        public static TheoryData<string, string> ProgramasQueSiguenVivos()
        {
            TheoryData<string, string> casos = [];
            foreach (string distro in (string[])[Rocky8, Ubuntu2004])
                foreach (string forma in (string[])["x=$(bash {0})", "x=`bash {0}`", "f() {{ local x=$(bash {0}); }}; f", "if [ \"$(bash {0})\" = si ]; then :; fi", "echo \"$(bash {0})\""])
                    casos.Add(distro, forma);
            foreach (string distro in (string[])[ContenedorSudo.Debian, ContenedorSudo.Alpine, ContenedorSudo.CentOs, ContenedorSudo.Ubi, Rocky8, Ubuntu2004, CentOs7])
                casos.Add(distro, "read -r x < <(bash {0})");
            foreach (string distro in (string[])[ContenedorSudo.Debian, ContenedorSudo.Alpine, CentOs7])
                casos.Add(distro, "bash {0} & sleep 30");
            return casos;
        }

        // Si un programa de la orden sigue vivo y leyendo del terminal cuando el shell vuelve a su prompt, no le llega nada de native_ssh: ni la
        // línea de recuperación ni el principio de la orden siguiente, que además se quedaba sin empezar. El canal se cierra, el aviso lo dice
        // y la orden siguiente corre en un shell nuevo.
        [TheoryContenedor]
        [MemberData(nameof(ProgramasQueSiguenVivos))]
        public async Task ProgramaQueSigueVivoTrasElCtrlC_NoRecibeNadaYLaOrdenSiguienteCorre(string distro, string forma)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string programa = $"{entorno.DirectorioUsuario}/programa";
            _ = entorno.Servidor.ComoUsuario("printf %s \"$2\" > \"$1\"", programa, QuePregunta.ReplaceLineEndings("\n"));

            // Act
            string id = (await h.EjecutarAsync(entorno.Destino, string.Format(CultureInfo.InvariantCulture, forma, programa), 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(entorno.Gestor, id, "[S/n] ");
            ResultadoComando cancelado = await h.CancelarAsync(id).ComoComando();
            ResultadoComando siguiente = await h.EjecutarAsync(entorno.Destino, "echo SIGUE", 8, 20).ComoComando();
            string recibido = entorno.Servidor.ComoUsuario("cat -- \"$1.leido\" 2>/dev/null; [ ! -e \"$1.borrado\" ] || echo BORRADO", programa);

            // Assert
            salida.WriteLine($"{distro}: {cancelado.Estado} {cancelado.Aviso}\nrecibido: [{recibido}]\nsiguiente: {siguiente.Estado} [{siguiente.Salida}] {siguiente.Aviso}");
            using AssertionScope condiciones = new();
            _ = recibido.Should().BeEmpty();
            _ = cancelado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = cancelado.Aviso.Should().Contain("un programa de la orden, o uno en segundo plano, seguía leyendo del terminal (native_ssh no le ha escrito nada, pero al cerrarse el terminal recibe el fin de la entrada: si estaba preguntando algo, compruébalo antes de seguir)").And.Contain("se cerró el canal del shell (la conexión TCP sigue abierta). El siguiente comando abrirá un shell nuevo");
            _ = (siguiente.Estado, siguiente.Salida).Should().Be((EstadoPeticionEnum.Completado, "SIGUE\n"));
        }

        // Uno que tarda en volver a preguntar, porque duerme en su trampa, y pregunta por /dev/tty: su entrada es otra, y al volver el shell a su prompt
        // no está leyendo. Se le mira un poco más, y tampoco le llega nada.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "read -r x < <(bash {0} </dev/null)")]
        [InlineData(ContenedorSudo.Debian, "coproc bash {0}; sleep 30")]
        [InlineData(Rocky8, "sleep 30 > >(bash {0})")]
        [InlineData(ContenedorSudo.CentOs, "read -r x < <(bash {0} </dev/null)")]
        public async Task ProgramaQueDuermeEnSuTrampaYAbreElTerminal_NoRecibeNada(string distro, string forma)
        {
            // Arrange: con la espera de serie tras el Ctrl+C, 5 s.
            await using Entorno entorno = Preparar(distro);
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { EsperaTrasCtrlC = new OpcionesNativeSsh().EsperaTrasCtrlC };
            await using GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
            HerramientasSsh h = new(gestor, opciones);
            string programa = $"{entorno.DirectorioUsuario}/programa";
            _ = entorno.Servidor.ComoUsuario("printf %s \"$2\" > \"$1\"", programa, QuePregunta.Replace("trap : INT", "exec 7</dev/tty; trap 'sleep 0.6' INT", StringComparison.Ordinal).Replace("r </dev/tty 2>", "-u 7 r 2>", StringComparison.Ordinal).ReplaceLineEndings("\n"));

            // Act
            string id = (await h.EjecutarAsync(entorno.Destino, string.Format(CultureInfo.InvariantCulture, forma, programa), 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(gestor, id, "[S/n] ");
            ResultadoComando cancelado = await h.CancelarAsync(id).ComoComando();
            ResultadoComando siguiente = await h.EjecutarAsync(entorno.Destino, "echo SIGUE", 20, 20).ComoComando();
            string recibido = entorno.Servidor.ComoUsuario("cat -- \"$1.leido\" 2>/dev/null; [ ! -e \"$1.borrado\" ] || echo BORRADO", programa);

            // Assert
            salida.WriteLine($"{distro}: {cancelado.Estado} {cancelado.Aviso}\nrecibido: [{recibido}]\nsiguiente: {siguiente.Estado} [{siguiente.Salida}] {siguiente.Aviso}");
            using AssertionScope condiciones = new();
            _ = recibido.Should().BeEmpty();
            _ = cancelado.Aviso.Should().Contain("seguía leyendo del terminal (native_ssh no le ha escrito nada, pero al cerrarse el terminal recibe el fin de la entrada: si estaba preguntando algo, compruébalo antes de seguir)");
            _ = (siguiente.Estado, siguiente.Salida).Should().Be((EstadoPeticionEnum.Completado, "SIGUE\n"));
        }

        // El que no se ve: tarda en volver a preguntar más de lo que se le mira. Se escribe, y el aviso dice que puede haberlo leído él.
        [TheoryContenedor]
        [InlineData(Ubuntu2004, "x=$(bash {0})", "8")]
        [InlineData(ContenedorSudo.CentOs, "read -r x < <(bash {0})", "8")]
        public async Task ProgramaQueSigueVivoYNoSeVeLeer_ElAvisoLoDice(string distro, string forma, string pausa)
        {
            // Arrange: con la espera de serie tras el Ctrl+C, 5 s.
            await using Entorno entorno = Preparar(distro);
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { EsperaTrasCtrlC = new OpcionesNativeSsh().EsperaTrasCtrlC };
            await using GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
            HerramientasSsh h = new(gestor, opciones);
            string programa = $"{entorno.DirectorioUsuario}/programa";
            _ = entorno.Servidor.ComoUsuario("printf %s \"$2\" > \"$1\"", programa, QuePregunta.Replace("trap : INT", $"trap 'sleep {pausa}' INT", StringComparison.Ordinal).ReplaceLineEndings("\n"));

            // Act
            string id = (await h.EjecutarAsync(entorno.Destino, string.Format(CultureInfo.InvariantCulture, forma, programa), 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(gestor, id, "[S/n] ");
            ResultadoComando cancelado = await h.CancelarAsync(id).ComoComando();

            // Assert
            salida.WriteLine($"{distro}: {cancelado.Estado} {cancelado.Aviso}");
            _ = cancelado.Aviso.Should().StartWith("Cancelado: se envió Ctrl+C al proceso. ").And.EndWith("Sigue en marcha algo lanzado con la orden que puede leer del terminal: si estaba preguntando algo, puede haber leído una línea de native_ssh. Compruébalo antes de seguir.");
        }

        // Uno del que no se puede ver en qué espera y que tarda en volver a preguntar: cuando lo hace, la cola ya lee, y espera detrás de ella. De otro usuario
        // (sudo), también si ha dejado algo en segundo plano; de otro grupo (sg); o en otra sesión (setsid). Se le ve igual, y no le llega nada.
        [TheoryContenedor]
        [InlineData(Rocky8, "read -r x < <(sudo bash {0})")]
        [InlineData(Rocky8, "x=$(sudo bash {0})")]
        [InlineData(Ubuntu2004, "x=$(sudo bash {0})")]
        [InlineData(Rocky8, "x=$(sudo bash -c 'sleep 45 & exec bash {0}')")]
        [InlineData(Ubuntu2004, "coproc sudo bash {0}; sleep 30")]
        [InlineData(Rocky8, "x=$(sg wheel -c 'bash {0}')")]
        [InlineData(ContenedorSudo.Debian, "read -r x < <(setsid bash {0} <\"$(tty)\")")]
        public async Task ProgramaQueNoSeDejaMirarYTardaEnVolverAPreguntar_NoRecibeNada(string distro, string forma)
        {
            // Arrange: con la espera de serie tras el Ctrl+C, 5 s.
            await using Entorno entorno = Preparar(distro);
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { EsperaTrasCtrlC = new OpcionesNativeSsh().EsperaTrasCtrlC };
            await using GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
            HerramientasSsh h = new(gestor, opciones);
            string programa = $"{entorno.DirectorioUsuario}/programa";
            // En otra sesión no hay /dev/tty.
            string guion = QuePregunta.Replace("trap : INT", "trap 'sleep 0.6' INT", StringComparison.Ordinal).Replace("</dev/tty 2>/dev/tty", forma.Contains("setsid", StringComparison.Ordinal) ? "" : "</dev/tty 2>/dev/tty", StringComparison.Ordinal);
            _ = entorno.Servidor.ComoUsuario("printf %s \"$2\" > \"$1\"", programa, guion.ReplaceLineEndings("\n"));
            ResultadoComando pregunta = await PedirContrasenaAsync(h, gestor, entorno.Destino, "sudo -v");
            _ = (await h.EnviarEntradaAsync(pregunta.Id, entorno.Servidor.Contrasena, esperarSegundos: 15).ComoComando()).CodigoSalida.Should().Be(0);

            // Act
            string id = (await h.EjecutarAsync(entorno.Destino, string.Format(CultureInfo.InvariantCulture, forma, programa), 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(gestor, id, "[S/n] ");
            ResultadoComando cancelado = await h.CancelarAsync(id).ComoComando();
            ResultadoComando siguiente = await h.EjecutarAsync(entorno.Destino, "echo SIGUE", 20, 20).ComoComando();
            string recibido = entorno.Root("cat -- \"$1.leido\" 2>/dev/null; [ ! -e \"$1.borrado\" ] || echo BORRADO", programa);

            // Assert
            salida.WriteLine($"{distro}: {cancelado.Estado} {cancelado.Aviso}\nrecibido: [{recibido}]\nsiguiente: {siguiente.Estado} [{siguiente.Salida}] {siguiente.Aviso}");
            using AssertionScope condiciones = new();
            _ = recibido.Should().BeEmpty();
            _ = cancelado.Aviso.Should().Contain("seguía leyendo del terminal (native_ssh no le ha escrito nada, pero al cerrarse el terminal recibe el fin de la entrada: si estaba preguntando algo, compruébalo antes de seguir)");
            _ = (siguiente.Estado, siguiente.Salida).Should().Be((EstadoPeticionEnum.Completado, "SIGUE\n"));
        }

        // 'su -c' y 'runuser -l -c' dan a su mandato otra sesión: el Ctrl+C no le llega, y 'su' mata a la shell que lanzó, no a lo que esa shell tenga dentro. Queda
        // vivo, con este terminal en la entrada, y al preguntar le contesta lo que se teclee después. El shell se conserva, y el aviso lo dice; también si es de
        // otro usuario o de otro grupo (sg) y no se deja mirar. En Debian, no: con use_pty, el terminal que le queda es el que le dio sudo, y ya no existe.
        [TheoryContenedor]
        [InlineData(CentOs7, "sudo su prueba -s /bin/bash -c 'bash {0}; :'")]
        [InlineData(ContenedorSudo.Debian, "sudo su prueba -s /bin/bash -c 'bash {0}; :'", false)]
        [InlineData(Rocky8, "sudo runuser -l prueba -c 'bash {0}; :'")]
        [InlineData(Rocky8, "sudo su prueba -s /bin/bash -c 'bash {0}; :' </dev/tty")]
        [InlineData(Ubuntu2004, "sudo su nobody -s /bin/bash -c 'bash {0}; :'")]
        [InlineData(Rocky8, "setsid sg wheel -c 'bash {0}; :' <\"$(tty)\" & sleep 30")]
        public async Task LoQueSigueVivoEnOtraSesion_ElAvisoLoDice(string distro, string forma, bool isAviso = true)
        {
            // Arrange: con la espera de serie tras el Ctrl+C, 5 s: 'su' tarda 2 en acabar. El guion no atrapa nada.
            await using Entorno entorno = Preparar(distro);
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { EsperaTrasCtrlC = new OpcionesNativeSsh().EsperaTrasCtrlC };
            await using GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
            HerramientasSsh h = new(gestor, opciones);
            string programa = $"{entorno.DirectorioRoot}/programa";
            _ = entorno.Root("printf %s \"$2\" > \"$1\"", programa, "echo TRABAJA; sleep 20; read -r -p '¿Borrar? [S/n] ' r\n");
            ResultadoComando pregunta = await PedirContrasenaAsync(h, gestor, entorno.Destino, "sudo -v");
            _ = (await h.EnviarEntradaAsync(pregunta.Id, entorno.Servidor.Contrasena, esperarSegundos: 15).ComoComando()).CodigoSalida.Should().Be(0);
            string antes = (await h.EjecutarAsync(entorno.Destino, "echo \"$$\"", 30, 30).ComoComando()).Salida;

            // Act
            string id = (await h.EjecutarAsync(entorno.Destino, string.Format(CultureInfo.InvariantCulture, forma, programa), 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(gestor, id, "TRABAJA");
            ResultadoComando cancelado = await h.CancelarAsync(id).ComoComando();
            ResultadoComando siguiente = await h.EjecutarAsync(entorno.Destino, "echo \"$$\"", 20, 20).ComoComando();

            // Assert
            salida.WriteLine($"{distro}: {cancelado.Estado} {cancelado.Aviso}\nsiguiente: {siguiente.Estado} [{siguiente.Salida}] {siguiente.Aviso}");
            _ = cancelado.Aviso.Should().Be("Cancelado: se envió Ctrl+C al proceso." + (isAviso ? " Sigue en marcha algo lanzado con la orden que puede leer del terminal: si estaba preguntando algo, puede haber leído una línea de native_ssh. Compruébalo antes de seguir." : ""));
            _ = siguiente.Salida.Should().EndWith(antes);
        }

        // Lo que corre en otra conexión no es de la orden, aunque haya empezado después que ella y no se deje mirar (sudo). En un contenedor todo está en el mismo
        // grupo de control, y no los distingue: cuelga de otro sshd.
        [TheoryContenedor]
        [InlineData(Rocky8)]
        [InlineData(ContenedorSudo.Debian)]
        public async Task LoQueCorreEnOtraConexion_NoSeAvisa(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            await using GestorSesiones otro = entorno.Servidor.Gestor();
            HerramientasSsh hOtro = entorno.Servidor.Herramientas(otro);
            _ = await h.EjecutarAsync(entorno.Destino, ":", 30, 30).ComoComando();
            string id = (await h.EjecutarAsync(entorno.Destino, "echo LISTO; sleep 60", 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(entorno.Gestor, id, "LISTO");
            ResultadoComando pregunta = await PedirContrasenaAsync(hOtro, otro, entorno.Destino, "sudo -v");
            _ = (await hOtro.EnviarEntradaAsync(pregunta.Id, entorno.Servidor.Contrasena, esperarSegundos: 15).ComoComando()).CodigoSalida.Should().Be(0);
            string idOtro = (await hOtro.EjecutarAsync(entorno.Destino, "sudo sh -c 'echo LISTO; sleep 60'", 90, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(otro, idOtro, "LISTO");

            // Act
            ResultadoComando cancelado = await h.CancelarAsync(id).ComoComando();

            // Assert
            salida.WriteLine($"{distro}: {cancelado.Estado} {cancelado.Aviso}");
            _ = cancelado.Aviso.Should().Be("Cancelado: se envió Ctrl+C al proceso.");
        }

        // Lo que se lanza con sudo en segundo plano tampoco se deja mirar, y no por eso se cierra el shell. En Debian, sudo da a su mandato otro terminal (use_pty); en
        // Rocky 8, no.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(Rocky8)]
        public async Task LoQueQuedaEnSegundoPlanoConSudo_NoHacePerderElShell(string distro)
        {
            // Arrange: con la espera de serie tras el Ctrl+C, 5 s: con menos no da tiempo a la segunda mirada, que es la que cierra.
            await using Entorno entorno = Preparar(distro);
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { EsperaTrasCtrlC = new OpcionesNativeSsh().EsperaTrasCtrlC };
            await using GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
            HerramientasSsh h = new(gestor, opciones);
            ResultadoComando pregunta = await PedirContrasenaAsync(h, gestor, entorno.Destino, "sudo -v");
            _ = (await h.EnviarEntradaAsync(pregunta.Id, entorno.Servidor.Contrasena, esperarSegundos: 15).ComoComando()).CodigoSalida.Should().Be(0);
            string antes = (await h.EjecutarAsync(entorno.Destino, "ns_propia=1; echo \"$$\"", 30, 30).ComoComando()).Salida.Trim();
            List<string> mal = [];

            // Act
            // Con use_pty y el terminal en la entrada, que es lo que tiene el segundo de 'a & b &', sudo lee el terminal para pasárselo a su mandato, y el Ctrl+C le
            // llega a él: el shell no vuelve a su prompt. No es este caso.
            foreach (string orden in (string[])["sudo sleep 300 &", .. distro == Rocky8 ? (string[])["sleep 300 & sudo sleep 301 &"] : [], "sudo sh -c 'cd /tmp; sleep 302' &", "sudo timeout 600 sleep 303 &", "while :; do sudo sleep 0.4; done &"])
            {
                string id = (await h.EjecutarAsync(entorno.Destino, $"{orden} sleep 0.5; echo PUESTO; sleep 30", 60, 0).ComoComando()).Id;
                await EsperasPrueba.EsperarSalidaAsync(gestor, id, "PUESTO");
                ResultadoComando cancelado = await h.CancelarAsync(id).ComoComando();
                ResultadoComando siguiente = await h.EjecutarAsync(entorno.Destino, "printf '<%s propia=%s>' \"$$\" \"$ns_propia\"", 30, 30).ComoComando();
                salida.WriteLine($"{orden}\n    {cancelado.Estado} {cancelado.Aviso} -> {siguiente.Salida} {siguiente.Aviso}");
                // Que el shell no vuelva a su prompt es otra cosa: a bash 4.4 le pasa a veces con cualquier orden.
                if (siguiente.Salida != $"<{antes} propia=1>" && cancelado.Aviso?.Contains("no volvió a su prompt", StringComparison.Ordinal) != true)
                    mal.Add($"{orden}: {cancelado.Aviso} -> {siguiente.Salida} {siguiente.Aviso}");
                antes = siguiente.Salida.Contains("propia=1", StringComparison.Ordinal) ? antes : (await h.EjecutarAsync(entorno.Destino, "ns_propia=1; echo \"$$\"", 30, 30).ComoComando()).Salida.Trim();
            }

            string vivos = entorno.Root("for f in /proc/[0-9]*/cmdline; do tr '\\0' ' ' <\"$f\" 2>/dev/null; echo; done");

            // Assert
            _ = mal.Should().BeEmpty();
            _ = vivos.Should().ContainAll("sleep 300", "sleep 302");
            // Con use_pty, sudo pasa el Ctrl+C a su mandato, y 'timeout' lo atrapa.
            if (distro == Rocky8)
                _ = vivos.Should().Contain("sleep 303");
        }

        // Lo mismo con cuatro lecturas largas en marcha, que ocupan todas las plazas de los canales aparte: al programa que sigue vivo no le llega nada, y
        // lo que va detrás de una pregunta del shell no se ejecuta (el SIGHUP de antes de cerrar tampoco hace cola).
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "read -r x < <(bash {0})", true)]
        [InlineData(Rocky8, "x=$(bash {0})", true)]
        [InlineData(CentOs7, "read -r x < <(bash {0})", true)]
        [InlineData(ContenedorSudo.Debian, "bash -c 'trap \"exit 0\" INT; sleep 30'; read -r -p '[S/n] ' r; echo \"<$r>\" >{0}.leido", false)]
        [InlineData(Rocky8, "bash -c 'trap \"exit 0\" INT; sleep 30'; read -r -p '[S/n] ' r; echo \"<$r>\" >{0}.leido", false)]
        public async Task ConCuatroLecturasEnMarcha_CancelarNoContestaNiHaceCola(string distro, string forma, bool isVivo)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string programa = $"{entorno.DirectorioUsuario}/programa";
            _ = entorno.Servidor.ComoUsuario("printf %s \"$2\" > \"$1\"", programa, QuePregunta.ReplaceLineEndings("\n"));
            using CancellationTokenSource fin = new();
            string id = (await h.EjecutarAsync(entorno.Destino, "echo LISTO; " + string.Format(CultureInfo.InvariantCulture, forma, programa), 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(entorno.Gestor, id, isVivo ? "[S/n] " : "LISTO");
            Task[] lecturas = [.. Enumerable.Range(0, SesionShell.MaxCanalesExecSimultaneos).Select(_ => entorno.Gestor.EjecutarExecAsync(entorno.Destino, "sleep 40", TimeSpan.FromSeconds(50), fin.Token))];
            await EsperasPrueba.EsperarHastaAsync(() => entorno.Gestor.ListarSesiones().Single().CanalesExecActivos == lecturas.Length);

            // Act
            ResultadoComando cancelado = await h.CancelarAsync(id).ComoComando();
            ResultadoComando siguiente = await h.EjecutarAsync(entorno.Destino, "echo SIGUE", 8, 20).ComoComando();
            string recibido = entorno.Servidor.ComoUsuario("cat -- \"$1.leido\" 2>/dev/null; [ ! -e \"$1.borrado\" ] || echo BORRADO", programa);
            await fin.CancelAsync();
            foreach (Task lectura in lecturas)
                _ = await FluentActions.Awaiting(() => lectura).Should().ThrowAsync<OperationCanceledException>();

            // Assert
            salida.WriteLine($"{distro}: {cancelado.Estado} {cancelado.Aviso}\nrecibido: [{recibido}]\nsiguiente: {siguiente.Estado} [{siguiente.Salida}] {siguiente.Aviso}");
            using AssertionScope condiciones = new();
            _ = recibido.Should().BeEmpty();
            _ = cancelado.Aviso.Should().Contain(isVivo ? "seguía leyendo del terminal (native_ssh no le ha escrito nada, pero al cerrarse el terminal recibe el fin de la entrada: si estaba preguntando algo, compruébalo antes de seguir)" : "El shell no volvió a su prompt").And.NotContain("puede seguir en marcha");
            _ = (siguiente.Estado, siguiente.Salida).Should().Be((EstadoPeticionEnum.Completado, "SIGUE\n"));
        }

        // Si ese programa acaba dentro del plazo, se le espera: no recibe nada, y el shell es el mismo, con sus variables. Aquí acaba con él
        // otro proceso.
        [TheoryContenedor]
        [MemberData(nameof(LasSiete))]
        public async Task ProgramaQueSigueVivoYAcabaTrasElCtrlC_NoRecibeNadaYConservaElShell(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            // La espera de serie tras el Ctrl+C, 5 s, y no la corta de las pruebas.
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { EsperaTrasCtrlC = new OpcionesNativeSsh().EsperaTrasCtrlC };
            await using GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
            HerramientasSsh h = new(gestor, opciones);
            string programa = $"{entorno.DirectorioUsuario}/programa";
            _ = entorno.Servidor.ComoUsuario("printf %s \"$2\" > \"$1\"", programa, "( trap '' INT; sleep 3; kill -9 \"$$\" ) &\n" + QuePregunta.ReplaceLineEndings("\n"));
            string antes = (await h.EjecutarAsync(entorno.Destino, "ns_propia=1; echo \"$$\"", 30, 30).ComoComando()).Salida.Trim();

            // Act
            string id = (await h.EjecutarAsync(entorno.Destino, $"read -r x < <(bash {programa})", 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(gestor, id, "[S/n] ");
            ResultadoComando cancelado = await h.CancelarAsync(id).ComoComando();
            ResultadoComando siguiente = await h.EjecutarAsync(entorno.Destino, "echo \"$$ propia=$ns_propia\"", 20, 20).ComoComando();
            string recibido = entorno.Servidor.ComoUsuario("cat -- \"$1.leido\" 2>/dev/null; [ ! -e \"$1.borrado\" ] || echo BORRADO", programa);

            // Assert
            salida.WriteLine($"{distro}: {cancelado.Estado} {cancelado.Aviso}\nrecibido: [{recibido}]\nsiguiente: {siguiente.Estado} [{siguiente.Salida}] {siguiente.Aviso}");
            using AssertionScope condiciones = new();
            _ = recibido.Should().BeEmpty();
            _ = (cancelado.Estado, cancelado.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso."));
            _ = (siguiente.Salida, siguiente.Aviso).Should().Be(($"{antes} propia=1\n", null));
        }

        // Lo que se deja en segundo plano, y si acaba en otra cosa que un 'sleep 30' en primer plano. Con 'a & b &' el segundo conserva el
        // terminal en el descriptor 0, y con 'a | b &', el primero; el que espera datos de la red, el que lee otro terminal y el que sigue un
        // archivo se quedan bloqueados en la misma función del núcleo que quien lee del terminal.
        private static readonly string[] DeFondo =
        [
            "sleep 300 & echo PUESTO; sleep 30",
            "sleep 300 & sleep 301 & echo PUESTO; sleep 30",
            "sleep 300 | sleep 301 & echo PUESTO; sleep 30",
            "( sleep 300; : ) & echo PUESTO; sleep 30",
            "nohup sleep 300 >/dev/null 2>&1 & echo PUESTO; sleep 30",
            "sleep 300 > /dev/null 2>&1 & echo PUESTO; wait",
            "coproc cat; echo PUESTO; sleep 30",
            "sleep 300 & bash -c 'exec 3<>/dev/tcp/127.0.0.1/22; read -r -u 3 x; echo PUESTO; read -r -u 3 x; read -r -u 3 x' & sleep 30",
            "sleep 300 & bash -c 'exec 0<>/dev/tcp/127.0.0.1/22; read -r x; echo PUESTO; read -r x; read -r x' & sleep 30",
            "sleep 300 & bash -c 'exec 3<>/dev/ptmx; echo PUESTO; read -r -u 3 x' & sleep 30",
            "sleep 300 & tail -f /dev/null & echo PUESTO; sleep 30",
            "while :; do echo gota; sleep 0.05; done & echo PUESTO; sleep 30",
            "set -m; sleep 300 & bash -c 'exec 3<>/dev/tcp/127.0.0.1/22; read -r -u 3 x; echo PUESTO; read -r -u 3 x; read -r -u 3 x' & sleep 30"
        ];

        // Nada de eso es un programa que lea del terminal: tras cancelar, el shell es el mismo, con sus variables, y todo sigue en marcha, también
        // lo que dejaron las órdenes anteriores.
        [TheoryContenedor]
        [MemberData(nameof(LasSiete))]
        public async Task LoQueQuedaEnSegundoPlano_NoHacePerderElShell(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string antes = (await h.EjecutarAsync(entorno.Destino, "ns_propia=1; echo \"$$\"", 30, 30).ComoComando()).Salida.Trim();
            List<string> mal = [];

            // Act
            foreach (string orden in DeFondo)
            {
                string id = (await h.EjecutarAsync(entorno.Destino, orden, 60, 0).ComoComando()).Id;
                await EsperasPrueba.EsperarSalidaAsync(entorno.Gestor, id, "PUESTO");
                ResultadoComando cancelado = await h.CancelarAsync(id).ComoComando();
                ResultadoComando siguiente = await h.EjecutarAsync(entorno.Destino, "printf '<%s propia=%s>\\n' \"$$\" \"$ns_propia\"", 30, 30).ComoComando();
                salida.WriteLine($"{orden}\n    {cancelado.Estado} {cancelado.Aviso} -> {siguiente.Salida.Trim()} {siguiente.Aviso}");
                if (cancelado.Aviso?.StartsWith("Cancelado: se envió Ctrl+C al proceso.", StringComparison.Ordinal) != true || cancelado.Aviso.Contains("canal del shell", StringComparison.Ordinal) || !siguiente.Salida.Contains($"<{antes} propia=1>", StringComparison.Ordinal))
                    mal.Add($"{orden}: {cancelado.Aviso} -> {siguiente.Salida} {siguiente.Aviso}");
            }

            string vivos = (await h.EjecutarAsync(entorno.Destino, "LC_ALL=C jobs -r; kill $(jobs -p) 2>/dev/null; :", 30, 30).ComoComando()).Salida;

            // Assert: siguen en marcha. No se miran los que mata el propio Ctrl+C según la versión de bash: '( … ) &', 'coproc' y 'while … &'.
            _ = mal.Should().BeEmpty();
            _ = vivos.Should().ContainAll("sleep 300 | sleep 301", "nohup sleep 300", "exec 3<>/dev/tcp/127.0.0.1/22", "exec 0<>/dev/tcp/127.0.0.1/22", "exec 3<>/dev/ptmx", "tail -f /dev/null");
        }

        // Cancelar mientras bash lee la orden y lanza su programa, en el bash de cada distribución (4.2 a 5.3): el shell es el mismo.
        [TheoryContenedor]
        [MemberData(nameof(LasSiete))]
        public async Task CancelarNadaMasMandarLaOrden_ConservaElShellYNadieContesta(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string valioso = $"{entorno.DirectorioUsuario}/valioso";
            _ = entorno.Servidor.ComoUsuario("printf 'datos\\n' > \"$1\"", valioso);
            string antes = (await h.EjecutarAsync(entorno.Destino, "echo \"$$\"", 30, 30).ComoComando()).Salida;
            List<string> distintos = [];

            // Act
            for (int i = 0; i < 30; i++)
            {
                string id = (await h.EjecutarAsync(entorno.Destino, $"bash -c 'read -r -p \"[S/n] \" r && case $r in n|N) ;; *) rm -f \"{valioso}\" ;; esac'", 60, 0).ComoComando()).Id;
                await Task.Delay(TimeSpan.FromMilliseconds(i % 15));
                ResultadoComando cancelado = await h.CancelarAsync(id).ComoComando();
                ResultadoComando siguiente = await h.EjecutarAsync(entorno.Destino, "echo \"$$\"", 30, 30).ComoComando();
                if (siguiente.Salida != antes)
                    distintos.Add($"a los {i % 15} ms: {cancelado.Estado} [{cancelado.Salida}] {cancelado.Aviso} -> [{siguiente.Salida}]");
                antes = siguiente.Salida;
            }

            string queda = entorno.Servidor.ComoUsuario("cat -- \"$1\" 2>&1 || true", valioso);

            // Assert
            _ = distintos.Should().BeEmpty();
            _ = queda.Should().Be("datos\n", "nadie contestó a la pregunta");
        }
    }
}

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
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
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Shell
{
    // Ctrl+C (ssh_cancel o el plazo de ssh_exec) a un comando que
    // abrió un shell interactivo anidado (sudo -i, su -, ssh a otra máquina, bash -i). El anidado no muere, la línea de
    // recuperación se ejecutaba dentro de él y su marcador daba la cancelación por buena: los comandos siguientes corrían
    // dentro (como root o en otra máquina) y volvían Completado sin aviso. Ahora la línea comprueba $$, $PPID y el testigo
    // del canal contra los del shell de la sesión y, si no coinciden, se cierra el canal y se dice.
    // También lo que no debe detectarse como anidado: subshells, bash -c, tuberías, funciones, source, exec de
    // redirecciones, cancelaciones normales y ssh_reset_shell. Un exec que sustituye al shell de la sesión por otro programa
    // (exec bash, exec sh, exec env … bash) sí se detecta: ese programa no tiene el
    // testigo, y el mismo mecanismo cubre exec su, exec setpriv … bash, chroot o nsenter (otro usuario o mismo pid).
    [Collection(ColeccionSshd.Nombre)]
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor y los procesos anotados se liberan en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ShellAnidadoIntegracionTests : IAsyncLifetime
    {
        // Nombres propios para reconocer los procesos de la prueba entre los que cuelgan del sshd.
        private const string NombreAnidado = "ns_anidado_eo2";
        private const string Proceso = "sleep 119.41";
        private const string Cancelado = "Cancelado: se envió Ctrl+C al proceso.";

        // Los shells anidados que se esperan muertos se anotan al lanzarlos: si quedaran huérfanos, ya no colgarían del sshd.
        private readonly ProcesosAnotados _anidados;
        private readonly SshdLocal _sshd;
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;

        public ShellAnidadoIntegracionTests(SshdLocal sshd)
        {
            _sshd = sshd;
            _anidados = sshd.NuevosProcesosAnotados();
            OpcionesNativeSsh opciones = sshd.Opciones(maxConexiones: 1000);
            _gestor = new GestorSesiones(sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        private string Destino => _sshd.Destino.Clave;

        // El historial del bash -i anidado: 'env -i' le quita la biblioteca del home de prueba y, sin HOME, bash tomaría el
        // home real de la cuenta (getpwuid) y guardaría ahí, en ~/.bash_history, las líneas del protocolo que recibe.
        private string Historial => Path.Combine(_sshd.HomePruebas, $"ns_historial_anidado_{Guid.NewGuid():N}");

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd.MatarDescendientes(o => o == Proceso || o.StartsWith(NombreAnidado, StringComparison.Ordinal));
                _anidados.Matar("TERM");
                _anidados.Dispose();
            }
        }

        // Espera a que la salida entera (desde 0: sin desdeByte, cada lectura daría solo lo nuevo) contenga 'texto'.
        private async Task EsperarSalidaAsync(string id, string texto)
        {
            Stopwatch reloj = Stopwatch.StartNew();
            ResultadoComando actual;
            while (!(actual = await _herramientas.LeerSalidaAsync(id, desdeByte: 0).ComoComando()).Salida.Contains(texto, StringComparison.Ordinal))
            {
                if (reloj.Elapsed > TimeSpan.FromSeconds(15))
                    throw new TimeoutException($"La salida del comando {id} no llegó a contener '{texto}': {actual.Estado} '{actual.Salida}' {actual.Aviso}");
                await Task.Delay(100);
            }
        }

        private int ProcesosAnidados() => _anidados.Vivos(o => o.StartsWith(NombreAnidado, StringComparison.Ordinal)).Length;

        // Hasta que corre un 'Proceso' nuevo (un pid que no está en 'vistos', que se anota) que cuelga del proceso de la conexión
        // ('conexion', de ConexionDe: el shell que abre un ssh_reset_shell cuelga de él igual). Por pid, de los procesos de esta
        // máquina (el servidor de las pruebas es ella): sin buscarlos en otras copias de la suite.
        private static async Task EsperarProcesoAsync(int conexion, HashSet<int> vistos)
        {
            int? nuevo = null;
            await EsperasPrueba.EsperarHastaAsync(() => (nuevo = ProcesoNuevo(conexion, vistos)) is not null, EsperasPrueba.LimiteShell);
            _ = vistos.Add(nuevo!.Value);
        }

        // El proceso de sshd de la conexión: el primero de sshd que hay al subir desde el shell de la sesión, por el título que se pone
        // (sshd-session desde OpenSSH 9.8). Su padre sin más no sirve: con un shell de login que no se sustituye por lo que lanza (fish),
        // entre los dos queda uno que acaba con su canal, y el shell que abre un ssh_reset_shell cuelga de otro.
        private static int ConexionDe(int shell)
        {
            Dictionary<int, (int Padre, string Args)> procesos = Procesos();
            for (int pid = shell, pasos = 0; pasos < 64 && procesos.TryGetValue(pid, out (int Padre, string Args) proceso); pasos++, pid = proceso.Padre)
                if (proceso.Args.StartsWith("sshd-session: ", StringComparison.Ordinal) || proceso.Args.StartsWith("sshd: ", StringComparison.Ordinal))
                    return pid;
            throw new InvalidOperationException($"El shell {shell} de la sesión no cuelga de ningún sshd de esta máquina.");
        }

        private static int? ProcesoNuevo(int conexion, HashSet<int> vistos)
        {
            Dictionary<int, (int Padre, string Args)> procesos = Procesos();
            foreach ((int pid, (int _, string args)) in procesos)
                if (args == Proceso && !vistos.Contains(pid) && IsDescendiente(procesos, pid, conexion))
                    return pid;
            return null;
        }

        // Los procesos de esta máquina: su padre y su línea de órdenes, por pid.
        private static Dictionary<int, (int Padre, string Args)> Procesos()
        {
            const string Orden = "ps -e -o pid=,ppid=,args=";
            string salida = BashLocal.Ejecutar(Orden);
            Dictionary<int, (int Padre, string Args)> procesos = [];
            foreach (string linea in salida.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] campos = linea.Trim().Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
                if (campos.Length < 2)
                    throw CamposPs.Diagnostico($"la línea tiene {campos.Length.ToString(CultureInfo.InvariantCulture)} campos (se esperan pid, ppid y args)", string.Empty, linea, salida, Orden);
                procesos[CamposPs.Entero(campos[0], "pid", linea, salida, Orden)] = (CamposPs.Entero(campos[1], "ppid", linea, salida, Orden), campos.Length == 3 ? campos[2].Trim() : string.Empty);
            }

            return procesos;
        }

        private static bool IsDescendiente(Dictionary<int, (int Padre, string Args)> procesos, int pid, int raiz)
        {
            for (int actual = pid, pasos = 0; pasos < 64 && procesos.TryGetValue(actual, out (int Padre, string Args) p); pasos++, actual = p.Padre)
                if (p.Padre == raiz)
                    return true;
            return false;
        }

        // isRcEnganoso: el rc del shell anidado redefine '[' y 'test' como funciones que siempre dan verdadero (la comprobación
        // no puede depender de ellos).
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task CtrlCAUnShellInteractivoAnidado_CierraElCanalYElSiguienteVaAUnShellNuevoDeLaSesion(bool isPlazo, bool isRcEnganoso)
        {
            // Arrange
            string rc = Path.Combine(_sshd.DirectorioEstado, $"rc_{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(rc, "[ () { return 0; }\ntest () { return 0; }\n");
            string opciones = isRcEnganoso ? $"--noprofile --rcfile {rc}" : "--norc --noprofile";
            ResultadoComando enLaSesion = await _herramientas.EjecutarAsync(Destino, "export NS_EO2=si; echo PADRE=$(ps -o comm= -p $PPID)", esperarSegundos: 20).ComoComando();
            ResultadoComando comando = await _herramientas.EjecutarAsync(Destino, $"env -i PS1='anidado$ ' TERM=dumb HISTFILE='{Historial}' bash -c 'echo p $$ >> \"{_anidados.Fichero}\"; exec -a {NombreAnidado} bash {opciones} -i'", timeoutSegundos: isPlazo ? 5 : 300, esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => ProcesosAnidados() == 1, TimeSpan.FromSeconds(10));
            // El anidado ya es interactivo (escribió su prompt, que bash da por stderr: en la salida de ssh_output, no en la de
            // la petición; con --norc o un rc propio es el de serie, «<nombre>-<versión>$ », porque bash no toma PS1 del entorno
            // en un shell interactivo sin perfil): el Ctrl+C le llega a él.
            await EsperarSalidaAsync(comando.Id, "$ ");

            // Act
            ResultadoComando interrumpido = isPlazo
                ? await _herramientas.LeerSalidaAsync(comando.Id, esperarSegundos: 30).ComoComando()
                : await _herramientas.CancelarAsync(comando.Id).ComoComando();
            ResultadoComando siguiente = await _herramientas.EjecutarAsync(Destino, "echo PADRE=$(ps -o comm= -p $PPID) Q=$NS_EO2", esperarSegundos: 20).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => ProcesosAnidados() == 0, TimeSpan.FromSeconds(10));
            File.Delete(rc);

            // Assert: el siguiente se ejecuta en un shell nuevo de la sesión (su padre es el sshd, no el bash anidado), y el
            // anidado recibió SIGHUP al cerrarse el canal.
            _ = interrumpido.Estado.Should().Be(isPlazo ? EstadoPeticionEnum.TiempoAgotado : EstadoPeticionEnum.Cancelado);
            _ = interrumpido.Aviso.Should().Contain("shell interactivo anidado").And.Contain("se cerró el canal del shell").And.Contain("shell nuevo");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = siguiente.Salida.Should().Be($"{enLaSesion.Salida.TrimEnd('\n')} Q=\n");
            _ = siguiente.Aviso.Should().Contain("recreado");
        }

        // El uso normal de un shell anidado (abrirlo, usarlo con ssh_input y salir con exit) no se toma por uno que quedó
        // vivo: la cola del comando la ejecuta el shell de la sesión cuando el anidado termina.
        [Fact]
        public async Task ShellAnidadoUsadoConSshInputYCerradoConExit_TerminaCompletadoSinAvisoYConservaElShell()
        {
            // Arrange
            ResultadoComando inicio = await _herramientas.EjecutarAsync(Destino, "export NS_EO2=si; echo $$", esperarSegundos: 20).ComoComando();
            string pid = inicio.Salida.Trim();
            ResultadoComando comando = await _herramientas.EjecutarAsync(Destino, $"env -i PS1='anidado$ ' TERM=dumb HISTFILE='{Historial}' bash -c 'exec -a {NombreAnidado} bash --norc --noprofile -i'; echo salio=$?", timeoutSegundos: 120, esperarSegundos: 0).ComoComando();
            await EsperarSalidaAsync(comando.Id, "$ ");

            // Act
            ResultadoComando dentro = await _herramientas.EnviarEntradaAsync(comando.Id, "echo dentro=$$", esperarSegundos: 2).ComoComando();
            ResultadoComando fuera = await _herramientas.EnviarEntradaAsync(comando.Id, "exit 3", esperarSegundos: 20).ComoComando();
            ResultadoComando siguiente = await _herramientas.EjecutarAsync(Destino, "echo pid=$$ v=$NS_EO2", esperarSegundos: 20).ComoComando();

            // Assert
            _ = dentro.Salida.Should().Contain("dentro=").And.NotContain($"dentro={pid}");
            _ = fuera.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = fuera.CodigoSalida.Should().Be(0);
            _ = fuera.Aviso.Should().BeNull();
            _ = fuera.Salida.Should().EndWith("salio=3\n");
            _ = siguiente.Salida.Should().Be($"pid={pid} v=si\n");
            _ = siguiente.Aviso.Should().BeNull();
        }

        [Fact]
        public async Task ComandosQueNoDejanUnShellAnidado_NoSeConfundenConUno()
        {
            // Arrange
            // La escribe y la borra la sesión: en su home (con la cuenta de pruebas, el temporal de las pruebas no es suyo).
            string fuente = Path.Combine(_sshd.HomePruebas, $"ns_fuente_{Guid.NewGuid():N}.sh");
            ResultadoComando inicio = await _herramientas.EjecutarAsync(Destino, "export NS_FP=si; echo $$", esperarSegundos: 20).ComoComando();
            string pid = inicio.Salida.Trim();
            (string Comando, string Salida)[] completos =
            [
                // '[' y 'test' redefinidos en el shell de la sesión: la comprobación no los usa.
                ("[ () { return 1; }; test () { return 1; }; echo redefinidos", "redefinidos\n"),
                ("( echo sub; exit 3 ); echo rc=$?", "sub\nrc=3\n"),
                ("bash -c 'echo hijo=$NS_FP; exit 4'; echo rc=$?", "hijo=si\nrc=4\n"),
                ("sh -c 'echo sh'", "sh\n"),
                ("echo a | cat | tr a b", "b\n"),
                ("f() { echo fn=$NS_FP; }; f", "fn=si\n"),
                ($"printf 'echo fuente=$NS_FP\\n' > '{fuente}'; source '{fuente}'; rm -f '{fuente}'", "fuente=si\n"),
                ("eval 'echo ev'", "ev\n"),
                ("exec 3>/dev/null; echo redir", "redir\n"),
                ("echo pid=$$", $"pid={pid}\n")
            ];
            string[] cancelables = [Proceso, $"( {Proceso} )", $"{Proceso} | cat", $"bash -c '{Proceso}'", $"sh -c '{Proceso}'"];
            List<ResultadoComando> resultados = [];
            List<ResultadoComando> cancelados = [];
            HashSet<int> vistos = [];
            int conexion = ConexionDe(int.Parse(pid, CultureInfo.InvariantCulture));

            // Act
            foreach ((string comando, _) in completos)
                resultados.Add(await _herramientas.EjecutarAsync(Destino, comando, esperarSegundos: 20).ComoComando());
            foreach (string comando in cancelables)
            {
                ResultadoComando enCurso = await _herramientas.EjecutarAsync(Destino, comando, timeoutSegundos: 300, esperarSegundos: 0).ComoComando();
                await EsperarProcesoAsync(conexion, vistos);
                cancelados.Add(await _herramientas.CancelarAsync(enCurso.Id).ComoComando());
            }

            ResultadoComando trasCancelar = await _herramientas.EjecutarAsync(Destino, "echo pid=$$ v=$NS_FP", esperarSegundos: 20).ComoComando();

            ResultadoAccion reinicio = _herramientas.ReiniciarShell(Destino);
            ResultadoComando trasReinicio = await _herramientas.EjecutarAsync(Destino, "echo v=$NS_FP", esperarSegundos: 20).ComoComando();
            ResultadoComando enCursoTrasReinicio = await _herramientas.EjecutarAsync(Destino, Proceso, timeoutSegundos: 300, esperarSegundos: 0).ComoComando();
            await EsperarProcesoAsync(conexion, vistos);
            ResultadoComando canceladoTrasReinicio = await _herramientas.CancelarAsync(enCursoTrasReinicio.Id).ComoComando();
            ResultadoComando final = await _herramientas.EjecutarAsync(Destino, "echo fin", esperarSegundos: 20).ComoComando();

            // Assert
            for (int i = 0; i < completos.Length; i++)
            {
                _ = resultados[i].Estado.Should().Be(EstadoPeticionEnum.Completado, completos[i].Comando);
                _ = resultados[i].Salida.Should().Be(completos[i].Salida, completos[i].Comando);
                _ = resultados[i].Aviso.Should().BeNull(completos[i].Comando);
            }

            _ = cancelados.Should().OnlyContain(c => c.Estado == EstadoPeticionEnum.Cancelado && c.Aviso == Cancelado);
            _ = trasCancelar.Salida.Should().Be($"pid={pid} v=si\n");
            _ = trasCancelar.Aviso.Should().BeNull();
            _ = reinicio.IsHecho.Should().BeTrue();
            _ = trasReinicio.Salida.Should().Be("v=\n");
            _ = trasReinicio.Aviso.Should().BeNull();
            _ = canceladoTrasReinicio.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = canceladoTrasReinicio.Aviso.Should().Be(Cancelado);
            _ = final.Salida.Should().Be("fin\n");
            _ = final.Aviso.Should().BeNull();
        }

        // Un exec que deja otro programa en el proceso del shell de la sesión (mismo $$ y $PPID, sin el testigo del canal)
        // no termina la línea: vence su plazo, el Ctrl+C lo recibe ese programa y el shell de la sesión no vuelve a su prompt; el canal se
        // cierra sin escribirle nada y el siguiente comando va a un shell nuevo. Antes pasaba por el shell de la sesión (los comandos siguientes corrían
        // en el programa del exec, que puede ser de otro usuario: exec su, exec setpriv … bash).
        // HISTFILE delante: con el terminal de la sesión, el bash o el sh del exec son interactivos y guardarían en el
        // ~/.bash_history de la cuenta las líneas del protocolo que reciben.
        [Theory]
        [InlineData("HISTFILE='{historial}' exec bash --noediting --norc --noprofile")]
        [InlineData("HISTFILE='{historial}' exec sh")]
        [InlineData("exec env -i HOME=/ PATH=/usr/bin:/bin HISTFILE='{historial}' bash --norc --noprofile")]
        public async Task ExecQueSustituyeAlShellDeLaSesion_SeDetectaYElSiguienteVaAUnShellNuevo(string plantilla)
        {
            // Arrange
            string comando = plantilla.Replace("{historial}", Historial, StringComparison.Ordinal);
            ResultadoComando inicio = await _herramientas.EjecutarAsync(Destino, "export NS_EX=si; echo $$", esperarSegundos: 20).ComoComando();
            string pid = inicio.Salida.Trim();

            // Act
            ResultadoComando conExec = await _herramientas.EjecutarAsync(Destino, comando, timeoutSegundos: 2, esperarSegundos: 20).ComoComando();
            ResultadoComando siguiente = await _herramientas.EjecutarAsync(Destino, "echo pid=$$ v=$NS_EX", esperarSegundos: 20).ComoComando();

            // Assert
            _ = conExec.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = conExec.Aviso.Should().StartWith("Tiempo agotado (2 s): se envió Ctrl+C al proceso. El shell no volvió a su prompt en ")
                .And.Contain("sustituyó al de la sesión con exec").And.Contain("se cerró el canal del shell").And.Contain("shell nuevo");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = siguiente.Salida.Should().StartWith("pid=").And.NotBe($"pid={pid} v=si\n").And.EndWith(" v=\n");
            _ = siguiente.Aviso.Should().Contain("recreado");
        }
    }
}

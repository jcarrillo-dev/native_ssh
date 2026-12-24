using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Archivos
{
    // Exclusión por archivo: mientras un script de escritura (ssh_write_file, también con append, o
    // ssh_replace_file_content) sigue en marcha sobre un archivo, incluida la restauración que hace por su cuenta tras una
    // interrupción, tiene tomado su candado (flock sobre el destino resuelto) y cualquier otra escritura, anexado o
    // reemplazo sobre él falla al momento sin tocar nada.
    public sealed partial class HerramientasArchivoIntegracionTests
    {
        private const string TextoCandadoOcupado = "hay otra escritura, reemplazo o restauración en curso sobre";

        // Una escritura en el sitio interrumpida por ssh_disconnect restaura el original por su cuenta (aquí la restauración
        // tarda 6 s, como con un archivo grande o un disco lento). Una operación nueva sobre el mismo archivo antes de que
        // termine no puede pisarla ni mezclarse con ella: falla al momento con un mensaje claro sin crear temporal ni copia,
        // con o sin sudo en cualquiera de las dos (el candado es del archivo, no del usuario). Al terminar la restauración
        // el archivo es el original y una escritura nueva funciona. Antes, la segunda se confirmaba como correcta y la
        // restauración la pisaba después.
        [Theory]
        [InlineData("en_sitio", false, false)]
        [InlineData("atomica", false, false)]
        [InlineData("en_sitio", true, false)]
        [InlineData("atomica", false, true)]
        [InlineData("en_sitio", true, true)]
        [InlineData("reemplazo", false, false)]
        [InlineData("reemplazo", true, true)]
        [InlineData("anexado", false, false)]
        [InlineData("anexado", false, true)]
        public async Task OperacionNueva_DuranteLaRestauracionDeUnaEscrituraInterrumpida_FallaAlMomentoSinTocarNada(string operacion, bool isSudoPrimera, bool isSudoSegunda)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas(timeout: TimeSpan.FromSeconds(40));
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            await SustituirComandoAsync(herramientas, "cat", CatConRestauracionLenta(6));
            if (isSudoPrimera)
                await SimularSudoAsync(herramientas);
            Task<ResultadoEscritura> primera = herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo contenido\n", overwrite: true, sudo: isSudoPrimera);
            await EsperasPrueba.EsperarHastaAsync(() => HasProcesos($"{Programa("cat")} -- {carpeta}/.f.txt.tmp."), TimeSpan.FromSeconds(20));
            EsperarSuRespuestaAlCerrar(primera);
            _ = await herramientas.DesconectarAsync(Destino);
            NativeSshException errorPrimera = (await FluentActions.Awaiting(() => primera).Should().ThrowAsync<NativeSshException>()).Which;
            await EsperasPrueba.EsperarHastaAsync(() => HasProcesos($"{Programa("cat")} -- {carpeta}/.f.txt.orig."), TimeSpan.FromSeconds(10));
            if (operacion == "atomica")
                File.Delete(Path.Combine(carpeta, "f2.txt"));
            // El shell es nuevo (sin el PATH del cat falso); el sudo simulado vuelve a poner su carpeta en el PATH.
            File.Delete(Programa("cat"));
            if (isSudoSegunda)
                await SimularSudoAsync(herramientas);
            string[] entradas = Directory.GetFileSystemEntries(carpeta);

            // Act: con la restauración en marcha.
            Exception? errorSegunda = await Record.ExceptionAsync(() => operacion switch
            {
                "reemplazo" => herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "original completo", "SEGUNDA", sudo: isSudoSegunda),
                "anexado" => herramientas.EscribirArchivoAsync(Destino, archivo, "SEGUNDA\n", append: true, sudo: isSudoSegunda),
                _ => herramientas.EscribirArchivoAsync(Destino, archivo, "SEGUNDA\n", overwrite: true, sudo: isSudoSegunda)
            });
            bool isRestaurandoTodavia = HasProcesos($"{Programa("cat")} -- {carpeta}/.f.txt.orig.");
            string[] entradasTrasSegunda = Directory.GetFileSystemEntries(carpeta);
            await EsperasPrueba.EsperarHastaAsync(() => !HasProcesos(Programa("cat")), TimeSpan.FromSeconds(30));
            await EsperasPrueba.EsperarHastaAsync(() => IsCandadoLibre(archivo), TimeSpan.FromSeconds(10));
            string[] entradasTrasRestaurar = Directory.GetFileSystemEntries(carpeta);
            string trasRestaurar = await File.ReadAllTextAsync(archivo);
            ResultadoEscritura tercera = await herramientas.EscribirArchivoAsync(Destino, archivo, "TERCERA\n", overwrite: true, sudo: isSudoSegunda);

            // Assert
            _ = isRestaurandoTodavia.Should().BeTrue("la segunda operación tenía que llegar durante la restauración");
            _ = errorSegunda.Should().BeOfType<NativeSshException>();
            _ = errorSegunda!.Message.Should().Be($"Error: {TextoCandadoOcupado} {archivo} (otro proceso tiene tomado su candado, flock: otra operación sobre el archivo o un programa que lo tiene abierto con candado, como una aplicación .NET). No se ha modificado: reintenta cuando termine.");
            _ = entradasTrasSegunda.Should().BeEquivalentTo(entradas, "la segunda operación no puede crear un temporal ni una copia");
            _ = trasRestaurar.Should().Be("original completo\n");
            _ = entradasTrasRestaurar.Should().HaveCount(entradas.Length - 2, "la restauración borra la copia y el temporal al terminar");
            _ = tercera.Mensaje.Should().StartWith("Archivo escrito correctamente");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("TERCERA\n");
            _ = errorPrimera.Message.Should().Contain("las escrituras, los anexados y los reemplazos nuevos sobre él fallan al momento");
        }

        // El cierre descarta la salida de los scripts en cuanto termina y, con la máquina cargada, puede adelantarse a la escritura
        // que cortó, que entonces no sabe qué anunció el suyo (la prueba siguiente). Con un secreto en la sesión espera antes, con su
        // tope, a que respondan las llamadas en curso: 'escritura' cuenta como una de ellas, así que siempre lee lo anunciado.
        private void EsperarSuRespuestaAlCerrar(Task escritura)
        {
            SecretosSesion secretos = _gestor.ListarSesiones().Single().Secretos;
            _ = secretos.Registrar("un-secreto-cualquiera"u8);
            secretos.EntrarLlamada();
            _ = escritura.ContinueWith(_ => secretos.SalirLlamada(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        [GeneratedRegex(@"'(\.f\.txt\.[a-z]+\.\*)'", RegexOptions.CultureInvariant)]
        private static partial Regex RegexPatronDeRestos();

        // El cierre se adelanta a la escritura que cortó (aquí siempre: el gancho la retiene hasta que ssh_disconnect responde) y
        // descarta su salida. El error no sabe qué anunció el script: lo dice con esa causa, no con la de una salida que pasó del
        // máximo, y da los nombres con que buscar la copia de seguridad y el temporal, que con la restauración en marcha están ahí.
        [Fact]
        public async Task EscrituraInterrumpida_ConSuSalidaYaDescartada_LaCopiaYElTemporalEstanDondeDiceElError()
        {
            // Arrange
            TaskCompletionSource cerrada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HerramientasSsh herramientas = new(_gestor, _sshd.Opciones())
            {
                TimeoutForzado = TimeSpan.FromSeconds(40),
                TrasFinalizarHerramientaPrueba = peticion => peticion.Herramienta == "ssh_write_file" ? cerrada.Task : Task.CompletedTask
            };
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            await SustituirComandoAsync(herramientas, "cat", CatConRestauracionLenta(6));
            Task<ResultadoEscritura> escritura = herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo contenido\n", overwrite: true);
            await EsperasPrueba.EsperarHastaAsync(() => HasProcesos($"{Programa("cat")} -- {carpeta}/.f.txt.tmp."), TimeSpan.FromSeconds(20));
            string id = _gestor.ListarPeticiones().Single(p => p.Herramienta == "ssh_write_file").IdTexto;

            // Act
            _ = await herramientas.DesconectarAsync(Destino);
            cerrada.SetResult();
            NativeSshException error = (await FluentActions.Awaiting(() => escritura).Should().ThrowAsync<NativeSshException>()).Which;
            await EsperasPrueba.EsperarHastaAsync(() => HasProcesos($"{Programa("cat")} -- {carpeta}/.f.txt.orig."), TimeSpan.FromSeconds(10));
            string[] restos = [.. RegexPatronDeRestos().Matches(error.Message).SelectMany(m => Directory.GetFiles(carpeta, m.Groups[1].Value))];
            bool isRestaurandoTodavia = HasProcesos($"{Programa("cat")} -- {carpeta}/.f.txt.orig.");
            await EsperasPrueba.EsperarHastaAsync(() => !HasProcesos(Programa("cat")), TimeSpan.FromSeconds(30));
            await EsperasPrueba.EsperarHastaAsync(() => IsCandadoLibre(archivo), TimeSpan.FromSeconds(10));

            // Assert
            _ = error.Message.Should().Be(
                $"La escritura en '{archivo}' no terminó (estado: Cancelado; petición {id}). No se sabe si '{archivo}' se modificó: no se pudo leer lo que anunció el script, porque el cierre de la sesión (ssh_disconnect) descartó su salida antes de que se leyera. Compruébalo con ssh_stat o ssh_read_file antes de repetirla. El script puede seguir un momento en el servidor (si sobrescribía en el sitio, restaura el original). Si el script deja un temporal o la copia de seguridad del original, estará en la carpeta del archivo ('.f.txt.tmp.*' o '.f.txt.orig.*'; con un enlace simbólico, la carpeta y el nombre de su destino) o en /tmp ('.ns_*'). La sesión se cerró durante la ejecución.");
            _ = isRestaurandoTodavia.Should().BeTrue("precondición: la copia y el temporal se buscaron con la restauración en marcha");
            _ = restos.Should().HaveCount(2, "la copia de seguridad y el temporal están donde dice el error");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("original completo\n");
            _ = Directory.GetFiles(carpeta, ".f.txt.*").Should().BeEmpty("la restauración borra la copia y el temporal al terminar");
        }

        // El candado nunca queda huérfano: lo suelta el núcleo al cerrarse el último descriptor que lo comparte. Tras un
        // SIGKILL al script y a su 'cat', la siguiente escritura funciona al momento. Con SIGKILL solo al bash del script,
        // el 'cat' que escribía o restauraba sigue vivo con el descriptor heredado y la exclusión se mantiene hasta que él
        // termina (sigue escribiendo en el archivo). Tras caer la conexión, el script restaura el original por su cuenta y lo
        // suelta al salir.
        [Theory]
        [InlineData("sigkill_todo", false)]
        [InlineData("sigkill_todo", true)]
        [InlineData("sigkill_bash", false)]
        [InlineData("sigkill_bash_restaurando", false)]
        [InlineData("caida", false)]
        [InlineData("caida", true)]
        public async Task EscrituraEnElSitioInterrumpida_ElCandadoSeSueltaAlTerminarSusProcesos(string interrupcion, bool isSudo)
        {
            // Arrange
            string[] procesosAjenos = _sshd.ProcesosDeConexion();
            HerramientasSsh herramientas = Herramientas(timeout: TimeSpan.FromSeconds(40));
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            bool isRestaurando = interrupcion == "sigkill_bash_restaurando";
            bool isSoloBash = interrupcion.StartsWith("sigkill_bash", StringComparison.Ordinal);
            await SustituirComandoAsync(herramientas, "cat", isRestaurando ? CatFalso("exit 1", EsperaInterrumpible()) : CatFalso(EsperaInterrumpible()));
            if (isSudo)
                await SimularSudoAsync(herramientas);
            Task<ResultadoEscritura> escritura = herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo contenido\n", overwrite: true, sudo: isSudo);
            string catVivo = $"{Programa("cat")} -- {carpeta}/.f.txt.{(isRestaurando ? "orig" : "tmp")}.";
            await EsperasPrueba.EsperarHastaAsync(() => HasProcesos(catVivo), TimeSpan.FromSeconds(20));
            // El 'cat' y el script, como los anotó el falso al arrancar: las señales solo van a ellos comprobados
            // (SenalesComprobadas).
            (SenalesComprobadas.Proceso cat, _, SenalesComprobadas.Proceso script) = ScriptDelFalso("cat");
            bool isCandadoTomado = !IsCandadoLibre(archivo);

            // Act
            if (interrupcion == "caida")
                _ = Bash($"kill -9 {string.Join(' ', _sshd.ProcesosDeConexion().Except(procesosAjenos))}");
            else
                SenalesComprobadas.Mandar("KILL", _sshd.MaestroAnotado(), interrupcion == "sigkill_todo" ? [new(script), new(cat)] : [new(script)]);
            _ = await Record.ExceptionAsync(() => escritura);
            Exception? mientrasEscribeElCat = null;
            if (isSoloBash)
            {
                await Task.Delay(500);
                _ = IsCandadoLibre(archivo).Should().BeFalse("el 'cat' que escribía o restauraba sigue vivo con el descriptor del candado");

                // Sin reiniciar el shell, que con su SIGHUP mataría al 'cat'.
                mientrasEscribeElCat = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync(Destino, archivo, "SIGUIENTE\n", overwrite: true));
                // El 'cat' quedó huérfano (su script murió): se suelta sin señal, que ya no desciende del maestro.
                SoltarEspera();
            }

            await EsperasPrueba.EsperarHastaAsync(() => IsCandadoLibre(archivo), TimeSpan.FromSeconds(15));
            string trasInterrupcion = await File.ReadAllTextAsync(archivo);
            File.Delete(Programa("cat"));
            _ = herramientas.ReiniciarShell(Destino);
            if (isSudo)
                await SimularSudoAsync(herramientas);
            ResultadoEscritura siguiente = await herramientas.EscribirArchivoAsync(Destino, archivo, "SIGUIENTE\n", overwrite: true, sudo: isSudo);

            // Assert
            _ = isCandadoTomado.Should().BeTrue();
            _ = trasInterrupcion.Should().Be(interrupcion switch
            {
                "caida" => "original completo\n",
                "sigkill_bash_restaurando" => "ori",
                _ => "nue"
            });
            if (isSoloBash)
                _ = mientrasEscribeElCat!.Message.Should().StartWith($"Error: {TextoCandadoOcupado} {archivo} ");
            _ = siguiente.Mensaje.Should().StartWith("Archivo escrito correctamente");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("SIGUIENTE\n");
        }

        // Cadena de herramientas del candado: flock de util-linux; si no funciona, python3; si tampoco, perl. Cada una debe
        // excluir de verdad: con el flock del archivo en manos de otro proceso (aquí, un 'flock ... sleep' lanzado por la
        // prueba), la escritura, el anexado y el reemplazo fallan sin tocarlo, y al soltarlo funcionan. Una herramienta que
        // no funciona (aquí, una falsa que sale con 127, como una orden que no existe) nunca cuenta como «ocupado»: se prueba
        // la siguiente. Sin ninguna, se escribe sin exclusión y la respuesta lo avisa. Con una sola herramienta disponible
        // (solo_flock, solo_python3), basta ella: así ninguna de las otras puede tapar que su rama falle o desaparezca (p.
        // ej. un flock sin -E 75, cuyo «ocupado» sería el 1 de «no funciona»). Un flock sin -E como el de busybox (sale con
        // 1 y sin escribir nada si está ocupado; rechaza -E con su ayuda), sin python3 ni perl, también basta; uno que no
        // supera la comprobación sobre el temporal (siempre 1, o siempre 0: no detecta el candado de otro)
        // no se usa y se escribe sin exclusión, con el aviso, igual que uno que avisa con un mensaje de que el candado está
        // ocupado (su 1 no se distingue del de «no funciona»); y si la supera pero sobre el archivo falla con un mensaje (como
        // en un sistema de archivos que no admite flock), su 1 no es «ocupado»: también se escribe sin exclusión, con el aviso.
        [Theory]
        [InlineData("flock", false)]
        [InlineData("flock", true)]
        [InlineData("solo_flock", false)]
        [InlineData("python3", false)]
        [InlineData("python3", true)]
        [InlineData("solo_python3", false)]
        [InlineData("perl", false)]
        [InlineData("busybox", false)]
        [InlineData("busybox", true)]
        [InlineData("sin_e_siempre_1", false)]
        [InlineData("sin_e_siempre_0", false)]
        [InlineData("sin_e_no_admitido", false)]
        [InlineData("sin_e_ocupado_con_mensaje", false)]
        [InlineData("ninguna", false)]
        public async Task CandadoEnManosDeOtroProceso_LasOperacionesFallanSinTocarYAlSoltarloFuncionan(string herramienta, bool isSudo)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas(timeout: TimeSpan.FromSeconds(40));
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            string[] inservibles = herramienta switch
            {
                "flock" => [],
                "solo_flock" => ["python3", "perl"],
                "python3" => ["flock"],
                "solo_python3" => ["flock", "perl"],
                "perl" => ["flock", "python3"],
                "busybox" or "sin_e_siempre_1" or "sin_e_siempre_0" or "sin_e_no_admitido" or "sin_e_ocupado_con_mensaje" => ["python3", "perl"],
                _ => ["flock", "python3", "perl"]
            };
            foreach (string nombre in inservibles)
                await SustituirComandoAsync(herramientas, nombre, "exit 127");
            string? flockSinE = herramienta switch
            {
                "busybox" => "exec /usr/bin/flock \"$@\" 2>/dev/null",
                "sin_e_siempre_1" => "exit 1",
                "sin_e_siempre_0" => "exit 0",
                "sin_e_ocupado_con_mensaje" => "/usr/bin/flock \"$@\" 2>/dev/null || { echo 'flock: no se pudo tomar el candado' >&2; exit 1; }",
                "sin_e_no_admitido" => $"for a; do ultimo=$a; done\ncase $(readlink /proc/$$/fd/$ultimo) in '{carpeta}'/*) echo 'flock: Operation not supported' >&2; exit 1 ;; esac\nexec /usr/bin/flock \"$@\" 2>/dev/null",
                _ => null
            };
            if (flockSinE is not null)
                await SustituirComandoAsync(herramientas, "flock", $"for a; do [ \"$a\" = -E ] && {{ printf 'flock: unrecognized option: E\\nBusyBox v1.37.0 multi-call binary.\\n\\nUsage: flock [-sxun] FD | {{ FILE [-c] PROG ARGS }}\\n' >&2; exit 1; }}; done\n{flockSinE}");
            bool isSinExclusion = herramienta is "ninguna" or "sin_e_siempre_1" or "sin_e_siempre_0" or "sin_e_no_admitido" or "sin_e_ocupado_con_mensaje";
            if (isSudo)
                await SimularSudoAsync(herramientas);
            // La comprobación del flock sin -E crea su temporal con mktemp en el /tmp de la sesión (el TMPDIR del shell no
            // llega al script): el mktemp de la prueba lo anota y no debe quedar ninguno.
            await RegistrarTemporalesAsync(herramientas);
            string[] entradas = Directory.GetFileSystemEntries(carpeta);
            // Sin -n: la espera de abajo toma un instante el mismo candado para mirarlo, y con -n este flock podía salir sin él.
            using Process ajeno = Process.Start("flock", [archivo, "sleep", "37.5"]);
            await EsperasPrueba.EsperarHastaAsync(() => !IsCandadoLibre(archivo), TimeSpan.FromSeconds(10));

            try
            {
                // Act
                Exception? escritura = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync(Destino, archivo, "ESCRITA\n", overwrite: true, sudo: isSudo));
                string trasEscritura = Bash($"cat '{archivo}'");
                Exception? anexado = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync(Destino, archivo, "ANEXADA\n", append: true, sudo: isSudo));
                Exception? reemplazo = await Record.ExceptionAsync(() => herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "ESCRITA", "REEMPLAZADA", sudo: isSudo));
                string[] entradasConCandado = Directory.GetFileSystemEntries(carpeta);
                SoltarCandadoAjeno(ajeno);
                ResultadoEscritura libre = await herramientas.EscribirArchivoAsync(Destino, archivo, "LIBRE\n", overwrite: true, sudo: isSudo);
                ResultadoEscritura libreAnexado = await herramientas.EscribirArchivoAsync(Destino, archivo, "MAS\n", append: true, sudo: isSudo);

                // Assert
                if (isSinExclusion)
                {
                    _ = escritura.Should().BeNull();
                    _ = anexado.Should().BeNull();
                    _ = reemplazo.Should().BeNull();
                    _ = trasEscritura.Should().Be("ESCRITA");
                    _ = libre.Mensaje.Should().Contain("El script no pudo tomar el candado del archivo (flock)").And.EndWith("La escritura no estuvo protegida frente a otra simultánea sobre el mismo archivo.");
                    _ = libreAnexado.Mensaje.Should().Contain("El script no pudo tomar el candado del archivo (flock)");
                }
                else
                {
                    string ocupado = $"Error: {TextoCandadoOcupado} {archivo} (otro proceso tiene tomado su candado, flock: otra operación sobre el archivo o un programa que lo tiene abierto con candado, como una aplicación .NET). No se ha modificado: reintenta cuando termine.";
                    _ = escritura!.Message.Should().Be(ocupado);
                    _ = anexado!.Message.Should().Be(ocupado);
                    _ = reemplazo!.Message.Should().Be(ocupado);
                    _ = trasEscritura.Should().Be("original completo");
                    _ = entradasConCandado.Should().BeEquivalentTo(entradas);
                    _ = libre.Mensaje.Should().NotContain("candado");
                    _ = libreAnexado.Mensaje.Should().Be($"Contenido anexado correctamente a: {archivo} (4 bytes; saltos de línea: 0 CRLF y 1 LF).");
                }

                _ = (await File.ReadAllTextAsync(archivo)).Should().Be("LIBRE\nMAS\n");
                if (flockSinE is not null)
                    _ = TemporalesFuera().Should().Contain(t => t.StartsWith("/tmp/tmp.", StringComparison.Ordinal), "la comprobación del flock sin -E creó su temporal en /tmp");
                _ = TemporalesFuera().Where(File.Exists).Should().BeEmpty("ninguna operación deja temporales en el /tmp de la sesión");
            }
            finally
            {
                SoltarCandadoAjeno(ajeno);
            }
        }

        // El candado se liga al archivo que está en la ruta: si entre abrirlo y bloquearlo se sustituye por otro (un
        // renombrado encima), el candado del inodo viejo no excluye a nadie y se vuelve a tomar sobre el nuevo. Aquí un flock
        // falso hace la sustitución la primera vez; con el archivo nuevo en manos de otro proceso, la escritura falla sin
        // tocarlo; libre, se escribe en el nuevo.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ArchivoSustituidoMientrasSeTomaElCandado_SeVuelveATomarSobreElNuevo(bool isNuevoOcupado)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas(timeout: TimeSpan.FromSeconds(40));
            string archivo = Ruta("f.txt");
            await File.WriteAllTextAsync(archivo, "viejo\n");
            string marca = Ruta("sustituido");
            using ProcesosAnotados ocupante = new();
            string ocupar = isNuevoOcupado ? $"( eval \"exec $5<&-\"; exec /usr/bin/flock -n '{archivo}' sleep 21.5 ) </dev/null >/dev/null 2>&1 &\n{ocupante.AnotarUltimo}\nsleep 0.5\n" : string.Empty;
            await SustituirComandoAsync(herramientas, "flock", $"if [ ! -e '{marca}' ]; then\n: > '{marca}'\nprintf 'nuevo\\n' > '{archivo}.otro'\nmv -f '{archivo}.otro' '{archivo}'\n{ocupar}fi\nexec /usr/bin/flock \"$@\"");

            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync(Destino, archivo, "ESCRITA\n", overwrite: true));
                string contenido = Bash($"cat '{archivo}'");

                // Assert
                _ = File.Exists(marca).Should().BeTrue();
                if (isNuevoOcupado)
                {
                    _ = error!.Message.Should().StartWith($"Error: {TextoCandadoOcupado} {archivo} ");
                    _ = contenido.Should().Be("nuevo");
                }
                else
                {
                    _ = error.Should().BeNull();
                    _ = contenido.Should().Be("ESCRITA");
                }
            }
            finally
            {
                ocupante.MatarHijos();
            }
        }

        // Un archivo con permiso de escritura pero no de lectura (0200) también lleva candado: se abre para anexar, sin
        // truncarlo (flock no depende del modo de apertura), porque todavía se le puede anexar y, con sudo, escribir en el
        // sitio. Durante la restauración de una escritura en el sitio con sudo interrumpida, un anexado sin sudo (que no
        // puede leerlo) falla al momento sin tocarlo; con sudo, también. Antes, sin permiso de lectura no se tomaba el
        // candado: el anexado se confirmaba como correcto y la restauración lo borraba.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnexadoSobreUnArchivoSinPermisoDeLectura_DuranteLaRestauracion_FallaAlMomentoSinTocarlo(bool isSudoAnexado)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas(timeout: TimeSpan.FromSeconds(40));
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            _ = Bash($"chmod 0200 '{archivo}'");
            await SustituirComandoAsync(herramientas, "cat", CatConRestauracionLenta(6));
            await SimularSudoAsync(herramientas);
            Task<ResultadoEscritura> primera = herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo contenido\n", overwrite: true, sudo: true);
            await EsperasPrueba.EsperarHastaAsync(() => HasProcesos($"{Programa("cat")} -- {carpeta}/.f.txt.tmp."), TimeSpan.FromSeconds(20));
            _ = await herramientas.DesconectarAsync(Destino);
            _ = await Record.ExceptionAsync(() => primera);
            await EsperasPrueba.EsperarHastaAsync(() => HasProcesos($"{Programa("cat")} -- {carpeta}/.f.txt.orig."), TimeSpan.FromSeconds(10));
            File.Delete(Programa("cat"));
            if (isSudoAnexado)
                await SimularSudoAsync(herramientas);
            string[] entradas = Directory.GetFileSystemEntries(carpeta);

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync(Destino, archivo, "ANEXADO\n", append: true, sudo: isSudoAnexado));
            bool isRestaurandoTodavia = HasProcesos($"{Programa("cat")} -- {carpeta}/.f.txt.orig.");
            string[] entradasTrasAnexado = Directory.GetFileSystemEntries(carpeta);
            await EsperasPrueba.EsperarHastaAsync(() => !HasProcesos(Programa("cat")), TimeSpan.FromSeconds(30));
            await EsperasPrueba.EsperarHastaAsync(() => IsCandadoLibre(archivo), TimeSpan.FromSeconds(10));
            ResultadoEscritura libre = await herramientas.EscribirArchivoAsync(Destino, archivo, "ANEXADO\n", append: true, sudo: isSudoAnexado);
            _ = Bash($"chmod 0600 '{archivo}'");

            // Assert
            _ = isRestaurandoTodavia.Should().BeTrue("el anexado tenía que llegar durante la restauración");
            _ = error.Should().BeOfType<NativeSshException>();
            _ = error!.Message.Should().StartWith($"Error: {TextoCandadoOcupado} {archivo} ");
            _ = entradasTrasAnexado.Should().BeEquivalentTo(entradas, "el anexado no puede tocar nada");
            _ = libre.Mensaje.Should().Be($"Contenido anexado correctamente a: {archivo} (8 bytes; saltos de línea: 0 CRLF y 1 LF).", "terminada la restauración, el anexado toma el candado y no avisa de nada");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("original completo\nANEXADO\n");
        }

        // La lectura previa de ssh_replace_file_content toma el candado compartido: coexiste con otro lector compartido
        // (aquí, un 'flock -s ... sleep' lanzado por la prueba que el 'base64' sin argumentos de la lectura suelta antes de
        // codificar; el protocolo del shell también usa base64, con -d) y
        // la escritura posterior, con el exclusivo, ya lo encuentra libre. Con un candado exclusivo en la lectura, el
        // reemplazo fallaría al leer aunque nadie estuviera escribiendo.
        [Fact]
        public async Task Reemplazo_LecturaPreviaConOtroLectorCompartido_CoexisteYReemplaza()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas(timeout: TimeSpan.FromSeconds(40));
            string archivo = Ruta("compartido.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            using Process lector = Process.Start("flock", ["-s", "-n", archivo, "sleep", "38.5"]);
            await EsperasPrueba.EsperarHastaAsync(() => Bash($"pgrep -P {lector.Id}").Length > 0, TimeSpan.FromSeconds(10));
            string soltado = Ruta("lector_soltado");
            // Mata el 'sleep' del lector (el hijo de su 'flock') y espera a que el 'flock' termine (un zombi ya no tiene el candado).
            // Solo si el pid del lector sigue siendo el que lanzó la prueba (su instante de arranque): si hubiera terminado, el
            // número podría ser ya de otro proceso del usuario.
            string instanteLector = ProcesosAnotados.InstanteArranque(lector.Id);
            await SustituirComandoAsync(herramientas, "base64", $"if [ $# = 0 ] && [ \"$(read -r l < /proc/{lector.Id}/stat && l=${{l##*) }} && set -- $l && echo ${{20}})\" = '{instanteLector}' ] && pkill -P {lector.Id}; then\n  while ps -o stat= -p {lector.Id} | grep -qv '^Z'; do sleep 0.05; done\n  : > '{soltado}'\nfi\nexec /usr/bin/base64 \"$@\"");

            try
            {
                // Act
                ResultadoEscritura resultado = await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "antes", "despues");

                // Assert
                _ = File.Exists(soltado).Should().BeTrue("el lector compartido tenía que seguir vivo durante la lectura previa");
                _ = resultado.Reemplazos.Should().Be(1);
                _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            }
            finally
            {
                // Por su Process, con su árbol (el 'flock' y su 'sleep'), si sigue vivo.
                if (!lector.HasExited)
                    lector.Kill(entireProcessTree: true);
                lector.WaitForExit();
            }
        }

        // 'flock ARCHIVO sleep 37.5' de la prueba: el candado lo tiene también el 'sleep', que hereda el descriptor. Se mata por
        // su Process, con su árbol (el 'flock' y su 'sleep'), lo que lanzó la prueba.
        private static void SoltarCandadoAjeno(Process ajeno)
        {
            if (!ajeno.HasExited)
                ajeno.Kill(entireProcessTree: true);
            ajeno.WaitForExit();
        }

        // Nadie tiene el flock del archivo. Las pruebas leen el archivo después: .NET toma un flock compartido al abrirlo
        // (así emula FileShare en Unix) y falla mientras un script tenga el exclusivo. Se abre para leer o, si no se puede
        // (archivo 0200), para anexar, como el script.
        private static bool IsCandadoLibre(string archivo) => Bash($"{{ exec 9<'{archivo}' || exec 9>>'{archivo}'; }} 2>/dev/null && flock -n -E 75 9; echo $?") == "0";
    }
}

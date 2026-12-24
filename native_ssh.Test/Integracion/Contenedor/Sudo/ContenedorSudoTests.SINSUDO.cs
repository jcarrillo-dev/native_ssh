using System.Linq;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // sudo=true sin sudo en el servidor, con el sudo del contenedor apartado (dentro del contenedor, y restaurado al
    // terminar): las herramientas que preparan y suben antes de colocar (ssh_upload_file y ssh_write_file con un contenido
    // volcado, por canales exec y por el shell cuando el servidor no admite otro canal) lo comprueban antes de preparar nada:
    // ningún canal de datos, ningún byte del contenido, ningún temporal en el directorio de subidas y el mensaje de sin sudo,
    // sin proponer reanudar. Y si sudo desaparece después de abrir el shell (la ruta medida ya no existe), ninguna herramienta
    // con sudo=true ejecuta nada ni culpa a la contraseña: dice que sudo ya no está.
    public sealed partial class ContenedorSudoTests
    {
        private const string SudoApartado = "/usr/bin/ns_sudo_apartado";

        private const string MensajeSudoYaNoEsta = "Error: sudo=true necesita sudo y ya no está en el servidor (al abrir el shell estaba en la ruta medida, que ya no es un ejecutable). No se ha ejecutado nada. Si se instaló en otra ruta, reinicia el shell con ssh_reset_shell para que lo vuelva a buscar.";

        private static readonly McpServer ServidorSinTransporteSinSudo = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task SudoTrueSinSudo_SubidaYEscrituraVolcada_NoPreparanNiMandanNadaYDanElMensajeSinSudo(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string bandeja = Path.Combine(Path.GetTempPath(), $"ns_sinsudo_cont_{Guid.NewGuid():N}");
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { RutaBandeja = bandeja, TamanoTrozoTransferencia = TrozoContenedor, CanalesTransferencia = 1 };
            BandejaLocal.Crear(bandeja, Path.GetTempPath(), Environment.UserName).Asegurar();
            string subidas = $"{opciones.PrefijoParciales}-{entorno.Servidor.Usuario}/subidas";
            await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "sinsudo.bin"), Datos(TrozoContenedor + 77));
            ApartarSudo(entorno);
            try
            {
                string temporalesAntes = Temporales(entorno, subidas);

                // Act
                // a) ssh_upload_file con el shell aún sin abrir.
                FabricaVigilada subida = null!;
                string mensajeSubida = await ConGestorVigiladoAsync(entorno, opciones, f => subida = f, async h => MensajeDe(await Record.ExceptionAsync(() => h.SubirArchivoAsync(entorno.Destino, "sinsudo.bin", $"{entorno.DirectorioRoot}/subido.bin", sudo: true, esperarSegundos: 60))));
                // b) ssh_write_file volcado por canales exec, con el shell aún sin abrir: un trozo (por el canal de la preparación) y varios.
                FabricaVigilada volcadoUno = null!;
                string mensajeVolcadoUno = await ConGestorVigiladoAsync(entorno, opciones, f => volcadoUno = f, h => VolcadoConSudoAsync(h, bandeja, entorno.Destino, $"{entorno.DirectorioRoot}/uno.txt", TrozoContenedor / 2));
                FabricaVigilada volcadoVarios = null!;
                string mensajeVolcadoVarios = await ConGestorVigiladoAsync(entorno, opciones, f => volcadoVarios = f, h => VolcadoConSudoAsync(h, bandeja, entorno.Destino, $"{entorno.DirectorioRoot}/varios.txt", (3 * TrozoContenedor) + 1000));
                // c) ssh_write_file volcado con el shell ya abierto (y su ruta de sudo medida, vacía) y el servidor sin otro canal:
                // por el shell no se manda nada.
                FabricaVigilada porElShell = null!;
                (long BytesShell, int Exec) envioPorElShell = default;
                string mensajePorElShell = await ConGestorVigiladoAsync(entorno, opciones, f => porElShell = f, async h =>
                {
                    ResultadoComando abierto = await h.EjecutarAsync(entorno.Destino, "true", esperarSegundos: 30).ComoComando();
                    _ = abierto.Estado.Should().Be(EstadoPeticionEnum.Completado, abierto.Salida);
                    porElShell.IsCanalesExecRechazados = true;
                    long bytes = porElShell.BytesShell;
                    int exec = porElShell.Exec.Count;
                    string mensaje = await VolcadoConSudoAsync(h, bandeja, entorno.Destino, $"{entorno.DirectorioRoot}/shell.txt", (3 * TrozoContenedor) + 1000);
                    envioPorElShell = (porElShell.BytesShell - bytes, porElShell.Exec.Count - exec);
                    return mensaje;
                });

                // Assert
                salida.WriteLine($"subida: {mensajeSubida}\nvolcado uno: {mensajeVolcadoUno}\nvolcado varios: {mensajeVolcadoVarios}\npor el shell: {mensajePorElShell} (bytes al shell {envioPorElShell.BytesShell}, canales exec {envioPorElShell.Exec})");
                foreach ((string que, string mensaje, FabricaVigilada fabrica) in new[] { ("subida", mensajeSubida, subida), ("volcado de un trozo", mensajeVolcadoUno, volcadoUno), ("volcado de varios trozos", mensajeVolcadoVarios, volcadoVarios), ("volcado por el shell", mensajePorElShell, porElShell) })
                {
                    _ = mensaje.Should().Be("ERROR: " + ConstructorComando.MensajeSinSudo, "{0}: sin sudo no se prepara ni se sube nada, y no se propone reanudar", que);
                    _ = fabrica.Exec.Where(e => e.IsConEntrada).Should().BeEmpty("{0}: ningún canal lleva datos", que);
                    _ = fabrica.Exec.Select(e => ScriptExec.Decodificar(e.Comando)).Where(s => s.Contains("subidas", StringComparison.Ordinal)).Should().BeEmpty("{0}: no se prepara el temporal", que);
                    _ = fabrica.Sftp.Should().Be(0L, "{0}: ningún canal sftp", que);
                }

                _ = envioPorElShell.BytesShell.Should().Be(0, "con el shell abierto y sin sudo medido, por el shell no se manda nada");
                _ = envioPorElShell.Exec.Should().Be(0, "ni se intenta otro canal");
                _ = Temporales(entorno, subidas).Should().Be(temporalesAntes, "no queda ningún temporal en el directorio de subidas");
                _ = entorno.Root("ls -A -- \"$1\"", entorno.DirectorioRoot).Should().BeEmpty("no se ha escrito ningún destino");
            }
            finally
            {
                RestaurarSudo(entorno);
                Directory.Delete(bandeja, recursive: true);
            }
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task SudoTrue_SudoDesapareceTrasAbrirElShell_CadaHerramientaDiceQueYaNoEstaSinEjecutarNada(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1);
            string directorio = entorno.DirectorioRoot;
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            string temporalesAntes = Temporales(entorno, subidas);
            _ = entorno.Root("printf 'x=VIEJO\\n' > \"$1/existente.conf\" && printf 'antes\\n' > \"$1/anexo.log\" && printf 'antes\\n' > \"$1/subido.bin\"", directorio);
            await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "subido.bin"), Datos(TrozoContenedor + 77));
            ResultadoComando abierto = await h.EjecutarAsync(entorno.Destino, "true", esperarSegundos: 30).ComoComando();
            _ = abierto.Estado.Should().Be(EstadoPeticionEnum.Completado, abierto.Salida);
            ApartarSudo(entorno);
            try
            {
                // Act
                string escritura = MensajeDe(await Record.ExceptionAsync(() => h.EscribirArchivoAsync(entorno.Destino, $"{directorio}/nuevo.conf", "contenido\n", sudo: true)));
                string anexado = MensajeDe(await Record.ExceptionAsync(() => h.EscribirArchivoAsync(entorno.Destino, $"{directorio}/anexo.log", "otra\n", append: true, sudo: true)));
                string reemplazo = MensajeDe(await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync(entorno.Destino, $"{directorio}/existente.conf", "VIEJO", "NUEVO", sudo: true)));
                string volcado = await VolcadoConSudoAsync(h, bandeja, entorno.Destino, $"{directorio}/volcado.txt", TrozoContenedor / 2);
                string subida = MensajeDe(await Record.ExceptionAsync(() => h.SubirArchivoAsync(entorno.Destino, "subido.bin", $"{directorio}/subido.bin", overwrite: true, sudo: true, esperarSegundos: 60)));
                string[] temporalesDejados = TemporalesNuevos(entorno, subidas, temporalesAntes);

                // Assert
                salida.WriteLine($"escritura: {escritura}\nanexado: {anexado}\nreemplazo: {reemplazo}\nvolcado: {volcado}\nsubida: {subida}\ntemporales dejados: {string.Join(' ', temporalesDejados)}");
                _ = escritura.Should().Be("ERROR: " + MensajeSudoYaNoEsta);
                _ = anexado.Should().Be("ERROR: " + MensajeSudoYaNoEsta);
                _ = reemplazo.Should().Be("ERROR: " + MensajeSudoYaNoEsta, "no culpa a la contraseña ni a los permisos de sudo");
                _ = volcado.Should().StartWith("ERROR: " + MensajeSudoYaNoEsta);
                _ = subida.Should().Contain(MensajeSudoYaNoEsta);
                foreach (string mensaje in (string[])[escritura, anexado, reemplazo, volcado, subida])
                    _ = mensaje.Should().NotContain("No such file").And.NotContain("contraseña incorrecta");
                _ = entorno.Root("cat \"$1/existente.conf\" \"$1/anexo.log\" \"$1/subido.bin\"; ls -A \"$1\" | sort | tr '\\n' ' '", directorio).Should().Be("x=VIEJO\nantes\nantes\nanexo.log existente.conf subido.bin ");
                _ = temporalesDejados.Should().ContainSingle("lo subido que no llega a colocarse se queda en el servidor para reanudar la subida, y el volcado no deja nada");
            }
            finally
            {
                RestaurarSudo(entorno);
                BorrarTemporalesNuevos(entorno, subidas, temporalesAntes);
                Directory.Delete(bandeja, recursive: true);
            }
        }

        // sudo desaparece entre la lectura y la escritura de ssh_replace_file_content (la lectura ya pasó con sudo, autenticado
        // en el terminal): la escritura no ejecuta nada, el error dice que sudo ya no está (no un código sin explicar ni la
        // contraseña) y el archivo queda como estaba.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task Reemplazo_SudoDesapareceEntreLaLecturaYLaEscritura_DiceQueYaNoEstaSinEscribir(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string archivo = $"{entorno.DirectorioRoot}/existente.conf";
            _ = entorno.Root("printf 'x=VIEJO\\n' > \"$1\" && chmod 600 \"$1\"", archivo);
            List<string> fases = [];
            HerramientasSsh h = new(entorno.Gestor, entorno.Servidor.Opciones())
            {
                AntesDeEncolarReemplazoPrueba = fase =>
                {
                    fases.Add(fase);
                    if (fase == "escritura")
                        ApartarSudo(entorno);
                    return Task.CompletedTask;
                }
            };
            await entorno.AutenticarSudoAsync(h);
            try
            {
                // Act
                string reemplazo = MensajeDe(await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync(entorno.Destino, archivo, "VIEJO", "NUEVO", sudo: true)));

                // Assert
                salida.WriteLine($"fases: {string.Join(' ', fases)}\nreemplazo: {reemplazo}");
                _ = fases.Should().Equal(["lectura", "escritura"], "la lectura pasó con sudo y sudo se apartó justo antes de encolar la escritura");
                _ = reemplazo.Should().Be("ERROR: " + MensajeSudoYaNoEsta, "la escritura no culpa a la contraseña ni da un código sin explicar");
                _ = entorno.Root("cat \"$1\"; ls -A \"$2\" | tr '\\n' ' '", archivo, entorno.DirectorioRoot).Should().Be("x=VIEJO\nexistente.conf ", "no se ha escrito nada ni queda ningún temporal");
            }
            finally
            {
                RestaurarSudo(entorno);
            }
        }

        // ssh_info dice si sudo=true encontrará sudo con las mismas rutas en que lo busca el shell (no con el PATH): con el
        // sudo de Debian en /usr/sbin, que el PATH de un usuario de Debian no lleva, dice esa ruta.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        public async Task Info_SudoFueraDelPath_DiceLaRutaEnQueLoEncuentraSudoTrue(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            _ = entorno.Root("[ -e /usr/bin/sudo ] && [ ! -e /usr/sbin/sudo ] && mv /usr/bin/sudo /usr/sbin/sudo && echo movido").Should().Be("movido\n");
            try
            {
                // Act
                string info = await herramientas.InformarHerramientaAsync(entorno.Destino, herramienta: "ssh_write_file");

                // Assert
                salida.WriteLine(info);
                _ = info.Should().Contain("sudo en '/usr/sbin/sudo' (la ruta que usa sudo=true; no se sondea si tienes permiso)").And.NotContain("sudo no está en el PATH").And.NotContain("sudo en el PATH");
            }
            finally
            {
                _ = entorno.Root("if [ -e /usr/sbin/sudo ] && [ ! -e /usr/bin/sudo ]; then mv /usr/sbin/sudo /usr/bin/sudo; fi; [ -u /usr/bin/sudo ] && [ -x /usr/bin/sudo ] && echo restaurado").Should().Be("restaurado\n");
            }
        }

        // Aparta el sudo del contenedor (con su bit setuid: mv no lo cambia) y comprueba que no queda en ninguna de las rutas en
        // que lo busca el shell (en la familia Red Hat y en Debian, /bin y /sbin son enlaces a /usr/bin y /usr/sbin).
        private static void ApartarSudo(Entorno entorno) =>
            _ = entorno.Root($"[ -e /usr/bin/sudo ] && [ ! -e {SudoApartado} ] && mv /usr/bin/sudo {SudoApartado} && for p in {string.Join(' ', RutasShell.CandidatasSudo)}; do [ ! -e \"$p\" ] || {{ echo \"queda $p\"; exit 1; }}; done; echo apartado").Should().Be("apartado\n");

        private static void RestaurarSudo(Entorno entorno) =>
            _ = entorno.Root($"if [ -e {SudoApartado} ] && [ ! -e /usr/bin/sudo ]; then mv {SudoApartado} /usr/bin/sudo; fi; [ -u /usr/bin/sudo ] && [ -x /usr/bin/sudo ] && echo restaurado").Should().Be("restaurado\n");

        // Los temporales del directorio de subidas del usuario de prueba (de otras pruebas también: se compara antes y después).
        private static string Temporales(Entorno entorno, string subidas) => entorno.Root("ls -A -- \"$1\" 2>/dev/null | sort; true", subidas);

        // Los que hay ahora y no estaban en 'antes' (la salida de Temporales al empezar la prueba): los de esta prueba.
        private static string[] TemporalesNuevos(Entorno entorno, string subidas, string antes)
        {
            HashSet<string> previos = [.. antes.Split('\n', StringSplitOptions.RemoveEmptyEntries)];
            return [.. Temporales(entorno, subidas).Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(nombre => !previos.Contains(nombre))];
        }

        // El contenedor lo comparten todas las pruebas de la clase, y una subida que no llega a colocarse deja su temporal en
        // el servidor para reanudarla: la prueba que acaba así borra los suyos, uno a uno y por su nombre, para que la que
        // cuenta los temporales del directorio de subidas no se encuentre con uno ajeno. Los que ya estaban no se tocan.
        private static void BorrarTemporalesNuevos(Entorno entorno, string subidas, string antes)
        {
            foreach (string nombre in TemporalesNuevos(entorno, subidas, antes))
                _ = entorno.Servidor.RootConCodigo("rm -f -- \"$1\"", $"{subidas}/{nombre}");
        }

        // Con un gestor propio sobre la fábrica real vigilada, que se libera al terminar.
        private static async Task<string> ConGestorVigiladoAsync(Entorno entorno, OpcionesNativeSsh opciones, Action<FabricaVigilada> alCrear, Func<HerramientasSsh, Task<string>> llamada)
        {
            FabricaVigilada? vigilada = null;
            GestorSesiones gestor = entorno.Servidor.Gestor(opciones, real =>
            {
                vigilada = new FabricaVigilada(real);
                alCrear(vigilada);
                return vigilada;
            });
            try
            {
                return await llamada(new HerramientasSsh(gestor, opciones));
            }
            finally
            {
                await gestor.DisposeAsync();
            }
        }

        private static string MensajeDe(Exception? ex) => ex is null ? "sin error" : "ERROR: " + ex.Message;

        // Un ssh_write_file con sudo=true de un contenido volcado de 'bytes' (como lo deja el transporte): 'ERROR: ' y el
        // mensaje del error, o el de la respuesta.
        private static async Task<string> VolcadoConSudoAsync(HerramientasSsh h, string bandeja, string destino, string ruta, int bytes)
        {
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(bandeja, Path.GetTempPath(), Environment.UserName), 1024);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"x\",\"ruta\":\"y\",\"contenido\":{JsonSerializer.Serialize(Contenido(bytes))}}}}}}}");
            int longitud = mensaje.Length;
            ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporteSinSudo, new JsonRpcRequest { Id = new RequestId(9), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(9));
            try
            {
                return (await h.EscribirArchivoAsync(destino, ruta, volcado.Marca, overwrite: true, sudo: true, contexto: contexto)).Mensaje;
            }
            catch (NativeSshException ex)
            {
                return "ERROR: " + ex.Message;
            }
            finally
            {
                contenidos.Soltar(volcado);
            }
        }
    }
}

using FluentAssertions;
using System.Linq;
using System.Text.Json;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Herramientas
{
    public sealed partial class HerramientasSshTests
    {
        [Fact]
        public async Task Json_CamelCaseEstadoComoTextoYSinNulos()
        {
            // Arrange
            ResultadoComando resultado = await _herramientas.EjecutarAsync("servidor", "hola").ComoComando();

            // Act
            string json = JsonSerializer.Serialize(resultado, ContextoJsonNativeSsh.OpcionesHerramientas);

            // Assert
            _ = json.Should().Contain("\"estado\":\"Completado\"");
            _ = json.Should().Contain("\"codigoSalida\":2");
            _ = json.Should().NotContain("aviso");
            _ = json.Should().NotContain("segundosSinSalida");
        }

        [Fact]
        public void Json_ContratosDeEscrituraYDirectorio_CamelCaseYSinNulos()
        {
            // Act
            string escritura = JsonSerializer.Serialize(new ResultadoEscritura("a.txt", 3, null, false, "m"), ContextoJsonNativeSsh.OpcionesHerramientas);
            string directorio = JsonSerializer.Serialize(new ResultadoDirectorioTrabajo("ana@s:22", null, "m"), ContextoJsonNativeSsh.OpcionesHerramientas);

            // Assert
            _ = escritura.Should().Be("{\"ruta\":\"a.txt\",\"bytes\":3,\"isAtomica\":false,\"mensaje\":\"m\"}");
            _ = directorio.Should().Be("{\"destino\":\"ana@s:22\",\"mensaje\":\"m\"}");
        }

        [Fact]
        public async Task HerramientasDeSoloLectura_VanPorCanalExecSinAbrirElShell()
        {
            // Act
            _ = await _herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3);
            _ = await _herramientas.ConsultarMetadatosAsync("servidor", "archivo.txt");
            _ = await _herramientas.BuscarAsync("servidor", "algo");
            _ = await _herramientas.BuscarPorNombreAsync("servidor", "*.service");
            _ = await _herramientas.ListarDirectoriosAsync("servidor", "proyecto");

            // Assert
            ConexionFalsa conexion = _fabrica.Ultima!;
            // Uno por herramienta y, como sus rutas son relativas, el que mide el directorio de partida (una vez por conexión).
            _ = conexion.ComandosExec.Count(c => !FabricaFalsa.IsMedidaHome(c)).Should().Be(5);
            _ = conexion.ComandosExec.Count(FabricaFalsa.IsMedidaHome).Should().Be(1);
            _ = conexion.ShellsAbiertos.Should().Be(0);
            _ = _gestor.ListarPeticiones().Should().BeEmpty();
            _ = conexion.ComandosExec.Should().AllSatisfy(c => c.Should().StartWith("bash --posix --noprofile --norc -c '"));
        }

        [Fact]
        public async Task EscriturasSetCwdYExec_SiguenPorElShell()
        {
            // Act
            _ = await _herramientas.EscribirArchivoAsync("servidor", "nuevo.txt", "hola");
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", "linea 3", "linea 3b");
            _ = await _herramientas.FijarDirectorioAsync("servidor", "/var/www/proyecto");
            _ = await _herramientas.EjecutarAsync("servidor", "hola").ComoComando();

            // Assert
            _ = _fabrica.Ultima!.ComandosExec.Should().BeEmpty();
            _ = _fabrica.Ultima!.ShellsAbiertos.Should().Be(1);
        }

        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task LecturasSimultaneas_RespetanElLimiteDeCanalesExecPorConexion()
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0);
            _fabrica.BloqueoExec = bloqueo;
            Task<string>[] lecturas = [.. Enumerable.Range(0, SesionShell.MaxCanalesExecSimultaneos + 2).Select(_ => _herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3))];
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.Ultima?.ExecActivos == SesionShell.MaxCanalesExecSimultaneos);
            await Task.Delay(200);
            int activosEnEstado = _herramientas.Estado().Sesiones.Single().CanalesExecActivos;

            // Act
            _ = bloqueo.Release();
            string[] resultados = await Task.WhenAll(lecturas).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = activosEnEstado.Should().Be(SesionShell.MaxCanalesExecSimultaneos);
            _ = _fabrica.Ultima!.MaxExecSimultaneos.Should().Be(SesionShell.MaxCanalesExecSimultaneos);
            _ = resultados.Should().AllSatisfy(r => r.Should().StartWith("[Líneas 1-3 de 10]"));
            _ = _fabrica.Conexiones.Should().Be(1);
        }

        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task LecturasYComandoSimultaneosSinConexion_AbrenUnaSolaConexion()
        {
            // Arrange
            _fabrica.RetrasoConexion = TimeSpan.FromMilliseconds(200);

            // Act
            Task<string>[] lecturas = [.. Enumerable.Range(0, 3).Select(_ => _herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3))];
            Task<ResultadoComando> comando = _herramientas.EjecutarAsync("servidor", "hola").ComoComando();
            Task<ResultadoMetadatos> metadatos = _herramientas.ConsultarMetadatosAsync("servidor", "archivo.txt");
            _ = await Task.WhenAll(lecturas).WaitAsync(TimeSpan.FromSeconds(5));
            ResultadoComando resultado = await comando.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await metadatos.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = resultado.Salida.Should().Be("eco:hola\n");
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _herramientas.Estado().Sesiones.Single().ConexionesAbiertas.Should().Be(1);
        }

        // El aviso de shell recreado llega en la respuesta de la primera herramienta que usa el shell nuevo, también si es una
        // escritura, una edición o ssh_set_cwd que terminan bien (antes se perdía: ni esa respuesta ni el ssh_exec siguiente lo
        // llevaban), y solo en esa.
        [Theory]
        [InlineData("ssh_write_file")]
        [InlineData("ssh_replace_file_content")]
        [InlineData("ssh_set_cwd")]
        public async Task HerramientaDelShellTrasRecrearlo_LlevaElAvisoDeShellRecreado(string herramienta)
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "a").ComoComando();
            _fabrica.Ultima!.CaerSinCerrarCanal();

            // Act
            string mensaje = herramienta switch
            {
                "ssh_write_file" => (await _herramientas.EscribirArchivoAsync("servidor", "nuevo.txt", "x", overwrite: true)).Mensaje,
                "ssh_replace_file_content" => (await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", "linea 3", "otra")).Mensaje,
                _ => (await _herramientas.FijarDirectorioAsync("servidor", "/var/www/proyecto")).Mensaje
            };
            ResultadoComando siguiente = await _herramientas.EjecutarAsync("servidor", "b").ComoComando();

            // Assert
            _ = mensaje.Should().Contain("Shell remoto recreado: las variables exportadas en comandos anteriores se han perdido.");
            _ = siguiente.Aviso.Should().BeNull();
        }

        [Fact]
        public async Task Lectura_TrasCaidaQueNoCierraElCanal_ElSiguienteExecRecreaElShellEnLaNuevaConexion()
        {
            // Arrange: shell vivo en la primera conexión; la caída no cierra su canal (como SSH.NET con un TCP muerto).
            _ = await _herramientas.EjecutarAsync("servidor", "a").ComoComando();
            ConexionFalsa primera = _fabrica.Ultima!;
            CanalFalso canalViejo = primera.CanalActual!;
            primera.CaerSinCerrarCanal();

            // Act: la lectura reconecta por su canal exec y después llega un ssh_exec.
            string texto = await _herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3);
            bool isCanalViejoCerradoTrasLectura = canalViejo.IsCerrado;
            ResultadoComando comando = await _herramientas.EjecutarAsync("servidor", "b").ComoComando();

            // Assert: el canal muere con la conexión que lo abrió y el shell se recrea sobre la nueva.
            _ = texto.Should().StartWith("[Líneas 1-3 de 10]");
            _ = isCanalViejoCerradoTrasLectura.Should().BeTrue();
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = comando.Salida.Should().Be("eco:b\n");
            _ = comando.Aviso.Should().Contain("Shell remoto recreado");
            _ = _fabrica.Conexiones.Should().Be(2);
            _ = _fabrica.Ultima!.ShellsAbiertos.Should().Be(1);
        }

        [Fact]
        public async Task Lectura_TrasCaerLaConexion_ReconectaYElShellReutilizaLaNueva()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "a").ComoComando();
            ConexionFalsa primera = _fabrica.Ultima!;
            primera.Caer();

            // Act
            string texto = await _herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3);
            ResultadoComando comando = await _herramientas.EjecutarAsync("servidor", "b").ComoComando();

            // Assert
            _ = texto.Should().StartWith("[Líneas 1-3 de 10]");
            _ = comando.Salida.Should().Be("eco:b\n");
            _ = _fabrica.Conexiones.Should().Be(2);
            _ = _fabrica.Ultima!.Should().NotBeSameAs(primera);
            _ = _fabrica.Ultima!.ShellsAbiertos.Should().Be(1);
            // La lectura y, en la conexión nueva y aún sin shell, la medida de su directorio de partida.
            _ = _fabrica.Ultima!.ComandosExec.Where(c => !FabricaFalsa.IsMedidaHome(c)).Should().ContainSingle();
            _ = _fabrica.Ultima!.ComandosExec.Count(FabricaFalsa.IsMedidaHome).Should().Be(1);
        }

        [Fact]
        public async Task CanalesExec_UsanElPathDelLoginCapturadoAlInicializarElShell()
        {
            // Arrange: el login falso exporta otro PATH (p. ej. con ~/.cargo/bin) que el de un canal exec.
            _fabrica.PathLogin = "/home/ana/.cargo/bin:/usr/local/bin:/usr/bin";

            // Act: antes de que exista el shell PTY no hay PATH capturado; después, sí.
            _ = await _herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3);
            string? antes = ScriptExec.DecodificarPath(_fabrica.Ultima!.ComandosExec.Last());
            _ = await _herramientas.EjecutarAsync("servidor", "hola").ComoComando();
            _ = await _herramientas.BuscarAsync("servidor", "algo");
            string? despues = ScriptExec.DecodificarPath(_fabrica.Ultima!.ComandosExec.Last());

            // Assert
            _ = antes.Should().BeNull();
            _ = despues.Should().Be("/home/ana/.cargo/bin:/usr/local/bin:/usr/bin");
            _ = _gestor.ListarSesiones().Single().PathLogin.Should().Be("/home/ana/.cargo/bin:/usr/local/bin:/usr/bin");
        }

        [Fact]
        public async Task SearchFindListDir_SalidaConDatosDescartados_LanzanErrorExplicito()
        {
            // Arrange
            (_, GestorSesiones gestor, HerramientasSsh herramientas) = CrearConSalidaPequena();
            await using GestorSesiones gestorLiberable = gestor;

            // Act
            NativeSshException errorSearch = (await FluentActions.Awaiting(() => herramientas.BuscarAsync("servidor", "enorme"))
                .Should().ThrowAsync<NativeSshException>()).Which;
            NativeSshException errorFind = (await FluentActions.Awaiting(() => herramientas.BuscarPorNombreAsync("servidor", "*.cs", "dir_enorme"))
                .Should().ThrowAsync<NativeSshException>()).Which;
            NativeSshException errorList = (await FluentActions.Awaiting(() => herramientas.ListarDirectoriosAsync("servidor", "dir_enorme"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = errorSearch.Message.Should().Contain("superó");
            _ = errorFind.Message.Should().Contain("superó");
            _ = errorList.Message.Should().Contain("superó");
        }

        // ssh_search corta con head; ssh_find y ssh_list_dir, con el bucle que lee sus nombres terminados en NUL.
        [Fact]
        public async Task SearchFindListDir_LimitanLaSalidaEnElServidor()
        {
            // Act
            _ = await _herramientas.BuscarAsync("servidor", "patron", maxResultados: 7);
            _ = await _herramientas.BuscarPorNombreAsync("servidor", "*.conf", maxResultados: 8);
            _ = await _herramientas.ListarDirectoriosAsync("servidor", maxResultados: 9);

            // Assert
            string[] comandos = [.. _fabrica.Ultima!.Comandos];
            _ = UltimaBusqueda().Should().Contain("| head -n 9");
            _ = comandos.Should().Contain(c => c.Contains("-name '*.conf'", StringComparison.Ordinal) && c.Contains("sort -z | { n=0; r=0; while [ \"$n\" -lt 9 ]", StringComparison.Ordinal));
            _ = comandos.Should().Contain(c => c.Contains("-type d -print0", StringComparison.Ordinal) && c.Contains("sort -z | { n=0; r=0; while [ \"$n\" -lt 10 ]", StringComparison.Ordinal));
        }

        // Los valores del usuario se copian en el script tal cual: ningún separador de línea (CR, CRLF, FF, NEL, LS, PS) se
        // convierte en '\n', ni por canal exec ni por el shell PTY (con y sin sudo).
        [Theory]
        [InlineData("\r")]
        [InlineData("\r\n")]
        [InlineData("\f")]
        [InlineData("\u0085")]
        [InlineData("\u2028")]
        [InlineData("\u2029")]
        public async Task Herramientas_ValoresConSeparadoresDeLinea_LleganAlScriptTalCual(string separador)
        {
            // Arrange
            string ruta = $"x{separador}y";
            string patron = $"p{separador}q";

            // Act
            _ = await _herramientas.LeerArchivoAsync("servidor", ruta, 1, 3);
            _ = await _herramientas.ConsultarMetadatosAsync("servidor", ruta);
            _ = await _herramientas.BuscarAsync("servidor", patron, ruta, $"t{separador}xt");
            _ = await _herramientas.BuscarPorNombreAsync("servidor", patron, ruta);
            _ = await _herramientas.ListarDirectoriosAsync("servidor", ruta);
            _ = await _herramientas.EscribirArchivoAsync("servidor", ruta, "c", overwrite: true);
            _ = await _herramientas.EscribirArchivoAsync("servidor", ruta, "c", append: true, sudo: true);
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", ruta, "linea 3", "otra");
            _ = await _herramientas.FijarDirectorioAsync("servidor", ruta);

            // Assert
            string[] comandos = [.. _fabrica.Ultima!.Comandos];
            // Las lecturas la llevan tal cual; las escrituras y ssh_set_cwd, resuelta con el $HOME capturado (sin directorio fijado).
            _ = comandos.Count(c => c.Contains($"'{ruta}'", StringComparison.Ordinal)).Should().BeGreaterThanOrEqualTo(5);
            _ = comandos.Count(c => c.Contains($"'/home/ana/{ruta}'", StringComparison.Ordinal)).Should().BeGreaterThanOrEqualTo(5);
            _ = UltimaBusqueda().Should().Contain($"'{patron}'").And.Contain($"'{ruta}'").And.Contain($"'*.t{separador}xt'");
            _ = comandos.Should().Contain(c => c.Contains($"-name '{patron}'", StringComparison.Ordinal));
            _ = comandos.Should().NotContain(c => c.Contains("x\ny", StringComparison.Ordinal) || c.Contains("p\nq", StringComparison.Ordinal) || c.Contains("t\nxt", StringComparison.Ordinal));
        }

        // Solo null o la cadena vacía son «sin valor»: una ruta o un patrón de solo blancos es un valor literal que llega al
        // servidor tal cual, nunca un error de «vacío» ni el directorio actual o $HOME en su lugar.
        [Fact]
        public async Task Herramientas_ValoresDeSoloBlancos_SonLiteralesYNoSeSustituyen()
        {
            // Act
            _ = await _herramientas.LeerArchivoAsync("servidor", " ", 1, 3);
            _ = await _herramientas.ConsultarMetadatosAsync("servidor", " ");
            _ = await _herramientas.BuscarAsync("servidor", "  ", " ");
            _ = await _herramientas.BuscarPorNombreAsync("servidor", "  ", " ");
            _ = await _herramientas.ListarDirectoriosAsync("servidor", " ");
            _ = await _herramientas.EscribirArchivoAsync("servidor", " ", "c", overwrite: true);
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", " ", "linea 3", "otra");
            ResultadoDirectorioTrabajo directorio = await _herramientas.FijarDirectorioAsync("servidor", " ");

            // Assert
            string[] comandos = [.. _fabrica.Ultima!.Comandos];
            _ = comandos.Should().Contain(c => c.Contains("head -n 3 -- './ ' | tail -n +1", StringComparison.Ordinal));
            _ = comandos.Should().Contain(c => c.Contains("stat -c", StringComparison.Ordinal) && c.Contains("metadatos './ ' ' ' 2>&1", StringComparison.Ordinal));
            _ = UltimaBusqueda().Should().Contain("'  '").And.Contain("' '");
            _ = comandos.Where(c => c.Contains("find -L . -maxdepth", StringComparison.Ordinal)).Should().HaveCount(2)
                .And.AllSatisfy(c => c.Should().Contain("cd -P -- './ '"));
            _ = comandos.Should().Contain(c => c.Contains("-name '  '", StringComparison.Ordinal));
            _ = comandos.Where(c => c.Contains("base64 -d > \"$tmp\"", StringComparison.Ordinal) || c.Contains("cat -- \"$ruta\" | base64", StringComparison.Ordinal)).Should().HaveCount(3)
                .And.AllSatisfy(c => ConexionFalsa.IsPrimerArgumento(c, "/home/ana/ ").Should().BeTrue(c));
            // Las de las escrituras y ssh_set_cwd, relativas sin directorio fijado, llegan resueltas con el $HOME capturado.
            _ = comandos.Should().Contain(c => c.Contains("ruta='/home/ana/ '", StringComparison.Ordinal) && c.Contains("pwd -P", StringComparison.Ordinal));
            _ = comandos.Should().NotContain(c => c.Contains("'.'", StringComparison.Ordinal));
            // ' ' no es la vuelta a $HOME: la fijación va al directorio validado, no al $HOME capturado.
            _ = _fabrica.Ultima.Fijaciones("/home/ana").Should().Be(0);
            _ = _fabrica.Ultima.Fijaciones("/tmp/trabajo").Should().Be(1);
            _ = directorio.Directorio.Should().Be("/tmp/trabajo");
        }

        // Los listados solo pierden el salto de línea final: los blancos y separadores al principio del primer nombre (o
        // de la primera línea encontrada) y al final del último son datos. En ssh_find y ssh_list_dir, un nombre con un
        // separador de línea o de párrafo de Unicode (U+2028, U+2029) sale escapado como una cadena JSON, entero.
        [Fact]
        public async Task SearchFindListDir_BlancosEnLosExtremosDelListado_SeConservan()
        {
            // Act
            string busqueda = await _herramientas.BuscarAsync("servidor", "patron", "extremos");
            string encontrados = await _herramientas.BuscarPorNombreAsync("servidor", "*", "extremos");
            string listado = await _herramientas.ListarDirectoriosAsync("servidor", "extremos", incluirArchivos: true);

            // Assert
            _ = busqueda.Should().Be($"{LineasConBlancos.Replace('\0', ':')}\n\n[motor: grep -P]");
            const string NombresEscapados = " uno\n\"\\u2028dos\"\n\"tres \\u2029\"";
            _ = encontrados.Should().Be(NombresEscapados);
            _ = listado.Should().Be(NombresEscapados);
        }

        // Un nombre con caracteres de control (categoría Cc: salto de línea, retorno de carro, tabulador, NEL, DEL...) o que
        // empieza por comillas dobles sale entre comillas dobles y escapado como una cadena JSON, en una sola línea; los
        // demás salen tal cual (también una barra invertida o unas comillas en medio del nombre). Las descripciones lo dicen.
        [Fact]
        public async Task FindYListDir_NombresConCaracteresDeControl_SalenEscapadosEnUnaSolaLinea()
        {
            // Act
            string encontrados = await _herramientas.BuscarPorNombreAsync("servidor", "*", "control");
            string listado = await _herramientas.ListarDirectoriosAsync("servidor", "control", incluirArchivos: true);

            // Assert
            string esperado = """
                "a\nb.txt"
                "\"citado\".txt"
                medio"comilla.txt
                dev-disk-by\x2duuid.swap
                "tab\there"
                "\u0085nel\u007F"
                "barra\\ y\r"
                """.ReplaceLineEndings("\n");
            _ = encontrados.Should().Be(esperado);
            _ = listado.Should().Be(esperado);
            _ = new[] { DescripcionDe(nameof(HerramientasSsh.BuscarPorNombreAsync)), DescripcionDe(nameof(HerramientasSsh.ListarDirectoriosAsync)) }
                .Should().AllSatisfy(descripcion => descripcion.Should().Contain("caracteres de control").And.Contain("U+2028, U+2029").And.Contain("entre comillas dobles y escapado como una cadena JSON"));
        }

        // Un NUL no puede viajar en un argumento ni sobrevive a '$(... | base64 -d)' (bash lo descarta): la ruta llegaría
        // sin él, a otro archivo. Se rechaza antes de enviar nada.
        [Fact]
        public async Task Herramientas_ValorConNul_LanzanSinEnviarNada()
        {
            // Arrange
            Func<Task>[] llamadas =
            [
                () => _herramientas.LeerArchivoAsync("servidor", "a\0b"),
                () => _herramientas.ConsultarMetadatosAsync("servidor", "a\0b"),
                () => _herramientas.BuscarAsync("servidor", "patron", "a\0b"),
                () => _herramientas.BuscarAsync("servidor", "pa\0tron"),
                () => _herramientas.BuscarAsync("servidor", "patron", extension: "t\0xt"),
                () => _herramientas.BuscarPorNombreAsync("servidor", "*.txt", "a\0b"),
                () => _herramientas.BuscarPorNombreAsync("servidor", "*\0.txt"),
                () => _herramientas.ListarDirectoriosAsync("servidor", "a\0b"),
                () => _herramientas.EscribirArchivoAsync("servidor", "a\0b", "c", overwrite: true),
                () => _herramientas.EscribirArchivoAsync("servidor", "a\0b", "c", append: true),
                () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "a\0b", "linea 3", "otra"),
                () => _herramientas.FijarDirectorioAsync("servidor", "a\0b"),
                () => _herramientas.EjecutarAsync("servidor", "echo a\0b"),
            ];

            // Act & Assert
            foreach (Func<Task> llamada in llamadas)
                _ = (await FluentActions.Awaiting(llamada).Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("NUL");
            _ = _fabrica.Ultima.Should().BeNull();
        }

        // Un sustituto UTF-16 suelto no tiene representación en UTF-8: codificarlo lo cambiaría por U+FFFD y la ruta, el
        // patrón o el contenido llegarían cambiados. Se rechaza antes de enviar nada.
        [Fact]
        public async Task Herramientas_ValorConSustitutoUtf16Suelto_LanzanSinEnviarNada()
        {
            // Arrange
            const string Suelto = "a\ud800b";
            Func<Task>[] llamadas =
            [
                () => _herramientas.LeerArchivoAsync("servidor", Suelto),
                () => _herramientas.ConsultarMetadatosAsync("servidor", Suelto),
                () => _herramientas.BuscarAsync("servidor", Suelto),
                () => _herramientas.BuscarAsync("servidor", "patron", Suelto),
                () => _herramientas.BuscarAsync("servidor", "patron", extension: Suelto),
                () => _herramientas.BuscarPorNombreAsync("servidor", Suelto),
                () => _herramientas.ListarDirectoriosAsync("servidor", Suelto),
                () => _herramientas.EscribirArchivoAsync("servidor", Suelto, "c", overwrite: true),
                () => _herramientas.EscribirArchivoAsync("servidor", "a.txt", Suelto, overwrite: true),
                () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", Suelto, "linea 3", "otra"),
                () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", Suelto, "otra"),
                () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", "linea 3", Suelto),
                () => _herramientas.FijarDirectorioAsync("servidor", Suelto),
                () => _herramientas.EjecutarAsync("servidor", "echo " + Suelto),
            ];

            // Act & Assert
            foreach (Func<Task> llamada in llamadas)
                _ = (await FluentActions.Awaiting(llamada).Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("UTF-16");
            _ = _fabrica.Ultima.Should().BeNull();
        }
    }
}

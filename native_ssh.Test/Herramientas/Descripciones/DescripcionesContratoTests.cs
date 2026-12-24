using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Descripciones
{
    // La descripción de cada herramienta es su contrato completo (lo único que lee con seguridad un cliente sencillo): las
    // cifras, listas y campos que da salen del código y no pueden quedarse atrás si este cambia.
    public sealed partial class DescripcionesContratoTests
    {
        private static MethodInfo Metodo(string herramienta) =>
            typeof(HerramientasSsh).GetMethods().Single(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == herramienta);

        private static string Descripcion(string herramienta) => Metodo(herramienta).GetCustomAttribute<DescriptionAttribute>()!.Description;

        private static string Parametro(string herramienta, string parametro) =>
            Metodo(herramienta).GetParameters().Single(p => p.Name == parametro).GetCustomAttribute<DescriptionAttribute>()!.Description;

        private static string Constante(string nombre) =>
            (string)typeof(HerramientasSsh).GetField(nombre, BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

        private static IEnumerable<string> Todas()
        {
            foreach (MethodInfo metodo in typeof(HerramientasSsh).GetMethods())
                if (metodo.GetCustomAttribute<McpServerToolAttribute>() is { Name: { } nombre })
                    yield return nombre;
        }

        // Con el grep de busybox sobre musl, los patrones que no son literales pueden no casar con las líneas que no son UTF-8
        // válido y no hay aviso; la descripción lo dice tras la vía de busybox.
        [Fact]
        public void Search_BusyboxMuslNoCasaLineasNoUtf8() =>
            _ = Descripcion("ssh_search").Should().Contain("(ahí los binarios se omiten solo por extensión y los demás se buscan como texto). Con el grep de busybox sobre musl (Alpine), un patrón con '.', clases ([…]), escapes (\\w) o un carácter no ASCII con cuantificador puede no casar con las líneas que no son UTF-8 válido, y no se avisa. ");

        // El límite de ssh_replace_file_content es fijo; la descripción da la cifra que calcula el código y qué hacer
        // con un archivo mayor.
        [Fact]
        public void Replace_LimiteFijoConLaCifraDelCodigoYQueHacerConArchivosMayores()
        {
            // Arrange
            long limite = HerramientasSsh.CalcularMaxBytesArchivoEditable(new OpcionesNativeSsh().MaxBytesSalidaPorPeticion);

            // Act
            string descripcion = Descripcion("ssh_replace_file_content");

            // Assert
            _ = descripcion.Should().Contain($"de hasta {limite.ToString(CultureInfo.InvariantCulture)} bytes").And.Contain("límite fijo")
                .And.Contain("ssh_guide(edicion-grande)").And.NotContain("rsync").And.NotContain("configuración por defecto");
            _ = HerramientasSsh.Guia("edicion-grande").Should().Contain("no es configurable").And.Contain("append=true").And.NotContain("rsync");
        }

        // Lo de 'ediciones' que el cliente malinterpretaba (rango por edición, referido al original) va al principio.
        [Fact]
        public void Replace_EdicionesSinRangoYSobreElResultadoDeLaAnteriorAlPrincipio()
        {
            // Act
            string descripcion = Descripcion("ssh_replace_file_content");
            string ediciones = Parametro("ssh_replace_file_content", "ediciones");

            // Assert
            _ = descripcion.IndexOf("sin rango de líneas", StringComparison.Ordinal).Should().BeInRange(0, 800);
            _ = descripcion.Should().Contain("cada una sobre el resultado de las anteriores");
            _ = HerramientasSsh.Guia("escritura").Should().Contain("tal como lo dejaron las anteriores (no en el original)");
            _ = ediciones.Should().StartWith("Varias ediciones del mismo archivo en una llamada, SIN rango de líneas: se aplican en orden, cada una buscada en todo el archivo tal como lo dejaron las anteriores");
        }

        [Fact]
        public void ReadFile_MaximoFijoSinPorDefecto() =>
            _ = Descripcion("ssh_read_file").Should().Contain($"({new OpcionesNativeSsh().MaxBytesSalidaPorPeticion / (1024 * 1024)} MiB, fijo)").And.NotContain("por defecto)");

        // El shell sin perfil no evita ~/.bashrc en la familia Red Hat (ni en Debian lo de antes de su comprobación de shell
        // interactivo): sshd lo pasa al shell del usuario con '-c' y bash lo lee también ahí. La descripción no promete de más.
        [Fact]
        public void ResetShell_SinPerfil_DiceQueBashrcSeLeeIgualEnLaFamiliaRedHat()
        {
            // Act
            string descripcion = Parametro("ssh_reset_shell", "sinPerfil");

            // Assert
            _ = descripcion.Should().Contain("bash lee ~/.bashrc también ahí").And.Contain("familia Red Hat").And.Contain("en Debian, lo que esté antes de esa comprobación");
        }

        // Las cinco lecturas van por un canal aparte del shell de ssh_exec, pero no prometen funcionar siempre que ese login falle:
        // un ~/.bashrc que termina también los comandos sin terminal las para (con un error que lo dice).
        [Theory]
        [InlineData("ssh_read_file")]
        [InlineData("ssh_search")]
        [InlineData("ssh_find")]
        [InlineData("ssh_list_dir")]
        [InlineData("ssh_stat")]
        public void Lecturas_NoPrometenFuncionarConUnBashrcQueTerminaLosComandosSinTerminal(string herramienta)
        {
            // Act
            string descripcion = Descripcion(herramienta);

            // Assert
            _ = descripcion.Should().StartWith("Va por un canal exec propio, no por el shell de ssh_exec").And.Contain("salvo que ~/.bashrc, que bash ejecuta también en los comandos sin terminal, los termine").And.Contain("se agota su plazo").And.Contain("escriba en su salida mientras corren o después de ellos");
        }

        // ssh_reset_shell con sinPerfil no promete un shell sin nada de ~/.bashrc, y su parámetro dice qué hacer si lo que lo
        // bloquea está en la parte que bash lee igual: el shell normal (con terminal) puede servir para repararlo.
        [Fact]
        public void ResetShell_SinPerfil_NoPrometeDeMasYDiceComoRepararlo()
        {
            // Act
            string descripcion = Descripcion("ssh_reset_shell");
            string parametro = Parametro("ssh_reset_shell", "sinPerfil");

            // Assert
            _ = descripcion.Should().Contain("ver sinPerfil").And.NotContain("lo abre SIN ~/.profile ni ~/.bashrc:");
            _ = parametro.Should().Contain("ssh_reset_shell sin sinPerfil").And.Contain("otra vía");
            _ = SesionShell.AvisoShellSinPerfil.Should().NotContain("no se han leído ~/.profile ni ~/.bashrc").And.Contain("~/.bashrc").And.StartWith("Shell SIN PERFIL");
        }

        // Medido en CentOS Stream 10, UBI 9 y Debian 12: lo que exporta la parte de
        // ~/.bashrc que bash ejecuta sin terminal (variables, funciones, PATH) llega al shell sin perfil; los alias no. Ni el
        // aviso, ni el parámetro, ni las dos respuestas de ssh_reset_shell, ni el error de apertura pueden prometer el PATH
        // por defecto ni un entorno sin las variables ni funciones del perfil.
        [Fact]
        public async Task ResetShell_SinPerfil_DiceQueLoExportadoPorBashrcLlega()
        {
            // Arrange
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("ok\n", 0));
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            MethodInfo describirConsecuencias = typeof(SesionShell).GetMethod("DescribirConsecuenciasInicializacion", BindingFlags.NonPublic | BindingFlags.Static)!;

            // Act
            string descripcion = Descripcion("ssh_reset_shell");
            string parametro = Parametro("ssh_reset_shell", "sinPerfil");
            ResultadoAccion sinSesion = herramientas.ReiniciarShell("servidor", sinPerfil: true);
            ResultadoAccion conSesion = herramientas.ReiniciarShell("servidor", sinPerfil: true);
            string consecuenciasLogin = (string)describirConsecuencias.Invoke(null, [false])!;
            string consecuenciasSinPerfil = (string)describirConsecuencias.Invoke(null, [true])!;

            // Assert
            foreach (string texto in (string[])[parametro, SesionShell.AvisoShellSinPerfil, sinSesion.Mensaje, conSesion.Mensaje, consecuenciasLogin])
                _ = texto.Should().NotContain("PATH por defecto").And.NotContain("sin las variables, alias ni funciones").And.Contain("exporte");
            _ = descripcion.Should().NotContain("PATH por defecto").And.NotContain("sin las variables, alias ni funciones").And.Contain("salvo lo que bash lee de ~/.bashrc en los comandos sin terminal");
            _ = consecuenciasSinPerfil.Should().NotContain("PATH por defecto").And.NotContain("sin las variables, alias ni funciones").And.Contain("bash lee ~/.bashrc también ahí");
        }

        // ssh_exec: una cola por destino, lo que pasa al no terminar, servicios en segundo plano, todos los estados y todos los
        // campos del bloque de control, y los topes de la salida.
        [Fact]
        public void Exec_ColaEstadosCamposYTopes()
        {
            // Arrange
            OpcionesNativeSsh opciones = new();
            string[] campos = [.. typeof(ControlComando).GetConstructors().Single().GetParameters().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name!))];

            // Act
            string descripcion = Descripcion("ssh_exec");

            // Assert
            _ = descripcion.Should().Contain("UNO por destino").And.Contain("cola FIFO").And.Contain("estado 'Ejecutando'").And.Contain("2>&1 < /dev/null &")
                .And.Contain("un 'cd' dentro del comando solo vale para ese comando").And.Contain("o no sabes cuánto ocupará");
            foreach (string estado in Enum.GetNames<EstadoPeticionEnum>())
                _ = descripcion.Should().Contain(estado);
            foreach (string campo in campos)
                _ = descripcion.Should().Contain(campo);
            _ = descripcion.Should().Contain($"como mucho {opciones.MaxBytesPorRespuesta / 1024} KiB de salida").And.Contain($"como mucho {opciones.MaxBytesSalidaPorPeticion / (1024 * 1024)} MiB de salida");
        }

        // Una sola regla para find, la misma en ssh_exec, ssh_find y las instrucciones, y la que sigue el aviso de antipatrón:
        // por ssh_exec solo lo que ssh_find no hace (cada opción que nombra la regla no avisa); por nombre, tipo o tamaño, ssh_find.
        [GeneratedRegex(@"-[a-z]+")]
        private static partial Regex OpcionFind();

        private const string ReglaFind = "find por ssh_exec solo para lo que ssh_find no hace: sin distinguir mayúsculas (-iname), por ruta (-path), fecha (-mtime, -newer), dueño (-user), permisos (-perm) o actuando sobre lo encontrado (-exec, -delete)";

        [Fact]
        public void Find_UnaSolaReglaEnDescripcionesInstruccionesYAviso()
        {
            // Arrange
            string[] opciones = [.. OpcionFind().Matches(ReglaFind).Select(m => m.Value)];

            // Assert
            _ = Descripcion("ssh_exec").Should().Contain(ReglaFind).And.Contain("NO USAR para buscar patrones o cadenas en archivos (usa ssh_search), para localizar archivos por nombre, patrón o tamaño (usa ssh_find;");
            _ = Descripcion("ssh_find").Should().Contain(ReglaFind).And.Contain("distingue mayúsculas");
            // Las instructions la dan acortada: las mismas opciones.
            _ = InstruccionesServidor.Texto.Should().Contain("ssh_find (nunca find para eso; find por ssh_exec solo para -iname, -path, -mtime, -newer, -user, -perm, -exec o -delete)");
            _ = opciones.Should().HaveCount(8);
            foreach (string opcion in opciones)
                _ = HerramientasSsh.DetectarAvisoAntipatron($"find /srv -name a {opcion} b").Should().BeNull(opcion);
            foreach (string comando in (string[])["find /srv -name '*.log'", "find . -type f -size +10M", "find /srv -maxdepth 2 -type d -name x"])
                _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().Contain("'ssh_find'", comando);
        }

        // ssh_exec admite la excepción de los archivos con secretos que dan las instrucciones, ssh_read_file y ssh_search, con un
        // ejemplo que no dispara ningún aviso.
        [Fact]
        public void Exec_ExcepcionDeLosArchivosConSecretos()
        {
            // Assert
            _ = Descripcion("ssh_exec").Should().Contain("para leer archivos (usa ssh_read_file; salvo un archivo con secretos, como un .env, del que solo necesitas nombres o recuentos: sácalos con ssh_exec filtrando en el servidor, p. ej. 'cut -d= -f1 .env')");
            _ = HerramientasSsh.DetectarAvisoAntipatron("cut -d= -f1 .env").Should().BeNull();
        }

        // Un comando que aún espera su turno en la cola del shell responde con estado 'Encolado', no 'Ejecutando'.
        [Fact]
        public void Exec_SinTerminarEsEjecutandoOEncolado()
        {
            // Assert
            _ = Descripcion("ssh_exec").Should().Contain("Si no termina en esperarSegundos, la respuesta llega con estado 'Ejecutando' (o 'Encolado' si aún espera su turno en la cola del shell)");
            _ = Parametro("ssh_exec", "esperarSegundos").Should().Contain("responde con estado 'Ejecutando' (o 'Encolado' si aún espera su turno en la cola del shell)");
            _ = Descripcion("ssh_output").Should().Contain("Si sigue en ejecución o aún espera su turno en la cola del shell (estado 'Ejecutando' o 'Encolado'), espera hasta 'esperarSegundos' a que termine");
        }

        // ssh_stat no se pide antes de cada lectura: ssh_read_file ya acota.
        [Fact]
        public void Stat_NoSeRecomiendaAntesDeLeer() =>
            _ = Descripcion("ssh_stat").Should().NotContain("antes de leer archivos potencialmente masivos").And.Contain("no hace falta antes de ssh_read_file");

        // Las exclusiones que dicen ssh_search, ssh_find y ssh_list_dir son las del código.
        [Theory]
        [InlineData("ssh_search")]
        [InlineData("ssh_find")]
        [InlineData("ssh_list_dir")]
        public void Exclusiones_LasDelCodigo(string herramienta)
        {
            // Act
            string descripcion = Descripcion(herramienta);

            // Assert
            foreach (string directorio in Constante("ExclusionDirectorios").Split(','))
                _ = descripcion.Should().Contain(directorio);
            if (herramienta == "ssh_search")
                foreach (string archivo in Constante("ExclusionArchivos").Split(','))
                    _ = descripcion.Should().Contain(archivo.Trim('\''));
        }

        // El límite del cliente que tarda en mandar el mensaje siguiente: lo que empieza a llegar cuando ssh_set_cwd ya terminó
        // cuenta como posterior, aunque sea del mismo turno (HerramientasSshTests.CLIENTELENTO.cs). Y la salvedad del corte: tras
        // un ssh_disconnect de su mismo texto entre los dos, lo de detrás va a la conexión nueva, en $HOME (CorteDeDesconexionTests,
        // SetCwdRegistradoSinFijar_…), en la descripción y en la skill.
        [Fact]
        public void SetCwd_LoQueElClienteMandaCuandoYaTermino_CuentaComoPosterior()
        {
            _ = Descripcion("ssh_set_cwd").Should().Contain("y si no se fija, falla sin enviar nada, salvo si entre los dos cortó un ssh_disconnect con el mismo texto de destino: entonces va a la conexión nueva, en $HOME)").And.Contain("lo que el cliente manda cuando ssh_set_cwd ya terminó cuenta como posterior aunque sea del mismo turno, y usa el directorio que haya");
            _ = File.ReadAllText(ReferenciaSkill("composicion-y-paralelismo.md")).Should().Contain("lo que lo esperaba falla sin enviar nada y lo dice: no corre en el directorio anterior (salvo si entre los dos cortó un `ssh_disconnect` con el mismo texto de `destino`: va a la conexión nueva, en `$HOME`).");
        }

        [Fact]
        public void SetCwd_UnCdOUnExportAManoNoMuevenLasDemas() =>
            _ = Descripcion("ssh_set_cwd").Should().Contain("Un 'cd' dentro de ssh_exec solo dura ese comando").And.Contain("cámbialo SIEMPRE con ssh_set_cwd");

        [Fact]
        public void Cancel_EsLaUnicaFormaDeInterrumpir() =>
            _ = Descripcion("ssh_cancel").Should().Contain("NUNCA envíes Ctrl+C con ssh_input");

        // El ejemplo de un programa que atrapa Ctrl+C y termina normal (el shell sigue con la lista) es sudo, no read: read es una
        // orden interna, el Ctrl+C lo recibe el propio shell y abandona la línea entera (medido en bash 5.3). La frase dice
        // también los otros casos en que el programa termina normal (le llega mientras el shell lo arranca o cuando ya había
        // acabado, medido con bash 5.3.20).
        [Fact]
        public void CtrlC_ElEjemploDeQuienLoAtrapaEsSudo()
        {
            foreach (string texto in (string[])[Parametro("ssh_exec", "timeoutSegundos"), Descripcion("ssh_cancel")])
                _ = texto.Should().Contain("si termina normal (lo atrapa, como sudo, o le llega mientras el shell lo arranca o cuando ya había acabado), el shell sigue con el resto de la lista de órdenes").And.NotContain("read)").And.NotContain("read,");
        }

        // El Ctrl+C no lo recibe solo el programa en primer plano: también lo que se dejó en segundo plano en ese shell, salvo lo lanzado con
        // setsid. Lo dicen los dos que lo envían, y la receta de ssh_exec, la de la skill y la de la documentación son la que no lo recibe. Que
        // lo que dicen es verdad lo exige ServidorEnSegundoPlanoTests, que lee la receta de la descripción.
        [Fact]
        public void CtrlC_DiceQueLlegaALoDeSegundoPlano_YLaRecetaDeUnServidorEsConSetsid()
        {
            foreach (string texto in (string[])[Parametro("ssh_exec", "timeoutSegundos"), Descripcion("ssh_cancel")])
                _ = texto.Should().Contain("Ctrl+C lo recibe el programa en primer plano (y lo lanzado en segundo plano sin setsid, que puede pararse)");
            _ = Descripcion("ssh_exec").Should().Contain("('setsid cmd > archivo.log 2>&1 < /dev/null &'; guarda $! para pararlo después: con 'set -m' no es su pid), NUNCA solo con '&' o 'nohup'");
            _ = File.ReadAllText(ReferenciaSkill("composicion-y-paralelismo.md")).Should().Contain("`setsid ./servidor > servidor.log 2>&1 < /dev/null & echo $! > servidor.pid`").And.NotContain("nohup ./");
        }

        // La nota del usuario, con sus asteriscos, en la descripción de ssh_cancel y en la skill: para pararlo todo,
        // ssh_reset_shell, que cierra el shell al momento sin Ctrl+C (ResetCierraAlMomentoTests), no ssh_cancel, tras cuyo Ctrl+C
        // bash puede seguir con el resto de la lista.
        [Fact]
        public void Cancel_LaNotaDePararloTodoEsSshResetShell()
        {
            _ = Descripcion("ssh_cancel").Should().Contain("**Para pararlo todo (el comando, el resto de su línea y lo que espera en la cola), usa ssh_reset_shell con vaciarCola=true, no ssh_cancel**, que solo corta lo que está en ejecución. Por seguridad, lanza los comandos largos de uno en uno, en llamadas separadas: el shell es persistente y las variables siguen de una a otra.");
            _ = File.ReadAllText(ReferenciaSkill("entrada-sudo-y-cancelacion.md")).Should().Contain("**Para pararlo todo (el comando, el resto de su línea y lo que espera en la cola), usa `ssh_reset_shell` con `vaciarCola=true`, no `ssh_cancel`**, que solo corta lo que está en ejecución. Por seguridad, lanza los comandos largos de uno en uno, en llamadas separadas: el shell es persistente y las variables siguen de una a otra.");
        }

        // ssh_reset_shell hace lo que hace cerrar el terminal: su aviso dice solo eso, sin prometer qué hace bash después, y
        // su descripción dice la excepción medida, que es de bash (ResetCierraAlMomentoTests, EntradaRecomprobadaTests).
        [Fact]
        public void Reset_ElAvisoDiceSoloLoQueHizoNativeSsh_YLaDescripcionLaExcepcionDeBash()
        {
            _ = SesionShell.AvisoNoEnviadaPorCierre.Should().Be("La sesión se cerró antes de enviar el comando, que no llegó al servidor; se puede repetir, pero la sesión nueva empezará en $HOME (el directorio fijado con ssh_set_cwd se olvidó con la anterior): si dependía de él (una ruta relativa o un comando), fíjalo antes con ssh_set_cwd o usa rutas absolutas.");
            _ = SesionShell.AvisoNoEnviadaPorReset.Should().Be("Cancelado sin enviarse: ssh_reset_shell cerró el shell antes de enviarle este comando, que no llegó al servidor; se puede repetir.");
            _ = SesionShell.AvisoCerradoPorReset.Should().Be("Cancelado: ssh_reset_shell cerró el shell de este comando, sin Ctrl+C, como al cerrar el terminal.");
            _ = Descripcion("ssh_reset_shell").Should().Contain("solo sigue lo lanzado con setsid (con nohup depende del programa: node muere). Excepción, de bash: parte de lo que va detrás de una orden que espera algo del terminal (un read, o un programa que lo lee) aún puede ejecutarse.");
        }

        private static string ReferenciaSkill(string nombre)
        {
            for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                string candidato = Path.Combine(dir.FullName, "skill", "native-ssh", "references", nombre);
                if (File.Exists(candidato))
                    return candidato;
            }

            throw new InvalidOperationException($"No se encontró skill/native-ssh/references/{nombre}.");
        }

        // ssh_cancel no borra el temporal de la bandeja que tiene abierto otra bajada (al mismo nombreLocal, de este proceso o de
        // otro): la descripción no lo promete y remite al error.
        [Fact]
        public void Download_SshCancelNoPrometeBorrarElTemporalDeOtraBajada() =>
            _ = Descripcion("ssh_download_file").Should().Contain("ssh_cancel la corta y borra lo bajado (no un temporal que tenga abierto otra bajada: el error dice qué queda).");

        // El recuento de lo descartado se promete exacto salvo donde nadie puede contarlo: el shell cerrado, el Ctrl+C de una
        // interrupción y un programa que vacía él mismo la entrada del terminal (sudo, al dejar de leer la contraseña: la
        // línea de más no llega ni al comando ni a la cola que cuenta lo descartado).
        [Fact]
        public void Input_ElRecuentoDeLoDescartadoNombraLoQueNoSeCuenta() =>
            _ = Descripcion("ssh_input").Should().Contain("dice exactamente cuántas líneas se descartaron, salvo si el shell se cierra, el comando se interrumpe (ssh_cancel o el plazo: el Ctrl+C vacía lo pendiente sin contarlo) o el propio programa vacía la entrada del terminal (sudo lo hace al leer la contraseña).");

        // Prohibiciones imperativas en las herramientas de archivo (decisión del usuario: no se suavizan).
        [Theory]
        [InlineData("ssh_read_file")]
        [InlineData("ssh_search")]
        [InlineData("ssh_find")]
        [InlineData("ssh_list_dir")]
        [InlineData("ssh_set_cwd")]
        [InlineData("ssh_write_file")]
        [InlineData("ssh_replace_file_content")]
        public void HerramientasDeArchivo_SonCanonicasYObligatorias(string herramienta) =>
            _ = Descripcion(herramienta).Should().Contain("Herramienta canónica y obligatoria");

        // 6a: __NS_CWD es un nombre interno; las descripciones (de la herramienta y de cada parámetro) hablan del directorio
        // de trabajo fijado con ssh_set_cwd.
        [Fact]
        public void Ninguna_NombraLaVariableInterna()
        {
            // Assert
            foreach (string herramienta in Todas())
            {
                _ = Descripcion(herramienta).Should().NotContain("__NS_CWD", herramienta);
                foreach (ParameterInfo parametro in Metodo(herramienta).GetParameters())
                    if (parametro.GetCustomAttribute<DescriptionAttribute>() is { } descripcion)
                        _ = descripcion.Description.Should().NotContain("__NS_CWD", $"{herramienta}.{parametro.Name}");
            }

            foreach (string herramienta in (string[])["ssh_read_file", "ssh_write_file", "ssh_replace_file_content", "ssh_search", "ssh_list_dir", "ssh_find", "ssh_upload_file", "ssh_download_file"])
                _ = Parametro(herramienta, "ruta").Should().Contain("directorio de trabajo fijado con ssh_set_cwd, por defecto el directorio de la cuenta en passwd ($HOME)", herramienta).And.NotContain("al el ");
        }

        // Las descripciones son autocontenidas: no remiten a documentos de fuera.
        [Fact]
        public void Ninguna_RemiteADocumentos()
        {
            // Assert
            foreach (string herramienta in Todas())
                _ = Descripcion(herramienta).Should().NotContain("README").And.NotContain(".md");
        }

        // La explicación de '~' de cada 'ruta' sale de DescripcionTilde, no de un texto copiado a mano.
        [Theory]
        [InlineData("ssh_read_file")]
        [InlineData("ssh_search")]
        [InlineData("ssh_write_file")]
        [InlineData("ssh_replace_file_content")]
        [InlineData("ssh_find")]
        [InlineData("ssh_list_dir")]
        [InlineData("ssh_set_cwd")]
        [InlineData("ssh_stat")]
        [InlineData("ssh_upload_file")]
        [InlineData("ssh_download_file")]
        public void Ruta_ExplicaLaTildeConLaConstante(string herramienta) =>
            _ = Parametro(herramienta, "ruta").Should().Contain(Constante("DescripcionTilde"));
    }
}

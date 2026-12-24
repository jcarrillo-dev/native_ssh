using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Guide;
using NativeSsh.Seguridad;

namespace NativeSsh.Test.Herramientas.Guide
{
    // ssh_guide: los temas son los archivos de skill/native-ssh/temas (una sola fuente con la skill), cada tema que citan las
    // instructions y las descripciones existe, y lo que salió de ellas por el corte de Claude Code está en su tema.
    public sealed partial class GuiaTemasTests
    {
        [GeneratedRegex(@"ssh_guide\(([^)]*)\)")]
        private static partial Regex Cita();

        // «tema `x`», la forma con que la skill y los temas remiten a otro tema (en minúscula o al principio de frase).
        [GeneratedRegex(@"[Tt]ema `([^`]*)`")]
        private static partial Regex CitaTema();

        // Marcadores que explican la forma de citar y no nombran un tema: ssh_guide(tema), ssh_guide(tema=null) y el «Tema `x`»
        // de SKILL.md que explica qué es «tema `x`».
        private static readonly string[] Marcadores = ["tema", "tema=null", "x"];

        private static string[] Nombres() => [.. TemasGuia.Todos.Select(t => t.Nombre)];

        private static string Tema(string nombre) => HerramientasSsh.Guia(nombre);

        // Todos los textos que el cliente recibe en initialize y tools/list: instructions y descripciones de herramientas y
        // parámetros.
        private static IEnumerable<(string Origen, string Texto)> TextosDelCliente()
        {
            yield return ("instructions", InstruccionesServidor.Texto);
            foreach (MethodInfo metodo in typeof(HerramientasSsh).GetMethods())
                if (metodo.GetCustomAttribute<McpServerToolAttribute>() is { Name: { } nombre })
                {
                    yield return (nombre, metodo.GetCustomAttribute<DescriptionAttribute>()!.Description);
                    foreach (ParameterInfo parametro in metodo.GetParameters())
                        if (parametro.GetCustomAttribute<DescriptionAttribute>() is { } descripcion)
                            yield return ($"{nombre}.{parametro.Name}", descripcion.Description);
                }
        }

        private static string DirectorioTemas()
        {
            for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                string candidato = Path.Combine(dir.FullName, "skill", "native-ssh", "temas");
                if (Directory.Exists(candidato))
                    return candidato;
            }

            throw new InvalidOperationException("No se encontró skill/native-ssh/temas.");
        }

        [Fact]
        public void CadaTemaCitado_Existe()
        {
            // Arrange
            List<string> citas = [];

            // Act
            foreach ((string origen, string texto) in TextosDelCliente())
                foreach (Match cita in Cita().Matches(texto))
                    if (cita.Groups[1].Value is not ("tema" or "tema=null"))
                        citas.Add($"{origen}: {cita.Groups[1].Value}");

            // Assert
            _ = citas.Should().NotBeEmpty();
            foreach (string cita in citas)
                _ = Nombres().Should().Contain(cita[(cita.IndexOf(": ", StringComparison.Ordinal) + 2)..], cita);
        }

        // Lo mismo en la skill: SKILL.md, sus referencias, sus datos, sus ejemplos y los propios temas. Cada ssh_guide(x) y cada
        // «tema `x`» nombra un tema que existe (antes, una cita rota en la skill o dentro de un tema pasaba).
        [Fact]
        public void CadaTemaCitadoEnLaSkill_Existe()
        {
            // Arrange
            string skill = Path.GetDirectoryName(DirectorioTemas())!;
            List<string> citas = [];

            // Act
            foreach (string archivo in Directory.GetFiles(skill, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                string texto = File.ReadAllText(archivo);
                foreach (Regex regex in (Regex[])[Cita(), CitaTema()])
                    foreach (Match cita in regex.Matches(texto))
                        if (!Marcadores.Contains(cita.Groups[1].Value))
                            citas.Add($"{Path.GetRelativePath(skill, archivo)}: {cita.Groups[1].Value}");
            }

            // Assert
            _ = citas.Should().NotBeEmpty();
            foreach (string cita in citas)
                _ = Nombres().Should().Contain(cita[(cita.IndexOf(": ", StringComparison.Ordinal) + 2)..], cita);
        }

        // La lista «Temas: …» de las instructions es exactamente la de ssh_guide.
        [Fact]
        public void LaListaDeLasInstrucciones_SonLosTemas()
        {
            // Arrange
            string linea = InstruccionesServidor.Texto.Split('\n').Single(l => l.Contains(" Temas: ", StringComparison.Ordinal));
            int inicio = linea.IndexOf(" Temas: ", StringComparison.Ordinal) + " Temas: ".Length;

            // Act
            string[] listados = [.. linea[inicio..linea.IndexOf('.', inicio)].Split(", ")];

            // Assert
            _ = listados.Should().OnlyHaveUniqueItems().And.BeEquivalentTo(Nombres());
        }

        // La cabecera de SKILL.md es YAML, y cada cliente la lee con su lector. En un valor sin comillas, «: » es un error (uno estricto
        // descarta la skill entera y GitHub pinta un aviso encima) y « #» corta ahí la descripción sin avisar. Se admite a propósito solo la
        // forma más sencilla, que todos leen igual: nombre y descripción, cada uno en su línea y sin comillas, con los límites de la especificación.
        [Fact]
        public void LaCabeceraDeLaSkill_EsYamlSencillo()
        {
            // Arrange
            string skill = Path.GetDirectoryName(DirectorioTemas())!, archivo = Path.Combine(skill, "SKILL.md");
            string[] lineas = File.ReadAllLines(archivo);

            // Act
            string[] cabecera = [.. lineas.Skip(1).TakeWhile(l => l != "---")];

            // Assert
            _ = File.ReadAllBytes(archivo)[0].Should().Be((byte)'-', "un BOM delante esconde la cabecera a algunos clientes");
            _ = lineas[0].Should().Be("---");
            _ = cabecera.Should().HaveCount(2);
            _ = cabecera[0].Should().Be($"name: {Path.GetFileName(skill)}");
            _ = cabecera[1].Should().StartWith("description: ");
            string descripcion = cabecera[1]["description: ".Length..];
            _ = descripcion.Should().MatchRegex(@"^\p{L}").And.NotMatchRegex(@":(\s|$)|\s#|---|[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]");
            _ = descripcion.Length.Should().BeLessThanOrEqualTo(1024);
        }

        // Una sola fuente: cada tema es su archivo de la skill, tal cual (con los saltos en LF), y no hay más.
        [Fact]
        public void LosTemas_SonLosArchivosDeLaSkill()
        {
            // Arrange
            string directorio = DirectorioTemas();
            string[] archivos = [.. Directory.GetFiles(directorio, "*.md").Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal)!];

            // Assert
            _ = Nombres().Should().Equal(archivos);
            foreach (TemaGuia tema in TemasGuia.Todos)
            {
                _ = tema.Texto.Should().Be(File.ReadAllText(Path.Combine(directorio, tema.Nombre + ".md")).Replace("\r\n", "\n", StringComparison.Ordinal), tema.Nombre);
                _ = tema.Texto.Should().StartWith($"# {tema.Resumen}\n");
            }
        }

        [Fact]
        public void SinTemaOConNull_DaLaListaConUnaLineaPorTema()
        {
            // Act
            string lista = HerramientasSsh.Guia();
            string conNull = HerramientasSsh.Guia(null);

            // Assert
            _ = conNull.Should().Be(lista);
            string[] lineas = lista.TrimEnd('\n').Split('\n');
            _ = lineas.Should().HaveCount(Nombres().Length + 1);
            foreach (TemaGuia tema in TemasGuia.Todos)
                _ = lineas.Should().Contain($"- {tema.Nombre}: {tema.Resumen}");
        }

        [Theory]
        [InlineData("noexiste")]
        [InlineData("")]
        [InlineData("Escritura")]
        [InlineData(" escritura")]
        public void TemaDesconocido_ErrorConLaLista(string tema)
        {
            // Act
            Action llamada = () => HerramientasSsh.Guia(tema);

            // Assert
            _ = llamada.Should().Throw<NativeSshException>().Which.Message.Should().Contain(TemasGuia.Lista).And.Contain("No hay ningún tema con ese nombre");
        }

        // ssh_guide no conecta a nada: sin parámetro destino, y tema opcional.
        [Fact]
        public void Herramienta_SinDestinoYConTemaOpcional()
        {
            // Arrange
            MethodInfo metodo = typeof(HerramientasSsh).GetMethods().Single(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == "ssh_guide");

            // Assert
            _ = metodo.GetParameters().Select(p => p.Name).Should().Equal("tema");
            _ = metodo.GetParameters()[0].HasDefaultValue.Should().BeTrue();
            _ = metodo.GetCustomAttribute<McpServerToolAttribute>()!.ReadOnly.Should().BeTrue();
            _ = metodo.GetCustomAttribute<DescriptionAttribute>()!.Description.Length.Should().BeLessThan(600, "descripción corta");
        }

        // Lo que salió de las instructions y de las dos descripciones largas (tabla «qué sale» de la propuesta) está en su tema.
        [Theory]
        [InlineData("escritura", "MaxSessions 1")]
        [InlineData("escritura", "Base64")]
        [InlineData("escritura", "cp de GNU coreutils")]
        [InlineData("escritura", "getfattr")]
        [InlineData("escritura", "getfacl")]
        [InlineData("escritura", "setfattr o setcap")]
        [InlineData("escritura", "Conserva inodo, enlaces duros")]
        [InlineData("escritura", "La copia solo se borra cuando el archivo ha quedado escrito por completo o restaurado")]
        [InlineData("escritura", "con flock, python3 o perl del servidor; sin ellos, con un flock sin -E como el de busybox")]
        [InlineData("escritura", "permiso de escritura pero no de lectura")]
        [InlineData("escritura", "sin /proc en el servidor")]
        [InlineData("escritura", "SIGKILL")]
        [InlineData("escritura", "`ssh_output` no da la salida de una petición interna")]
        [InlineData("escritura", "FF, NEL, LS, PS y un `\\r` suelto")]
        [InlineData("escritura", "cambiar todos los `\\n` de un archivo se lleva también el del final")]
        [InlineData("escritura", "tal como lo dejaron las anteriores (no en el original)")]
        [InlineData("edicion-grande", "1. Si el cambio es localizado")]
        [InlineData("edicion-grande", "NO es atómico: un fallo a mitad deja el archivo a medias")]
        [InlineData("edicion-grande", "Archivo que mezcla saltos CRLF y LF")]
        [InlineData("edicion-grande", "repite la llamada con `saltos='crlf'` o `saltos='lf'`, que convierte todo el archivo a ese salto")]
        [InlineData("edicion-grande", "NUNCA con `echo >`, `tee` ni heredocs")]
        [InlineData("edicion-grande", "Con `saltos='lf'`, si alguna línea termina en un `\\r` de contenido justo antes de su CRLF (`\\r\\r\\n`), da error sin escribir")]
        [InlineData("escritura", "Si el archivo mezcla los dos, sin `saltos` se edita cuando ningún texto lleva salto de línea (cambios dentro de las líneas: se conserva el salto de cada una) y, si alguno lo lleva, da error sin escribir; con `saltos` (`crlf` o `lf`) se convierte entero a ese salto en la misma escritura (tema `edicion-grande`)")]
        [InlineData("salidas-grandes", "guardarSalida=true")]
        [InlineData("salidas-grandes", "guardarLocal=true")]
        [InlineData("esperas", "NUNCA un sleep fijo seguido de una comprobación (tampoco una pausa corta)")]
        [InlineData("esperas", "wc -c < app.log")]
        [InlineData("esperas", "ssh_output")]
        [InlineData("secretos", "NUNCA con ssh_read_file ni con ssh_search sin contar=true, que devolverían los valores")]
        [InlineData("secretos", "secreto=true")]
        [InlineData("secretos", "Copian el contenido tal cual, sin tapar, y no lo devuelven: un secreto dentro del archivo llega intacto al destino (taparlo lo corrompería). No hace falta leerlo ni calcular su hash para comprobarlo")]
        [InlineData("logs", "/proc/meminfo")]
        [InlineData("logs", "no da el estado de la app ni sus reinicios")]
        [InlineData("transferencia", "ssh_upload_file")]
        [InlineData("transferencia", "- `ssh_cancel` la corta y **borra** lo transferido (cancelar es abandonar; en el servidor, no si la conexión ya cayó o va ya a un destino de solo lectura; en la bandeja, no un temporal que tenga abierto otra bajada: el error dice qué queda).")]
        [InlineData("solo-lectura", "podman, y un docker que sea podman o del que no se pueda comprobar que no lo es, se rechazan en solo lectura")]
        [InlineData("salidas-grandes", "(sin ellos, las últimas 100000 líneas, en systemd entradas del journal, y si había más lo dice)")]
        [InlineData("solo-lectura", "Si el rechazo dice que no se pudo comprobar si es de solo lectura, sigue lo que diga el mensaje: con demasiadas resoluciones a la vez, repite la misma llamada en unos segundos.")]
        [InlineData("solo-lectura", "ssh_exec, ssh_input, ssh_write_file, ssh_replace_file_content y ssh_upload_file se rechazan sin enviar nada")]
        [InlineData("claves-host", "la guarde él en el known_hosts que nombra el error (en uno de ellos si nombra varios;")]
        [InlineData("claves-host", "NUNCA añadas tú una clave de host, ni aunque el usuario diga que ya comprobó la huella: la guarda el usuario")]
        [InlineData("servidor-hostil", "unos 200 caracteres, en un bloque de código, sin abrir enlaces")]
        [InlineData("servidor-hostil", "usa `ssh_reset_shell` (el shell nuevo no lo hereda de un comando; si está en el perfil, `sinPerfil=true` no carga `~/.profile` ni `~/.bash_profile`).")]
        [InlineData("servidor-hostil", "Un comando que deja `shopt -s extdebug` con una trampa `DEBUG` puede saltarse las órdenes de native_ssh: lo tecleado con `ssh_input` a un comando que no lo lee podría ejecutarse como orden; con `set -T` y `trap` desactivado, además, la trampa corre después de que native_ssh comprobó el directorio y un `cd` en ella hace que `ssh_exec` se ejecute en otro.")]
        [InlineData("servidor-hostil", "propón seguir en solo lectura (ssh_set_readonly)")]
        [InlineData("servidor-hostil", "los logs de los servicios se siguen leyendo con ssh_logs, salvo podman o un docker que sea podman o del que no se pueda comprobar que no lo es;")]
        [InlineData("transferencia", "dos a la vez hacia el mismo archivo (la misma ruta remota en la misma sesión al subir, la misma ruta local al bajar) no se admiten")]
        [InlineData("transferencia", "Pasos: `ssh_reset_shell`; la transferencia; después, `ssh_exec`. Si hay comandos esperando en la cola del shell, el primero lo volvería a abrir: usa `vaciarCola=true`, que los quita sin ejecutarlos.")]
        [InlineData("transferencia", "Cada subida vuelve a abrir el shell al colocar el archivo: para la siguiente, otra vez `ssh_reset_shell`.")]
        [InlineData("transferencia", "**`ssh_reset_shell` cierra el shell: se pierde el estado actual del shell (sus variables, funciones y alias), lo que corre en él y las salidas de `guardarSalida`; la conexión y el directorio de `ssh_set_cwd` se conservan**")]
        [InlineData("solo-lectura", "con `ssh_logs` (no los de podman, ni los de un docker que sea podman o del que no se pueda comprobar que no lo es)")]
        [InlineData("logs", "Podman se rechaza en solo lectura (escribe en su almacén al consultarlo), y también un docker que sea podman o del que no se pueda comprobar que no lo es.")]
        public void LoQueSalio_EstaEnSuTema(string tema, string fragmento) =>
            _ = Tema(tema).Should().Contain(fragmento);

        // Comprobar un secreto que el modelo escribió: con cmp o, para su línea en un .env, con grep -qxFf -, sin leerlo; leerlo
        // no lo prueba (un carácter pegado, tras ssh_cancel, uno de menos de 4 bytes), y un archivo con otros secretos no se lee.
        // Ya no dice que basta leerlo ni que un carácter de más o de menos sale en claro. Y lo que el servidor devolvió antes de
        // enviarlo no está cubierto.
        [Fact]
        public void Secretos_ComprobarloEsCompararloSinLeerlo()
        {
            // Act
            string tema = Tema("secretos");

            // Assert
            using (new AssertionScope())
            {
                _ = tema.Should().Contain("compáralo en el servidor con la variable donde lo leyó `read`, sin leerlo: `printf '%s\\n' \"$PW\" | cmp -s - archivo && echo igual`")
                    .And.Contain("`printf 'CLAVE=%s\\n' \"$PW\" | grep -qxFf - .env && echo está` (la línea entera tal cual está en el archivo, con sus comillas o su `export` si los lleva)")
                    .And.Contain("Si el archivo tiene saltos de línea CRLF (de Windows), cada línea acaba en un `\\r` y esa orden no imprime «está» aunque esté: compara también la línea con él, `printf 'CLAVE=%s\\nCLAVE=%s\\r\\n' \"$PW\" \"$PW\" | grep -qxFf - .env && echo está`.")
                    .And.Contain("Es la única comprobación exacta. Leerlo no lo prueba")
                    .And.Contain("Un carácter pegado delante o detrás sale junto a la marca y se pasa por alto")
                    .And.Contain("al final de la salida de un comando y tras `ssh_cancel`, el principio de un secreto también sale como la marca")
                    .And.Contain("uno de menos de 4 bytes no se tapa al leerlo")
                    .And.Contain("Un archivo con otros secretos no se lee nunca.")
                    .And.Contain("Lo que el servidor devolvió antes de enviarlo no está cubierto: lo tapa donde lo encuentra tal cual, pero puede salir en claro, entero o en parte.");
                _ = tema.Should().NotContain("léelo").And.NotContain("un carácter de más o de menos sale en claro").And.NotContain("basta leerlo")
                    .And.NotContain("si lo encuentra entero");
            }
        }

        // Con 'saltos', ssh_replace_file_content edita los archivos que mezclan CRLF y LF: ni la skill ni el tema escritura
        // autorizan ya sed -i para ellos, ni nombran una regla de saltos mixtos en las instructions, que ya no la tienen. Las
        // excepciones de la skill son las del tema escritura, también la de un \r que quitar a propósito.
        [Fact]
        public void LaSkill_NoAutorizaSedIParaSaltosMixtos()
        {
            // Arrange
            string skill = File.ReadAllText(Path.Combine(Path.GetDirectoryName(DirectorioTemas())!, "SKILL.md"));

            // Assert
            _ = skill.Should().NotContain("o que mezcla saltos CRLF y LF").And.NotContain("saltos mixtos")
                .And.Contain("(salvo las vías del tema `edicion-grande`: un archivo mayor que el límite fijo de `ssh_replace_file_content`, binario o con otra codificación, o un `\\r` que quitar a propósito)")
                .And.Contain("el que sugiere `ssh_replace_file_content` para un archivo mayor que su límite fijo, binario o con otra codificación (que no edita), o para quitar un `\\r` a propósito (tema `edicion-grande`) y el que sugiere `ssh_list_dir`");
            _ = Tema("escritura").Should().NotContain("o que mezcla saltos CRLF y LF")
                .And.Contain("(únicas excepciones: las vías por `ssh_exec` del tema `edicion-grande`, para un archivo mayor que el límite, binario o con otra codificación, o un `\\r` que quitar a propósito)");
        }

        // Las mismas palabras que el rechazo de solo lectura: la propuesta al usuario y el alcance del permiso de ssh local.
        [Fact]
        public void SoloLecturaYSshLocal_ConElTextoDelRechazo()
        {
            // Arrange
            string variable = DestinosSoloLectura.VariableActivo;

            // Assert
            _ = Tema("solo-lectura").Should().Contain(DestinosSoloLectura.PropuestaAlUsuario).And.Contain(variable);
            _ = Tema("ssh-local").Should().Contain(DestinosSoloLectura.PermisoSshLocal);
        }

        // Los logs de un servicio van por ssh_logs (con guardarLocal para lo grande), nunca journalctl ni docker logs
        // por ssh_exec con guardarSalida, como mandan las instructions.
        [Theory]
        [InlineData("salidas-grandes")]
        [InlineData("esperas")]
        public void LosLogsDeUnServicio_VanPorSshLogs(string tema)
        {
            // Arrange
            string[] lineasConGuardarSalida = [.. Tema(tema).Split('\n').Where(l => l.Contains("guardarSalida", StringComparison.Ordinal))];

            // Assert
            _ = lineasConGuardarSalida.Should().NotContain(l => l.Contains("journalctl", StringComparison.Ordinal) || l.Contains("docker logs", StringComparison.Ordinal) || l.Contains("revisar un log", StringComparison.Ordinal));
            _ = Tema(tema).Should().Contain("ssh_logs");
        }
    }
}

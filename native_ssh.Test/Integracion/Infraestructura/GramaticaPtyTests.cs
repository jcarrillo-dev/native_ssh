using System.Buffers;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // La gramática de la cola (GramaticaPty) sobre lo que componen los constructores reales, sin red: las líneas de la cola v5
    // la cumplen (si no, el guardián estaría mal), y cada texto que una herramienta manda a evaluar en el shell de la sesión
    // tiene que cumplirla también. Las de apertura van aparte: corren en el bash recién abierto, antes de cualquier
    // comando del usuario (solo le llega lo que exporte el perfil).
    public sealed partial class GramaticaPtyTests
    {
        private static readonly RutasShell Rutas = new("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", BashProtocoloPruebaStty);
        private static readonly IdentidadShell Identidad = new(4242, 4241, IdentidadShell.NuevoTestigo());
        private const string BashProtocoloPruebaStty = "500:5:bf:8a3b:3:1c:7f:15:4:0:1:0:11:13:1a:0:12:f:17:16:0:0:0";

        private static List<GramaticaPty.Violacion> Comando(string comando, string? comandoCliente, string? esperado = "/srv/app", bool isHerramienta = false) =>
            Comando(comando, null, comandoCliente, esperado, isHerramienta);

        // Como al enviarlo SesionShell: el script de una herramienta va por el lanzador, con el entorno medido al abrir.
        private static List<GramaticaPty.Violacion> Comando(ScriptHerramienta herramienta, string? comandoCliente, string? esperado = "/srv/app") =>
            Comando(herramienta.Script, herramienta, comandoCliente, esperado, isHerramienta: true);

        private static List<GramaticaPty.Violacion> Comando(string comando, ScriptHerramienta? herramienta, string? comandoCliente, string? esperado, bool isHerramienta)
        {
            ArrayBufferWriter<byte> escritor = new();
            ConstructorComando.EscribirComando(comando, Guid.NewGuid(), Guid.NewGuid(), escritor, Identidad, Rutas, esperado, herramienta, new EntornoHerramienta("/usr/local/bin:/usr/bin:/bin", "/home/ana"), isHerramienta);
            return GramaticaPty.Comprobar(SesionShell.EscrituraEnum.Comando, escritor.WrittenSpan, comandoCliente);
        }

        private static T Privado<T>(string nombre, params object?[] argumentos) =>
            (T)typeof(HerramientasSsh).GetMethod(nombre, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, argumentos)!;

        [Fact]
        public void LineasDeLaCola_CumplenLaGramatica()
        {
            // Arrange
            ArrayBufferWriter<byte> recuperacion = new();
            ArrayBufferWriter<byte> red = new();
            Guid centinela = Guid.NewGuid();
            ConstructorComando.EscribirRecuperacion(Guid.NewGuid(), centinela, recuperacion, Identidad, Rutas);
            ConstructorComando.EscribirRed(Guid.NewGuid(), centinela, red, Identidad, Rutas, ConstructorComando.TextoRed(centinela, Guid.NewGuid(), Identidad, Rutas));

            // Act
            List<GramaticaPty.Violacion> violaciones = [
                .. Comando("ls -la; echo \"$HOME\" $(id) `x` ~", "ls -la; echo \"$HOME\" $(id) `x` ~"),
                .. Comando("pwd", "pwd", esperado: null),
                .. GramaticaPty.Comprobar(SesionShell.EscrituraEnum.Recuperacion, recuperacion.WrittenSpan, null),
                .. GramaticaPty.Comprobar(SesionShell.EscrituraEnum.Red, red.WrittenSpan, null),
                .. GramaticaPty.Comprobar(SesionShell.EscrituraEnum.CtrlC, "\u0003"u8, null),
                .. GramaticaPty.Comprobar(SesionShell.EscrituraEnum.Tecleado, "command umask $(( 1 ))\n"u8, null)];

            // Assert
            _ = violaciones.Should().BeEmpty("cada violación es un sitio que se sale de la gramática del terminal:\n{0}", string.Join("\n", violaciones));
        }

        // Que la gramática no deja pasar lo que prohíbe (la prueba de que el guardián puede fallar).
        [Theory]
        [InlineData("command true", "'command' sin comillas")]
        [InlineData("\"builtin\" printf x", "\"builtin\" con otra orden")]
        [InlineData("\"eval\" \"$(( 1 ))\"", "$(( ))")]
        [InlineData("\"/usr/bin/env\" -i \"/usr/bin/bash\" -c 'x' ~", "~")]
        [InlineData("\"/usr/bin/env\" -i \"/usr/bin/bash\" -c 'x' \"$HOME\"", "$HOME")]
        [InlineData("printf x", "orden sin ruta medida")]
        [InlineData("x=1", "asignación")]
        [InlineData("\"/usr/bin/env\" -u PATH sudo x", "env sin -i")]
        [InlineData("[[ -n x ]]", "palabra reservada")]
        // Lo que vacía el prompt solo vale en el texto de la red.
        [InlineData("PS1= PS0=", "asignación")]
        [InlineData("(( ${PS1:+1}${PS0:+1}0 ))", "aritmética")]
        // guardarSalida: solo la redirección a su archivo, con la forma exacta, y solo tras el "eval" del cliente.
        [InlineData("\"eval\" 'make' >>'/tmp/otro-ana/0123456789abcdef0123456789abcdef/0123456789abcdef0123456789abcdef.out' 2>&1", "redirección a algo que no es")]
        [InlineData("\"eval\" 'make' >>'/tmp/native_ssh-ana/x/y.out' 2>&1", "redirección a algo que no es")]
        [InlineData("\"eval\" 'make' >'/tmp/native_ssh-ana/0123456789abcdef0123456789abcdef/0123456789abcdef0123456789abcdef.out'", "redirección a algo que no es")]
        [InlineData("\"eval\" 'otro' >>'/tmp/native_ssh-ana/0123456789abcdef0123456789abcdef/0123456789abcdef0123456789abcdef.out' 2>&1", "fuera del \"eval\" del texto del cliente")]
        public void TextoProhibido_DaViolacion(string texto, string regla)
        {
            // Act
            List<GramaticaPty.Violacion> violaciones = Comando(texto, comandoCliente: "make");

            // Assert
            _ = violaciones.Should().Contain(v => v.Regla.Contains(regla, StringComparison.Ordinal));
        }

        // El texto de la red puede, además, vaciar el prompt, y solo con las dos piezas a las que un alias no llega: con '[[' en esa
        // línea, un alias con ese nombre la dejaba con un error de sintaxis, G no corría y lo tecleado se ejecutaba como orden.
        [Theory]
        [InlineData("( [[ -n ${PS1-}${PS0-} ]] && PS1= PS0= ) >/dev/null 2>&1 && PS1= PS0=; ", "palabra reservada '[['")]
        [InlineData("if (( 1 )); then PS1= PS0=; fi; ", "palabra reservada 'if'")]
        [InlineData("(( ${#PS1} )) && PS1= PS0=; ", "aritmética")]
        [InlineData("PS1=x; ", "asignación")]
        [InlineData("PS1= PATH=; ", "asignación")]
        [InlineData("PS1= printf x; ", "asignación")]
        [InlineData("unset PS1 PS0; ", "orden sin ruta medida 'unset'")]
        public void TextoDeLaRed_ConAlgoMasQueElVaciado_DaViolacion(string delante, string regla)
        {
            // Arrange
            ArrayBufferWriter<byte> red = new();
            Guid centinela = Guid.NewGuid();
            ConstructorComando.EscribirRed(Guid.NewGuid(), centinela, red, Identidad, Rutas, delante + ConstructorComando.TextoRed(centinela, Guid.NewGuid(), Identidad, Rutas));

            // Act
            List<GramaticaPty.Violacion> violaciones = GramaticaPty.Comprobar(SesionShell.EscrituraEnum.Red, red.WrittenSpan, null);

            // Assert
            _ = violaciones.Should().Contain(v => v.Regla.Contains(regla, StringComparison.Ordinal));
        }

        public static TheoryData<string> Sitios => new("Escritura", "EscrituraSudo", "Anexado", "Colocacion", "ScriptValidacionDirectorio", "ComandoCambioCwd", "ComandoCambioCwdVuelta", "SalidaGuardada", "SalidaGuardadaSinCupo", "PrefijoDirectorio", "PrefijoDirectorioVuelta");

        // Lo que una herramienta manda a evaluar al shell de la sesión : solo lo que permite la gramática de la cola.
        [Theory]
        [MemberData(nameof(Sitios))]
        public void TextoDeHerramienta_CumpleLaGramatica(string sitio)
        {
            // Arrange
            byte[] contenido = Encoding.UTF8.GetBytes("SECRETO=1\n");
            string id = Guid.NewGuid().ToString("N");
            List<GramaticaPty.Violacion> violaciones = sitio switch
            {
                "Escritura" => Comando(HerramientasSsh.ScriptEscritura("'/srv/app/.env'", contenido, isSudo: false, isSobrescribir: false, id), null),
                "EscrituraSudo" => Comando(HerramientasSsh.ScriptEscritura("'/srv/app/.env'", contenido, isSudo: true, isSobrescribir: true, id), null),
                "Anexado" => Comando(Privado<ScriptHerramienta>("ScriptAnexado", "'/srv/app/log'", id, new ArgumentosScript().Texto("10 x 'y 10'"), false, contenido, null), null),
                "Colocacion" => Comando(Privado<ScriptHerramienta>("ScriptColocacion", "'/srv/app/g.bin'", false, true, id, new ArgumentosScript().Texto("'' '' 10 x 'y 10'"), null, "'/srv/app/.ns_subida'", false), null),
                // ssh_set_cwd: la validación por el lanzador; la fijación y la vuelta a $HOME, una petición sin programa
                // con el directorio esperado (antes, el export de __NS_CWD y su comprobación en el shell).
                "ScriptValidacionDirectorio" => Comando(ScriptHerramienta.Crear(Privado<string>("ScriptValidacionDirectorio", "/srv/app", id), false, string.Empty), null),
                "ComandoCambioCwd" => Comando("(( 1 ))", null, "/srv/app", isHerramienta: true),
                "ComandoCambioCwdVuelta" => Comando("(( 1 ))", null, "/home/ana", isHerramienta: true),
                "SalidaGuardada" => Comando(SalidaGuardada.Envolver("make", Guid.NewGuid(), Guid.NewGuid(), id, "/tmp/native_ssh", Rutas with { Usuario = "ana" }, "/usr/bin:/bin"), "make"),
                "SalidaGuardadaSinCupo" => Comando(SalidaGuardada.EnvolverSinCupoShells(Guid.NewGuid(), 8, Rutas, "/usr/bin:/bin"), null),
                // Un comando tras un cambio de directorio que el shell no vio (antes, con el prefijo que exportaba __NS_CWD): ahora
                // solo el 'cd' de E al esperado.
                "PrefijoDirectorio" => Comando("make", "make", "/srv/otro"),
                "PrefijoDirectorioVuelta" => Comando("make", "make", "/home/ana"),
                _ => throw new ArgumentOutOfRangeException(nameof(sitio))
            };

            // Assert
            _ = violaciones.Should().BeEmpty("cada violación es un sitio que se sale de la gramática del terminal:\n{0}", string.Join("\n", violaciones));
        }

        public static TheoryData<string> Aperturas => new("Inicializacion", "ReenvioInicializacion", "Sincronizacion", "CapturaPath", "CapturaPathSinUsuario", "Rutas");

        private static (SesionShell.EscrituraEnum Origen, string Texto) Apertura(string apertura)
        {
            ArrayBufferWriter<byte> escritor = new();
            Guid id = Guid.NewGuid();
            Guid centinela = Guid.NewGuid();
            SesionShell.EscrituraEnum origen = Enum.Parse<SesionShell.EscrituraEnum>(apertura switch { "CapturaPathSinUsuario" => "CapturaPath", "RutasStub" => "Rutas", _ => apertura });
            if (origen == SesionShell.EscrituraEnum.Inicializacion)
                ConstructorComando.EscribirInicializacion(id, escritor);
            else if (origen == SesionShell.EscrituraEnum.ReenvioInicializacion)
                ConstructorComando.EscribirReenvioInicializacion(id, centinela, escritor);
            else if (origen == SesionShell.EscrituraEnum.Sincronizacion)
                ConstructorComando.EscribirSincronizacion(id, centinela, escritor);
            else if (origen == SesionShell.EscrituraEnum.CapturaPath)
                ConstructorComando.EscribirCapturaPath(id, Guid.NewGuid(), centinela, escritor, apertura == "CapturaPath" ? "ana" : null);
            else
                ConstructorComando.EscribirRutas(id, centinela, escritor, apertura == "RutasStub" ? [Path.Combine(ArnesProgramas.NuevoDirectorio(), "sudo")] : RutasShell.CandidatasSudo);
            return (origen, Encoding.UTF8.GetString(escritor.WrittenSpan));
        }

        // Las líneas de la apertura son clase B (sin funciones del perfil para las órdenes que
        // usan): no pueden cumplir la gramática de la cola (corren antes de que estén medidas las rutas) y el guardián las compara
        // con su lista cerrada de plantillas exactas (PlantillasApertura). Antes, esta prueba les pedía la gramática de la cola, y
        // fallaba con cualquier diseño: la decisión fue fijar lo aceptado, no borrarla.
        [Theory]
        [MemberData(nameof(Aperturas))]
        public void LineaDeApertura_EsSuPlantillaExacta(string apertura)
        {
            // Arrange
            (SesionShell.EscrituraEnum origen, string texto) = Apertura(apertura);

            // Act
            List<GramaticaPty.Violacion> violaciones = GramaticaPty.Comprobar(origen, Encoding.UTF8.GetBytes(texto), null);

            // Assert
            _ = violaciones.Should().BeEmpty("la línea normalizada es «{0}»", PlantillasApertura.Normalizar(texto));
        }

        // La de las rutas medidas con el sudo de las pruebas (ArnesProgramas), cuya ruta en Windows no es la de un servidor.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void LineaDeApertura_ConElSudoDeLasPruebas_EsSuPlantillaExacta() => LineaDeApertura_EsSuPlantillaExacta("RutasStub");

        // Una línea de apertura que se aparta de su plantilla en un solo carácter es una violación (la prueba de que el guardián
        // puede fallar en la apertura).
        [Theory]
        [InlineData("Inicializacion", "stty -echo", "stty echo")]
        [InlineData("Inicializacion", "\n", " x=1\n")]
        [InlineData("CapturaPath", "command printf", "printf")]
        [InlineData("Rutas", "set +o emacs", "set -o emacs")]
        public void LineaDeApertura_DistintaDeSuPlantilla_DaViolacion(string apertura, string viejo, string nuevo)
        {
            // Arrange
            (SesionShell.EscrituraEnum origen, string texto) = Apertura(apertura);
            int sitio = texto.LastIndexOf(viejo, StringComparison.Ordinal);
            string cambiado = string.Concat(texto.AsSpan(0, sitio), nuevo, texto.AsSpan(sitio + viejo.Length));

            // Act
            List<GramaticaPty.Violacion> violaciones = GramaticaPty.Comprobar(origen, Encoding.UTF8.GetBytes(cambiado), null);

            // Assert
            _ = violaciones.Should().ContainSingle(v => v.Regla.Contains("plantilla", StringComparison.Ordinal));
        }

        public static TheoryData<string> OrigenesDelShell => [.. TextosDelShell.Todos().Select(t => t.Origen)];

        [GeneratedRegex("unset -f ([a-z ]+);")]
        private static partial Regex ListaUnsetF();

        // La lista de 'unset -f' de una línea de la apertura: la de inicialización (lo que quita antes de la
        // sincronización) o, con isTodas, también la de la captura.
        private static SortedSet<string> ListaSinFunciones(SortedSet<string>? buscadas = null, bool isTodas = true)
        {
            string apertura = TextosDelShell.LineaInicializacion() + (isTodas ? TextosDelShell.LineaCaptura() : string.Empty);
            MatchCollection listas = ListaUnsetF().Matches(apertura);
            _ = listas.Count.Should().BePositive("la apertura quita, en modo POSIX, las funciones con el nombre de las órdenes del protocolo ([{0}]): «{1}»", string.Join(' ', buscadas ?? []), apertura);
            return new SortedSet<string>(listas.SelectMany(m => m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)), StringComparer.Ordinal);
        }

        // Cada orden que el shell de la sesión busca por su nombre en lo que le manda native_ssh (una función exportada por el
        // perfil con ese nombre la sustituiría: con la de rvm/nvm, 'command() { builtin command "$@"; }', el testigo quedaba local
        // y el shell no abría) está en una lista de 'unset -f' de la apertura que corre antes que él: la de la inicialización
        // para ella y la sincronización, que siguen en modo POSIX; las dos para lo demás. La lista sale de los textos, no a mano.
        [Theory]
        [MemberData(nameof(OrigenesDelShell))]
        public void ListaSinFunciones_CubreLasOrdenesQueBuscaElShell(string origen)
        {
            // Arrange
            string texto = TextosDelShell.Todos().Single(t => t.Origen == origen).Texto;

            // Act: lo que corre antes de la captura, en el modo POSIX en que lo deja la inicialización.
            bool isAntes = TextosDelShell.IsAntesDeLaCaptura(origen);
            SortedSet<string> buscadas = OrdenesDelShell.Buscadas(texto, TextosDelShell.ComandoCliente, isPosix: origen == "Sincronizacion");

            // Assert
            SortedSet<string> lista = ListaSinFunciones(buscadas, isTodas: !isAntes);
            _ = buscadas.Except(lista).Should().BeEmpty("el shell busca por su nombre [{0}] en «{1}» y la lista es [{2}]", string.Join(' ', buscadas), texto, string.Join(' ', lista));
        }

        // Y nada más: cada nombre de la lista lo busca alguno de los textos (cada uno cuesta bytes en la línea de inicialización,
        // que tiene que caber con su reenvío en una lectura del terminal).
        [Fact]
        public void ListaSinFunciones_SoloLasQueSeBuscan()
        {
            // Act
            SortedSet<string> buscadas = new(TextosDelShell.Todos().SelectMany(t => OrdenesDelShell.Buscadas(t.Texto, TextosDelShell.ComandoCliente)), StringComparer.Ordinal);

            // Assert
            SortedSet<string> lista = ListaSinFunciones(buscadas);
            _ = lista.Except(buscadas).Should().BeEmpty("ningún texto busca esos nombres (buscadas: [{0}])", string.Join(' ', buscadas));
        }

        // Que el análisis de OrdenesDelShell encuentra lo que bash buscaría (la prueba de que la derivación puede fallar).
        [Theory]
        [InlineData("\"foo\" x; command bar; builtin baz; \"/usr/bin/qux\" y", "builtin command foo")]
        [InlineData("eval \"declare -r x=('a')\"; 'printf' z", "declare eval printf")]
        [InlineData("( POSIXLY_CORRECT=y; \"export\" a; stty ); export b", "export stty")]
        [InlineData("POSIXLY_CORRECT=y; unset -f a; unset POSIXLY_CORRECT; set +x", "set")]
        [InlineData("[[ -n $x && ( a || b ) ]] && (( 1 )) && { x=1; break; }; case $y in a|b) fn ;; esac", "break fn")]
        [InlineData("if c1; then c2; elif ! c3; then c4; fi; for p in a b; do c5; done 2>/dev/null", "c1 c2 c3 c4 c5")]
        [InlineData("x=$(command uname; sub) y=1; \"$v\" -g; f() { cuerpo; }; command eval \"interior\"", "command cuerpo interior sub")]
        public void OrdenesDelShell_EncuentraLasQueBashBusca(string texto, string esperadas)
        {
            // Act
            SortedSet<string> buscadas = OrdenesDelShell.Buscadas(texto);

            // Assert
            _ = string.Join(' ', buscadas).Should().Be(esperadas);
        }

        // Nada del contenido ni derivado de él (base64, sha256, cksum) en lo que evalúa el shell ni en los argumentos de un
        // programa: los datos solo por sus líneas de datos, que lee un proceso limpio.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TextoDeEscritura_SinElContenidoNiSusDerivados(bool isSudo)
        {
            // Arrange
            byte[] contenido = Encoding.UTF8.GetBytes("SECRETO=1\n");
            ScriptHerramienta herramienta = HerramientasSsh.ScriptEscritura("'/srv/app/.env'", contenido, isSudo, isSobrescribir: true, Guid.NewGuid().ToString("N"));
            string[] derivados = [Convert.ToBase64String(contenido), Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(contenido)), NativeSsh.Herramientas.Core.CksumPosix.Calcular(contenido).ToString(System.Globalization.CultureInfo.InvariantCulture)];

            // Act: lo que evalúa el shell (la carga de E decodificada, con la línea del lanzador) y el script con sus argumentos.
            ArrayBufferWriter<byte> escritor = new();
            ConstructorComando.EscribirComando(herramienta.Script, Guid.NewGuid(), Guid.NewGuid(), escritor, Identidad, Rutas, null, herramienta, new EntornoHerramienta("/usr/bin:/bin", "/home/ana"), isHerramienta: true);
            string[] lineas = Encoding.UTF8.GetString(escritor.WrittenSpan).Split('\n');
            string carga = string.Concat(lineas.Where(l => l.Length > 34 && l[33] == ':').Select(l => l[34..]));
            string evaluado = string.Join('\n', lineas.Where(l => !l.StartsWith('#'))) + Encoding.UTF8.GetString(Convert.FromBase64String(carga));

            // Assert
            _ = derivados.Where(d => evaluado.Contains(d, StringComparison.Ordinal)).Should().BeEmpty();
            _ = herramienta.Script.Should().NotContain(derivados[1]).And.NotContain(derivados[0], "el script es código: las huellas y el contenido van aparte");
        }
    }
}

using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Protocolo.Comando
{
    public partial class ConstructorComandoExecTests
    {
        [GeneratedRegex(@"^bash --posix --noprofile --norc -c '[^'\\!]*' ns [A-Za-z0-9+/=]+ [0-9]+ (-|[A-Za-z0-9+/=]+) [0-9a-f]{32} ns_fin </dev/null$")]
        private static partial Regex RegexComandoPortable();

        [Fact]
        public void Construir_SinDirectorio_EjecutaElScriptEnLaRaizConBashDesdeBase64()
        {
            // Act
            string comando = ConstructorComandoExec.Construir("echo 'hola' \"$HOME\"\nexit 3", null, TimeSpan.FromSeconds(30));

            // Assert
            _ = ScriptExec.Decodificar(comando).Should().Be("export __NS_CWD=\ncommand cd / 2>/dev/null\necho 'hola' \"$HOME\"\nexit 3");
        }

        // Un script que depende del directorio (isDirectorioExigido) lo recibe siempre absoluto, decidido por native_ssh: sin él
        // no se construye (antes el canal se fiaba de su $HOME y del directorio en que lo dejaba el perfil).
        [Fact]
        public void Construir_ExigidoSinDirectorio_NoSeConstruye() =>
            _ = FluentActions.Invoking(() => ConstructorComandoExec.Construir("cat rel.txt", null, TimeSpan.FromSeconds(30), ConstructorComandoExec.CrearNonce(), null, isConEntrada: false, isDirectorioExigido: true)).Should().Throw<ArgumentException>();

        [Fact]
        public void Construir_ExigidoConDirectorio_EntraEnElONoEjecutaNada()
        {
            // Act
            string comando = ConstructorComandoExec.Construir("cat rel.txt", "/home/ana", TimeSpan.FromSeconds(30), ConstructorComandoExec.CrearNonce(), null, isConEntrada: false, isDirectorioExigido: true);

            // Assert
            string script = ScriptExec.Decodificar(comando);
            _ = script.Should().StartWith("export __NS_CWD='/home/ana'\ncommand cd -- \"$__NS_CWD\" 2>/dev/null || {").And.EndWith("exit 95; }\ncat rel.txt");
            _ = script.Should().NotContain("$HOME").And.NotContain("cd ~");
        }

        [Fact]
        public void Construir_ConDirectorio_LoRecibeExplicitamenteConComillasEscapadas()
        {
            // Act
            string comando = ConstructorComandoExec.Construir("pwd", "/srv/it's here", TimeSpan.FromSeconds(30));

            // Assert
            _ = ScriptExec.Decodificar(comando).Should().Be("export __NS_CWD='/srv/it'\\''s here'\ncommand cd -- \"$__NS_CWD\" 2>/dev/null || command cd / 2>/dev/null\npwd");
        }

        [Theory]
        [InlineData(30, "30")]
        [InlineData(1.2, "2")]
        [InlineData(0.1, "1")]
        public void Construir_PasaElTimeoutRemotoEnSegundosRedondeadoHaciaArriba(double segundos, string esperado)
        {
            // Act
            string comando = ConstructorComandoExec.Construir("true", null, TimeSpan.FromSeconds(segundos));

            // Assert
            _ = comando.Split(' ')[^5].Should().Be(esperado);
        }

        [Fact]
        public void Construir_SoloUsaSintaxisComunATodosLosShellsDeLogin()
        {
            // Act: lo interpreta el shell de login (sh, bash, zsh, fish, tcsh...): una palabra simple, un literal entre
            // comillas simples sin '\' ni '!' (fish y csh los tratan distinto) y una redirección de entrada.
            string comando = ConstructorComandoExec.Construir("echo \\ ! ' \" $x", "/a'b", TimeSpan.FromSeconds(5));
            string conPath = ConstructorComandoExec.Construir("true", null, TimeSpan.FromSeconds(5), "/home/ana/.cargo/bin:/usr/bin:/bin");

            // Assert
            _ = RegexComandoPortable().IsMatch(comando).Should().BeTrue(comando);
            _ = RegexComandoPortable().IsMatch(conPath).Should().BeTrue(conPath);
        }

        // WS2: el último argumento es el de control, que el programa comprueba antes de nada; la redirección de entrada sigue
        // al final: cmd y PowerShell rechazan la línea al analizarla, antes de ejecutar nada (medido con Windows Server 2025:
        // «3>& was unexpected at this time.» y el ParserError «RedirectionNotSupported»).
        [Fact]
        public void Construir_TerminaConElArgumentoDeControlYLaRedireccionDeEntrada()
        {
            // Act
            string comando = ConstructorComandoExec.Construir("true", null, TimeSpan.FromSeconds(5));

            // Assert
            _ = comando.Should().EndWith($" {ConstructorComandoExec.ArgumentoControl} </dev/null");
            _ = comando.Should().Contain("3>&-");
        }

        [Fact]
        public void Construir_PasaElPathDelLoginEnBase64OGuionSiNoSeConoce()
        {
            // Act
            string sinPath = ConstructorComandoExec.Construir("true", null, TimeSpan.FromSeconds(5));
            string conPath = ConstructorComandoExec.Construir("true", null, TimeSpan.FromSeconds(5), "/home/ana/.cargo/bin:/usr/bin");

            // Assert
            _ = ScriptExec.DecodificarPath(sinPath).Should().BeNull();
            _ = ScriptExec.DecodificarPath(conPath).Should().Be("/home/ana/.cargo/bin:/usr/bin");
        }

        // Un perfil con 'exec 2> >(head -c 20 >&2)' cierra la tubería de stderr; sin ignorar SIGPIPE, la línea de fin de
        // stderr mataba al programa (141) antes de la de stdout. La señal se ignora justo antes de las líneas de fin, después
        // del script, para que los hijos del script no la hereden ignorada.
        [Fact]
        public void Construir_IgnoraSigpipeSoloJustoAntesDeLasLineasDeFin()
        {
            // Act
            string comando = ConstructorComandoExec.Construir("true", null, TimeSpan.FromSeconds(5));

            // Assert
            _ = comando.Should().Contain("esac; trap \"\" PIPE; echo __NS_EX\"\"EC_EFIN_");
            _ = comando.IndexOf("trap \"\" PIPE", StringComparison.Ordinal).Should().BeGreaterThan(comando.LastIndexOf("fi; ", StringComparison.Ordinal));
            _ = comando.Split("trap \"\" PIPE").Should().HaveCount(2);
        }

        // La línea de fin: el código y los bytes que escribió el script en su stdout.
        [Theory]
        [InlineData(":007:0\n", ConstructorComandoExec.EstadoFinEnum.Bien, 7, 0)]
        [InlineData(":141:1048576\n", ConstructorComandoExec.EstadoFinEnum.Bien, 141, 1048576)]
        [InlineData(":000:-\n", ConstructorComandoExec.EstadoFinEnum.SinRecuento, 0, 0)]
        [InlineData(":000:12", ConstructorComandoExec.EstadoFinEnum.Ausente, 0, 0)]
        [InlineData(":000", ConstructorComandoExec.EstadoFinEnum.Ausente, 0, 0)]
        [InlineData(":000:12\nadios\n", ConstructorComandoExec.EstadoFinEnum.NoAlFinal, 0, 0)]
        [InlineData(":000:-\nadios", ConstructorComandoExec.EstadoFinEnum.NoAlFinal, 0, 0)]
        [InlineData(":000:\n", ConstructorComandoExec.EstadoFinEnum.NoAlFinal, 0, 0)]
        [InlineData(":000:1x\n", ConstructorComandoExec.EstadoFinEnum.NoAlFinal, 0, 0)]
        [InlineData(":000:1234567890123456789\n", ConstructorComandoExec.EstadoFinEnum.NoAlFinal, 0, 0)]
        [InlineData(":00x:1\n", ConstructorComandoExec.EstadoFinEnum.NoAlFinal, 0, 0)]
        [InlineData(":0000:1\n", ConstructorComandoExec.EstadoFinEnum.NoAlFinal, 0, 0)]
        public void ComprobarFin_ConCodigoYBytes(string resto, ConstructorComandoExec.EstadoFinEnum esperado, int codigoEsperado, long bytesEsperados)
        {
            // Arrange
            const string Nonce = "0123456789abcdef0123456789abcdef";
            byte[] fin = System.Text.Encoding.ASCII.GetBytes("__NS_EXEC_FIN_" + Nonce + resto);

            // Act
            ConstructorComandoExec.EstadoFinEnum estado = ConstructorComandoExec.ComprobarFin(fin, Nonce, out int codigo, out long bytes);

            // Assert
            _ = (estado, codigo, bytes).Should().Be(estado == ConstructorComandoExec.EstadoFinEnum.Bien ? (esperado, codigoEsperado, bytesEsperados) : (esperado, codigo, bytes));
        }

        [Fact]
        public void ComprobarFin_ConOtroNonce_Ausente()
        {
            // Act
            ConstructorComandoExec.EstadoFinEnum estado = ConstructorComandoExec.ComprobarFin(System.Text.Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFin("ffffffffffffffffffffffffffffffff", 0, 3)), "0123456789abcdef0123456789abcdef", out _, out _);

            // Assert
            _ = estado.Should().Be(ConstructorComandoExec.EstadoFinEnum.Ausente);
        }

        // Ningún argumento detrás del programa lleva '=' (un shell de login con 'set -k' lo tomaría
        // por una asignación y lo quitaría de la lista), con cualquier longitud del script y del PATH.
        [Theory]
        [InlineData("")]
        [InlineData("a")]
        [InlineData("ab")]
        [InlineData("abc")]
        [InlineData("echo ñ")]
        public void Construir_NingunArgumentoLlevaIgual(string relleno)
        {
            // Act
            string comando = ConstructorComandoExec.Construir("true" + relleno, null, TimeSpan.FromSeconds(5), "/usr/bin" + relleno);
            string[] argumentos = comando[(comando.LastIndexOf('\'') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);

            // Assert
            _ = argumentos.Should().NotContain(a => a.Contains('='));
            _ = ScriptExec.Decodificar(comando).Should().EndWith("true" + relleno);
            _ = ScriptExec.DecodificarPath(comando).Should().Be("/usr/bin" + relleno);
        }

        // El trozo de una línea del programa al final de una salida cortada.
        [Theory]
        [InlineData("_", 1)]
        [InlineData("__", 2)]
        [InlineData("Error: x\n__NS_EXEC_EFIN_", 15)]
        [InlineData("Error: x\n__NS_EXEC_EFIN_0123", 19)]
        [InlineData("Error: x__NS_EXEC_EFIN_0123", 19)]
        [InlineData("Error: falta x_", 0)]
        [InlineData("Error: x\n", 0)]
        [InlineData("", 0)]
        [InlineData("__NS_EXEC_EFIN_0123456789abcdef0123456789abcdef", 47)]
        [InlineData("__NS_EXEC_EFIN_0123456789abcdef0123456789abcdef\n", 0)]
        [InlineData("__NS_EXEC_EFIN_f", 0)]
        public void LongitudTrozoFinal_SoloElPrincipioDeLaLineaYSinNonceSoloAlPrincipioDeUnaLinea(string texto, int esperado)
        {
            // Arrange
            byte[] linea = System.Text.Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFinErrores("0123456789abcdef0123456789abcdef"));

            // Act
            int trozo = ConstructorComandoExec.LongitudTrozoFinal(System.Text.Encoding.ASCII.GetBytes(texto), linea, ConstructorComandoExec.PrefijoMarcaFinErrores.Length);

            // Assert
            _ = trozo.Should().Be(esperado);
        }

        // El stderr que llegó cortado sin ningún error del script da la causa; con un error, el error.
        [Theory]
        [InlineData("", true, NativeSsh.Herramientas.HerramientasSsh.CausaStderrCortado)]
        [InlineData(" \n", true, NativeSsh.Herramientas.HerramientasSsh.CausaStderrCortado)]
        [InlineData("cat: /x: No existe\n", true, "cat: /x: No existe")]
        [InlineData("", false, "")]
        [InlineData("cat: /x: No existe", false, "cat: /x: No existe")]
        public void DepurarErrores_ConStderrCortado_DaLaCausaSiNoQuedaNingunError(string errores, bool isCortados, string esperado)
        {
            // Arrange
            NativeSsh.Sesion.ResultadoCanalExec resultado = new(1, null, ReadOnlyMemory<byte>.Empty, System.Text.Encoding.UTF8.GetBytes(errores), false, true) { IsErroresCortados = isCortados };

            // Act
            string causa = NativeSsh.Herramientas.HerramientasSsh.DepurarErrores(resultado, null).Texto;

            // Assert
            _ = causa.Should().Be(esperado);
        }

        // El coproceso del contador se recoge ('wait $cp') antes de las líneas de fin, en los dos
        // caminos de la lectura del recuento (el plazo vencido, que mata el coproceso, y el normal, que lee el número): bash 5.3
        // abortaba al salir con un coproceso matado y sin recoger. Igual en el programa con y sin entrada.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Construir_RecogeElCoprocesoDespuesDeLosDosCaminosYAntesDeLasLineasDeFin(bool isConEntrada)
        {
            // Act
            string comando = ConstructorComandoExec.Construir("true", null, TimeSpan.FromSeconds(30), pathLogin: null, isConEntrada: isConEntrada);
            string programa = comando[(comando.IndexOf(" -c '", StringComparison.Ordinal) + 5)..comando.IndexOf("' ns ", StringComparison.Ordinal)];

            // Assert
            int caminos = programa.IndexOf("case $rc in 124|137|143)", StringComparison.Ordinal);
            int finCaminos = programa.IndexOf("esac;", caminos, StringComparison.Ordinal);
            int recogida = programa.IndexOf("wait $cp", StringComparison.Ordinal);
            int finErrores = programa.IndexOf("echo __NS_EX\"\"EC_EFIN_", StringComparison.Ordinal);
            int fin = programa.IndexOf("echo __NS_EX\"\"EC_FIN_", StringComparison.Ordinal);
            _ = caminos.Should().BeGreaterThan(-1);
            _ = finCaminos.Should().BeGreaterThan(caminos, "los dos caminos acaban en el mismo 'esac'");
            _ = recogida.Should().BeGreaterThan(finCaminos, "el 'wait' va detrás de los dos caminos, no dentro de uno");
            _ = programa.LastIndexOf("wait $cp", StringComparison.Ordinal).Should().Be(recogida, "solo hay una recogida");
            _ = finErrores.Should().BeGreaterThan(recogida);
            _ = fin.Should().BeGreaterThan(recogida);
        }
    }
}

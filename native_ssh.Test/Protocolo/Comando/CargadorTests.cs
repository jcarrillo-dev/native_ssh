using System.Buffers;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Protocolo.Comando
{
    // El cargador de los guiones por el shell (ConstructorComando.LANZADOR) con un bash real y un fallo del servidor puesto a propósito
    // en él. Si el guion o sus argumentos no le llegan enteros, sale con 79 sin ejecutar nada: un guion vacío salía con 0, y la escritura
    // se daba por hecha. Y su límite de CPU no cambia lo que hace el guion ni esconde el motivo de un fallo.
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class CargadorTests : IDisposable
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(30);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cargador_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        // Un proceso del cargador que muere, o la tubería de un $(…) que no se puede crear (el servidor sin archivos libres; bash sigue,
        // con código 0 y sin texto). 'a medias': lo que ya había escrito es un guion válido, sin su final, o el primero de los argumentos.
        [Theory]
        [InlineData("guion", "muere el que lo escribe")]
        [InlineData("guion", "muere el que lo escribe, a medias")]
        [InlineData("guion", "no hay tubería")]
        [InlineData("argumentos", "muere el que lo escribe")]
        [InlineData("argumentos", "muere el que lo escribe, a medias")]
        [InlineData("argumentos", "no hay tubería")]
        public async Task LoQueNoLlegaEntero_SaleCon79SinEjecutarNada(string parte, string fallo)
        {
            // Arrange: la primera parte de cada cosa, en un número de bytes múltiplo de 3 (sus caracteres de base64 no dependen del resto).
            static string EnTercios(string texto) => texto.PadRight((texto.Length + 2) / 3 * 3);
            string primera = EnTercios($": > '{_directorio}/empieza'\n");
            string primerArgumento = EnTercios(ConstructorComando.Q(_directorio));
            string guion = primera + ": > \"${1:?}/acaba\"\n";
            string argumentos = primerArgumento + ConstructorComando.Q("otro");
            string enBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(parte == "guion" ? guion : argumentos));
            int escritos = fallo.EndsWith("a medias", StringComparison.Ordinal) ? (parte == "guion" ? primera : primerArgumento).Length / 3 * 4 : 0;
            string delante = fallo == "no hay tubería"
                ? $$"""base64() { local d; d=$(cat); [[ $d == '{{enBase64}}' ]] || builtin printf %s "$d" | command base64 "$@"; }"""
                : $$"""printf() { [[ $2 != '{{enBase64}}' ]] || { builtin printf %s '{{enBase64[..escritos]}}'; kill -KILL $BASHPID; }; builtin printf "$@"; }""";

            // Act
            (int codigo, string salida) = await CorrerAsync(delante, guion, argumentos);

            // Assert
            using (new AssertionScope())
            {
                _ = codigo.Should().Be(ConstructorComando.CodigoEnvioHerramientaIncompleto, salida);
                _ = Hecho().Should().BeEmpty();
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SinNingunFallo_CorreEnteroConSusArgumentosOSinEllos(bool hasArgumentos)
        {
            // Act
            (int codigo, string salida) = await CorrerAsync(":", $": > '{_directorio}/empieza'\n[ $# = {(hasArgumentos ? 1 : 0)} ] && : > '{_directorio}/acaba'", hasArgumentos ? ConstructorComando.Q("uno dos") : string.Empty);

            // Assert
            _ = codigo.Should().Be(0, salida);
            _ = Hecho().Should().Equal("acaba", "empieza");
        }

        // El límite blando y el duro con que corre el guion, según los que ya hubiera. El que acaba con un guion atascado es el duro: con solo
        // el blando, bash atrapa la señal y sigue. Uno más bajo no se sube, porque es de quien lo puso.
        [Theory]
        [InlineData(":", "3600 3600")]
        [InlineData("ulimit -S -t 100", "100 3600")]
        [InlineData("ulimit -t 100", "100 100")]
        [InlineData("ulimit -t 3600", "3600 3600")]
        [InlineData("ulimit -t 7200", "3600 3600")]
        [InlineData("ulimit -t 7200; ulimit -S -t 100", "100 3600")]
        public async Task ElGuion_TieneSiempreUnLimiteDuroDeCpu(string previo, string esperado)
        {
            // Act
            (int codigo, string salida) = await CorrerAsync(previo, "echo \"$(ulimit -St) $(ulimit -Ht)\"", string.Empty);

            // Assert
            _ = codigo.Should().Be(0, salida);
            _ = salida.Should().Be($"{esperado}\n", "el límite no escribe nada");
        }

        // Con un límite duro más bajo ni se intenta poner otro: con sudo se podría, y lo subiría. Aquí, un ulimit que dice con qué se le llama.
        [Fact]
        public async Task ConUnLimiteDuroMasBajo_NoSeIntentaPonerOtro()
        {
            // Act
            (int codigo, string salida) = await CorrerAsync("ulimit() { echo \"ulimit $*\" >&2; echo 100; }", "echo corre", string.Empty);

            // Assert
            _ = codigo.Should().Be(0, salida);
            _ = salida.Should().Be("ulimit -Ht\ncorre\n");
        }

        // Un servidor que no deja poner límites (una política que lo niega): el guion corre igual, y no se dice.
        [Fact]
        public async Task SiElLimiteNoSePuedePoner_ElGuionCorreIgual()
        {
            // Act
            (int codigo, string salida) = await CorrerAsync("ulimit() { [ $# = 1 ] || { echo 'no se pudo poner' >&2; return 1; }; builtin ulimit \"$@\"; }", $": > '{_directorio}/empieza'", string.Empty);

            // Assert
            _ = codigo.Should().Be(0, salida);
            _ = Hecho().Should().Equal("empieza");
            _ = salida.Should().NotContain("no se pudo poner");
        }

        // Lo que bash escribe si no puede lanzar el proceso de $(ulimit …) es la causa del error de la herramienta: tiene que llegar.
        [Fact]
        public async Task SiNoSePuedeLeerElLimite_SaleLaCausa()
        {
            // Act
            (_, string salida) = await CorrerAsync("ulimit() { (( BASH_SUBSHELL == 0 )) || echo 'ns: fork: no cabe otro proceso' >&2; builtin ulimit \"$@\"; }", ":", string.Empty);

            // Assert
            _ = salida.Should().Contain("ns: fork: no cabe otro proceso\n");
        }

        // De lo que hace el guion de la prueba, lo hecho.
        private IEnumerable<string> Hecho() => Directory.GetFiles(_directorio).Select(f => Path.GetFileName(f)).Intersect(["acaba", "empieza"]).Order(StringComparer.Ordinal);

        // El guion por el lanzador y su cargador, como lo manda la sesión, con un bash que pone 'delante' en el cargador (el que recibe 'ns'
        // detrás de su texto).
        private async Task<(int Codigo, string Salida)> CorrerAsync(string delante, string guion, string argumentos)
        {
            string fallo = Path.Combine(_directorio, "delante.sh");
            string falso = Path.Combine(_directorio, "bash");
            await File.WriteAllTextAsync(fallo, delante + "\n");
            await File.WriteAllTextAsync(falso, $"#!/bin/bash\n[ \"$5\" != ns ] || set -- \"$1\" \"$2\" \"$3\" \". '{fallo}'; $4\" ns\nexec /bin/bash \"$@\"\n");
            ArchivoEjecutable.Reinstalar(falso, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ScriptHerramienta herramienta = ScriptHerramienta.Crear(guion, isSudo: false, argumentos);
            using BashProtocoloPrueba bash = await BashProtocoloPrueba.AbrirAsync(_directorio, Limite);
            Guid id = Guid.NewGuid();
            ArrayBufferWriter<byte> escritor = new();
            ConstructorComando.EscribirComando(herramienta.Script, id, bash.Centinela, escritor, bash.Identidad, bash.Rutas with { Bash = falso }, null, herramienta, new EntornoHerramienta(EntornoHerramienta.PathPorDefecto, "/"), isHerramienta: true);
            await bash.EscribirAsync(escritor.WrittenMemory);
            (string salida, int codigo) = await bash.LeerHastaMarcadorAsync(id, Limite);
            return (codigo, BashProtocoloPrueba.SinMarcas(salida));
        }
    }
}

using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Respuestas;

namespace NativeSsh.Test.Buffers
{
    // Un secreto de ssh_input que el servidor escribe partido por algo que native_ssh quita al citarlo: la línea del login
    // (RespuestaSinBash.Limpiar: los controles, con la secuencia de escape entera que empiece en uno, y los separadores de línea
    // y de párrafo) y los valores de ssh_info y otros avisos (HerramientasSsh.Sanear). Al quitarlo el secreto se recompone, y
    // native_ssh nunca puede fabricar una forma suya:
    // - recompuesto entero (S1, sin nada que se quite), lo tapa otra vez después de quitar y antes de acotar: si no, el corte se
    //   quedaba con su principio;
    // - si el secreto lleva él mismo algo de lo que se quita (S2, con su propio U+2028; S3, con « y »), recompuesto ya no es él
    //   sino él sin eso: esa forma, la que le da la limpieza de cada función, también se reconoce (SecretosSesion);
    // - uno cuya forma sin eso es más corta que SecretosSesion.MinBytes no la tiene: lo tapa el primer tapado, antes de quitar.
    public sealed class SecretoPartidoTests : IDisposable
    {
        private const string S1 = "Zq8mK3vR7tLp";
        private const string S2 = "Qx7v\"Wz\u2028n-k9";
        private const string S3 = "pa«ss»Wd9";
        private const string Corto = "x\u2028yz";
        private const string ConEspacio = " k9Wq2";

        private readonly SecretosSesion _secretos = new();

        public SecretoPartidoTests()
        {
            foreach (string secreto in new[] { S1, S2, S3, Corto, ConEspacio })
                _ = _secretos.Registrar(Encoding.UTF8.GetBytes(secreto));
            ContextoTapado.Actual = new ContextoTapado();
            ContextoTapado.Anotar(_secretos);
        }

        public void Dispose()
        {
            ContextoTapado.Actual = null;
            _secretos.Liberar();
        }

        // Ningún trozo de 4 caracteres del secreto.
        private static void SinTrozos(string texto, string secreto)
        {
            for (int i = 0; i + 4 <= secreto.Length; i++)
                _ = texto.Should().NotContain(secreto.Substring(i, 4), $"el trozo {i} de {secreto}");
        }

        // S1 partido por un U+2028 justo en el corte a 300: recompuesto al quitar el separador, sin volver a taparlo el corte se
        // quedaba con sus 10 primeros caracteres.
        [Fact]
        public void Limpiar_UnSecretoPartidoEnElCorte_NoDejaSuPrincipio()
        {
            // Act
            string linea = RespuestaSinBash.Limpiar(new string('a', 290) + S1[..6] + "\u2028" + S1[6..] + " cola", _secretos);

            // Assert
            using (new AssertionScope())
            {
                _ = linea.Should().StartWith(new string('a', 290));
                SinTrozos(linea, S1);
            }
        }

        // S2 partido por un U+2029: quitados los separadores, queda S2 sin su U+2028.
        [Fact]
        public void Limpiar_UnSecretoConSeparadorPartidoPorOtro_SaleTapado()
        {
            // Act
            string linea = RespuestaSinBash.Limpiar("q3 " + S2[..4] + "\u2029" + S2[4..] + " fin", _secretos);

            // Assert
            _ = linea.Should().Be("q3 " + TapadoSecretos.Marca + " fin");
        }

        // S3 lleva « y », que Limpiar no quita: partido por un U+2029, recompuesto es él mismo y lo tapa el segundo tapado.
        [Fact]
        public void Limpiar_UnSecretoConComillasLatinasPartido_SaleTapado()
        {
            // Act
            string linea = RespuestaSinBash.Limpiar("x " + S3[..4] + "\u2029" + S3[4..] + " y", _secretos);

            // Assert
            _ = linea.Should().Be("x " + TapadoSecretos.Marca + " y");
        }

        // Su forma sin el separador es más corta que MinBytes: no se guarda, y lo tapa el primer tapado, antes de quitarlo.
        [Fact]
        public void Limpiar_UnSecretoCortoSinSuSeparador_LoTapaElPrimerTapado()
        {
            // Act
            string linea = RespuestaSinBash.Limpiar("antes " + Corto + " después", _secretos);

            // Assert
            _ = linea.Should().Be("antes " + TapadoSecretos.Marca + " después");
        }

        // Lo mismo en Sanear (con el contexto de la llamada): S2 partido por un U+2029 y S3 partido por un U+2029, que Sanear
        // recompone sin « ni » (los quita): esa forma, la de Sanear, también se reconoce.
        [Theory]
        [InlineData(S2, 4)]
        [InlineData(S3, 4)]
        public void Sanear_UnSecretoPartidoQueLlevaLoQueQuita_SaleTapado(string secreto, int corte)
        {
            // Act
            string valor = HerramientasSsh.Sanear("valor " + secreto[..corte] + "\u2029" + secreto[corte..] + " fin");

            // Assert
            _ = valor.Should().Be("valor " + TapadoSecretos.Marca + " fin");
        }

        // Un secreto que empieza por un espacio, partido por un U+2029 justo detrás y al principio del valor: Sanear quita los
        // espacios del principio, y si lo hacía antes de volver a tapar lo recomponía sin el suyo.
        [Fact]
        public void Sanear_UnSecretoQueEmpiezaPorEspacioPartidoAlPrincipio_SaleTapado()
        {
            // Act
            string valor = HerramientasSsh.Sanear(" \u2029" + ConEspacio[1..] + " fin");

            // Assert
            _ = valor.Should().Be(TapadoSecretos.Marca + " fin");
        }

        // La forma quitada la busca el segundo tapado por los dos caminos de TaparCon: la sesión de la llamada (ContextoTapado)
        // y la del texto que se cita ('secretos': fuera de una llamada, el bucle de la cola o un hilo propio).
        [Fact]
        public void Limpiar_SoloConLaSesionDeLaLlamada_TapaLaFormaQuitada()
        {
            // Act
            string linea = RespuestaSinBash.Limpiar("q3 " + S2[..4] + "\u2029" + S2[4..] + " fin", null);

            // Assert
            _ = linea.Should().Be("q3 " + TapadoSecretos.Marca + " fin");
        }

        [Fact]
        public void Limpiar_SoloConLaSesionDelTexto_FueraDeUnaLlamada_TapaLaFormaQuitada()
        {
            // Arrange
            ContextoTapado.Actual = null;

            // Act
            string linea = RespuestaSinBash.Limpiar("q3 " + S2[..4] + "\u2029" + S2[4..] + " fin", _secretos);

            // Assert
            _ = linea.Should().Be("q3 " + TapadoSecretos.Marca + " fin");
        }

        [Fact]
        public void Sanear_UnSecretoCortoSinSuSeparador_LoTapaElPrimerTapado()
        {
            // Act
            string valor = HerramientasSsh.Sanear("antes " + Corto + " después");

            // Assert
            _ = valor.Should().Be("antes " + TapadoSecretos.Marca + " después");
        }

        // S1 partido por una secuencia de escape entera (un perfil o un programa que lo imprime con un color en medio, o con un
        // título de ventana): las dos limpiezas quitan la secuencia entera, no solo su ESC, y el secreto se recompone y se tapa,
        // como en la salida de los comandos (ConversorTexto). Quitando solo el ESC, lo de detrás («[0m», «]0;titulo») quedaba en
        // medio y los dos trozos salían en claro.
        [Theory]
        [InlineData("\u001b[0m")]
        [InlineData("\u001b[1;31m")]
        [InlineData("\u001b]0;titulo\u0007")]
        [InlineData("\u001b]0;titulo\u001b\\")]
        [InlineData("\u001b(B")]
        public void Limpiar_UnSecretoPartidoPorUnaSecuencia_SaleTapado(string secuencia)
        {
            // Act
            string linea = RespuestaSinBash.Limpiar("perfil " + S1[..5] + secuencia + S1[5..] + " fin", _secretos);

            // Assert
            _ = linea.Should().Be("perfil " + TapadoSecretos.Marca + " fin");
        }

        [Theory]
        [InlineData("\u001b[0m")]
        [InlineData("\u001b[1;31m")]
        [InlineData("\u001b]0;titulo\u0007")]
        [InlineData("\u001b]0;titulo\u001b\\")]
        [InlineData("\u001b(B")]
        public void Sanear_UnSecretoPartidoPorUnaSecuencia_SaleTapado(string secuencia)
        {
            // Act
            string valor = HerramientasSsh.Sanear("valor " + S1[..5] + secuencia + S1[5..] + " fin");

            // Assert
            _ = valor.Should().Be("valor " + TapadoSecretos.Marca + " fin");
        }

        // S1 partido a la vez por una secuencia de escape y por otra cosa que la limpieza quita y no es un control (un U+2028 en
        // Limpiar, una « en Sanear): solo lo recompone la limpieza entera, con la secuencia.
        [Fact]
        public void Limpiar_UnSecretoPartidoPorUnaSecuenciaYUnSeparador_SaleTapado()
        {
            // Act
            string linea = RespuestaSinBash.Limpiar("perfil " + S1[..3] + "\u001b[0m" + S1[3..7] + "\u2028" + S1[7..] + " fin", _secretos);

            // Assert
            _ = linea.Should().Be("perfil " + TapadoSecretos.Marca + " fin");
        }

        [Fact]
        public void Sanear_UnSecretoPartidoPorUnaSecuenciaYUnaComilla_SaleTapado()
        {
            // Act
            string valor = HerramientasSsh.Sanear("valor " + S1[..3] + "\u001b[0m" + S1[3..7] + "«" + S1[7..] + " fin");

            // Assert
            _ = valor.Should().Be("valor " + TapadoSecretos.Marca + " fin");
        }

        // Corto lleva un U+2028 y su forma sin él es más corta que MinBytes (no se guarda): partido además por un control, solo
        // se reconoce en lo que queda al quitar únicamente los controles, con su forma tal cual (la de antes de Limpiar).
        [Fact]
        public void Limpiar_UnSecretoCortoConSeparadorPartidoPorUnControl_SaleTapado()
        {
            // Act
            string linea = RespuestaSinBash.Limpiar("antes " + Corto[..2] + "\u0007" + Corto[2..] + " después", _secretos);

            // Assert
            _ = linea.Should().Be("antes " + TapadoSecretos.Marca + " después");
        }

        // Una secuencia a medias justo delante de un secreto ('\e(' + su primera letra es un cambio de juego de caracteres, '\e['
        // + ella, una CSI) se come su principio al quitarla: el secreto se busca también en el texto sin quitar nada, y sale
        // tapado entero, sin su resto.
        [Theory]
        [InlineData("\u001b(")]
        [InlineData("\u001b[")]
        [InlineData("\u001b")]
        public void Limpiar_UnaSecuenciaAMediasDelanteDeUnSecreto_NoDejaSuResto(string inicio)
        {
            // Act
            string linea = RespuestaSinBash.Limpiar("x " + inicio + S1 + " y", _secretos);

            // Assert
            using (new AssertionScope())
            {
                _ = linea.Should().Contain(TapadoSecretos.Marca);
                SinTrozos(linea, S1);
            }
        }

        // Una secuencia sin terminar justo delante de una marca ya puesta termina antes de ella (ConversorTexto.SaltarEscape): se
        // quita lo de delante y la marca queda entera.
        [Theory]
        [InlineData("\u001b(")]
        [InlineData("\u001b[")]
        [InlineData("\u001b]0;")]
        public void Limpiar_UnaSecuenciaAMediasDelanteDeUnaMarca_LaDejaEntera(string inicio)
        {
            // Act
            string linea = RespuestaSinBash.Limpiar("x " + inicio + TapadoSecretos.Marca + " y", _secretos);

            // Assert
            _ = linea.Should().Be("x " + TapadoSecretos.Marca + " y");
        }
    }
}

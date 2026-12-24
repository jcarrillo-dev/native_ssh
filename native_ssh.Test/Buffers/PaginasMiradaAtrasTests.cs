using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Buffers
{
    // Una página que empieza dentro de un secreto partido por secuencias de terminal (pedida con un desdeByte, o la primera
    // tras un descarte del búfer): mira hacia atrás lo bastante para ver su principio aunque las secuencias de en medio ocupen
    // más que el secreto, y lo da como la marca, nunca su final.
    public sealed class PaginasMiradaAtrasTests
    {
        private const string Secreto = "Zq8mK3vR7tLp";

        private static byte[] Utf8(string texto) => Encoding.UTF8.GetBytes(texto);

        private static BufferSalida Buffer(string texto, int capacidad = 1024 * 1024)
        {
            SecretosSesion sesion = new();
            BufferSalida salida = new(capacidad, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            salida.Escribir(Utf8(texto));
            _ = sesion.Registrar(Utf8(Secreto));
            return salida;
        }

        // El código de color de grep --color y uno de 256 colores (11 bytes cada uno, lo mismo que el margen de un secreto de
        // 12), y una OSC de 200 caracteres y otra de casi 4 KiB.
        public static TheoryData<string> Codigos =>
        [
            "\u001b[01;31m\u001b[K",
            "\u001b[38;5;196m",
            "\u001b]0;" + new string('t', 200) + "\u0007",
            "\u001b]0;" + new string('t', 4000) + "\u0007",
        ];

        // Pedida justo detrás del código que parte el secreto: la página empieza con la marca, no con su final.
        [Theory]
        [MemberData(nameof(Codigos))]
        public void PaginaPedidaJustoDetrasDelCodigoQueParteElSecreto_DaLaMarcaYNoSuFinal(string codigo)
        {
            // Arrange: «inicio » [0,7), la mitad del secreto [7,13), el código, la otra mitad y « fin».
            BufferSalida salida = Buffer("inicio " + Secreto[..6] + codigo + Secreto[6..] + " fin\n");
            salida.Cerrar();
            long detras = 7 + 6 + Utf8(codigo).Length;

            // Act
            PaginaSalida pagina = PaginadorSalida.Leer(salida, detras, 4096, isFinalizada: true, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = pagina.Texto.Should().Be(TapadoSecretos.Marca + " fin\n");
                _ = CorteSinTrozoFuzzTests.Trozo(pagina.Texto, [Secreto]).Should().BeNull();
            }
        }

        // El búfer pasó de su tope y soltó su primer segmento, que acababa dentro del código de color que parte el secreto. La
        // primera página que se puede dar no empieza en el punto del descarte, dentro del secreto: no da su final, y dice que
        // hubo descarte.
        [Fact]
        public void DescarteDelBuferDentroDeUnSecretoPartido_LaPrimeraPaginaNoDaSuFinal()
        {
            // Arrange: el primer segmento acaba 4 bytes dentro del código; con el tope de un segmento y algo menos de dos en
            // total, se suelta solo ese.
            const string Codigo = "\u001b[38;5;196m";
            int relleno = BufferSalida.TamanoSegmento - 6 - 4;
            string texto = new string('x', relleno) + Secreto[..6] + Codigo + Secreto[6..] + " fin\n" + new string('y', 20000);
            BufferSalida salida = Buffer(texto, capacidad: BufferSalida.TamanoSegmento);
            salida.Cerrar();

            // Act
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 0, 4096, isFinalizada: true, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = pagina.HasDatosDescartados.Should().BeTrue();
                _ = pagina.Desde.Should().BeGreaterThan(BufferSalida.TamanoSegmento);
                _ = CorteSinTrozoFuzzTests.Trozo(pagina.Texto, [Secreto]).Should().BeNull();
            }
        }

        // Medida del límite escrito en docs/seguridad.md, no una promesa: leída en orden (sin desdeByte), con las páginas de 64 KiB
        // de las respuestas. Con la secuencia que parte el secreto dentro de una página, sale la marca entera. Con más de una
        // página de secuencia, la página que empieza en el secreto sale como la marca hasta su tope, y la siguiente empieza
        // dentro de él sin ver su principio (mira hacia atrás lo que ocupa el secreto más MiradaSecuencias): da su final, como
        // una pedida con desdeByte detrás de más de eso.
        [Theory]
        [InlineData(60 * 1024, false)]
        [InlineData(70 * 1024, true)]
        public void LeidaEnOrden_SecuenciaDeMasDeUnaPaginaEnMedio_LaQueEmpiezaDentroDaSuFinal(int largo, bool isFinalEnClaro)
        {
            // Arrange: «inicio », la mitad del secreto, una OSC de 'largo' caracteres, la otra mitad y « fin».
            BufferSalida salida = Buffer("inicio " + Secreto[..6] + "\u001b]0;" + new string('t', largo) + "\u0007" + Secreto[6..] + " fin\n");
            salida.Cerrar();

            // Act: cada página desde el siguienteByte de la anterior, hasta la última (con un tope de vueltas).
            StringBuilder texto = new();
            PaginaSalida pagina = default;
            for (int vuelta = 0; vuelta < 8 && (vuelta == 0 || pagina.HasMas); vuelta++)
            {
                pagina = PaginadorSalida.Leer(salida, pagina.Siguiente, 64 * 1024, isFinalizada: true, isComoTerminal: true);
                _ = texto.Append(pagina.Texto);
            }

            // Assert
            using (new AssertionScope())
            {
                _ = pagina.HasMas.Should().BeFalse();
                _ = texto.ToString().Should().NotContain(Secreto[..6]);
                _ = isFinalEnClaro
                    ? texto.ToString().Should().StartWith("inicio " + TapadoSecretos.Marca).And.EndWith(Secreto[6..] + " fin\n")
                    : texto.ToString().Should().Be("inicio " + TapadoSecretos.Marca + " fin\n");
            }
        }

        // Medida del límite escrito en docs/seguridad.md, no una promesa: una OSC sin cierre delante de un secreto partido por un
        // color se come lo que la sigue hasta el final de lo que se limpia. La página que empieza delante de ella no da nada del
        // secreto. Una que empieza detrás no la ve y da lo que queda del secreto: pedida con desdeByte dentro, o la siguiente
        // cuando el tope de 64 KiB de la página cae dentro del secreto.
        [Fact]
        public void OscSinCerrarDelanteDeUnSecretoPartido_DelanteNoDaNadaYDetrasDaLoQueQueda()
        {
            // Arrange: «A:» (2) + ESC]0; (4) + la mitad (6) + ESC[31m (5) + la otra mitad (6) + «\nFIN\n»; y lo mismo detrás de
            // 65516 'x', con el tope de 64 KiB tres bytes dentro de la otra mitad.
            string impreso = "A:\u001b]0;" + Secreto[..6] + "\u001b[31m" + Secreto[6..] + "\nFIN\n";
            BufferSalida salida = Buffer(impreso);
            salida.Cerrar();
            BufferSalida larga = Buffer(new string('x', 65516) + impreso);
            larga.Cerrar();

            // Act
            PaginaSalida delante = PaginadorSalida.Leer(salida, 0, 64 * 1024, isFinalizada: true, isComoTerminal: true);
            PaginaSalida dentro = PaginadorSalida.Leer(salida, 2 + 4 + 6 + 5, 64 * 1024, isFinalizada: true, isComoTerminal: true);
            PaginaSalida primera = PaginadorSalida.Leer(larga, 0, 64 * 1024, isFinalizada: true, isComoTerminal: true);
            PaginaSalida segunda = PaginadorSalida.Leer(larga, primera.Siguiente, 64 * 1024, isFinalizada: true, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = delante.Texto.Should().Be("A:");
                _ = dentro.Texto.Should().Be(Secreto[6..] + "\nFIN\n");
                _ = primera.Siguiente.Should().Be(64 * 1024);
                _ = primera.Texto.Should().EndWith("xA:");
                _ = segunda.Texto.Should().Be(Secreto[9..] + "\nFIN\n");
            }
        }
    }
}

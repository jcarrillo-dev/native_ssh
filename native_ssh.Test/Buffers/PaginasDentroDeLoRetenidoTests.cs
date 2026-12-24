using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Buffers
{
    // Una página que empieza dentro de lo dudoso del final (lo que puede ser el principio de un secreto que la salida aún no
    // terminó), con una secuencia de terminal o un BEL en medio o detrás, no da nada de ello mientras la salida sigue; cuando se
    // completa, sale como la marca. Lo dudoso se mide desde el margen, no solo desde el principio de la página: pedida desde
    // dentro (un desdeByte que no es ningún siguienteByte), la página lo daba en claro.
    public sealed class PaginasDentroDeLoRetenidoTests
    {
        private const string Secreto = "Zq7Lp2Xw9Rk4Tn6M";

        private static byte[] Utf8(string texto) => Encoding.UTF8.GetBytes(texto);

        private static BufferSalida ConSecreto(string texto)
        {
            SecretosSesion sesion = new();
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            _ = sesion.Registrar(Utf8(Secreto));
            salida.Escribir(Utf8(texto));
            return salida;
        }

        // Lo impreso (el principio del secreto con una secuencia o un BEL en medio o detrás), el desdeByte de dentro y lo que
        // falta del secreto.
        public static TheoryData<string, long, string> Casos => new()
        {
            { "A:Zq7\u001b[31mLp2", 6, "Xw9Rk4Tn6M" },
            { "A:Zq7Lp2Xw9\u001b[0m", 3, "Rk4Tn6M" },
            { "A:Zq7L\u0007p2Xw9", 3, "Rk4Tn6M" },
        };

        [Theory]
        [MemberData(nameof(Casos))]
        public void PaginaPedidaDentroDeLoRetenido_NoDaNadaYAlCompletarseSaleLaMarca(string impreso, long desde, string resto)
        {
            // Arrange
            BufferSalida salida = ConSecreto(impreso);

            // Act
            PaginaSalida enCurso = PaginadorSalida.Leer(salida, desde, 64 * 1024, isFinalizada: false, isComoTerminal: true);
            salida.Escribir(Utf8(resto + " fin\n"));
            salida.Cerrar();
            PaginaSalida completa = PaginadorSalida.Leer(salida, desde, 64 * 1024, isFinalizada: true, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = enCurso.Texto.Should().BeEmpty();
                _ = enCurso.Siguiente.Should().BeLessThanOrEqualTo(2);
                _ = completa.Texto.Should().Be(TapadoSecretos.Marca + " fin\n");
            }
        }

        // Quien pagina (siguiendo siguienteByte mientras haya más) termina desde cualquier desdeByte con la salida en curso: una
        // página vacía que no avanza no dice que hay más, o un «while (hasMasSalida)» no acabaría mientras la salida no cambie.
        // - «aparicion»: lo dudoso medido desde el margen (el principio del segundo secreto, «Pm9R», con una secuencia detrás)
        //   empieza dentro de una aparición entera del primero, que lo deja en su final; la página pedida entre su principio y
        //   ese final sale vacía, y no puede decir que hay más.
        // - «utf8»: un carácter de dos bytes a medias al final, sin secretos (la página sin marcas).
        // - «utf8_con_marca»: lo mismo detrás de un secreto entero, que el búfer tapa (la página con marcas).
        [Theory]
        [InlineData("aparicion")]
        [InlineData("utf8")]
        [InlineData("utf8_con_marca")]
        public void PaginarDesdeCadaByteConLaSalidaEnCurso_TerminaSinPaginasVaciasQueDiganQueHayMas(string caso)
        {
            // Arrange
            SecretosSesion sesion = new();
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            byte[] impreso;
            if (caso == "aparicion")
            {
                _ = sesion.Registrar(Utf8("Kq7Wz3Pm"));
                _ = sesion.Registrar(Utf8("Pm9Rt4Lx"));
                impreso = Utf8("abcKq7Wz3Pm9\u001b[0mR");
            }
            else if (caso == "utf8")
                impreso = [.. Utf8("abc "), 0xC3];
            else
            {
                _ = sesion.Registrar(Utf8(Secreto));
                impreso = [.. Utf8("abc " + Secreto + " "), 0xC3];
            }

            salida.Escribir(impreso);
            List<string> mal = [];

            // Act
            for (long desde = 0; desde <= impreso.Length; desde++)
            {
                long pedido = desde;
                for (int vuelta = 0; ; vuelta++)
                {
                    PaginaSalida pagina = PaginadorSalida.Leer(salida, pedido, 64 * 1024, isFinalizada: false, isComoTerminal: true);
                    if (!pagina.HasMas)
                        break;
                    if (pagina.Siguiente <= pagina.Desde || vuelta > impreso.Length)
                    {
                        mal.Add($"desde {desde}: la página [{pagina.Desde}, {pagina.Siguiente}) con fin {pagina.Fin} y «{pagina.Texto}» dice que hay más sin avanzar");
                        break;
                    }

                    pedido = pagina.Siguiente;
                }
            }

            // Assert
            _ = mal.Should().BeEmpty();
        }

        // El control: pedida desde el principio, la página da lo de delante y se para en lo retenido; pedida desde ahí (su
        // siguienteByte), no da nada.
        [Fact]
        public void PaginaPedidaDesdeSuSiguiente_NoDaNadaDeLoRetenido()
        {
            // Arrange
            BufferSalida salida = ConSecreto("A:Zq7Lp2Xw9\u001b[0m");

            // Act
            PaginaSalida primera = PaginadorSalida.Leer(salida, 0, 64 * 1024, isFinalizada: false, isComoTerminal: true);
            PaginaSalida segunda = PaginadorSalida.Leer(salida, primera.Siguiente, 64 * 1024, isFinalizada: false, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = primera.Texto.Should().Be("A:");
                _ = primera.Siguiente.Should().Be(2);
                _ = segunda.Texto.Should().BeEmpty();
            }
        }
    }
}

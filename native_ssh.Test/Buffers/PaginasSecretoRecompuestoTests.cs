using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Buffers
{
    // Un secreto de la sesión que el programa imprime con una secuencia de terminal o un BEL en medio: en crudo no es ninguna de
    // sus formas, y la limpieza del ANSI de cada página (ConversorTexto.LimpiarAnsi) lo recompone al quitarla. Ninguna página lo
    // enseña: ni entero ni, cuando el borde de la página cae dentro, su principio (y la siguiente, su final). Leídas seguidas,
    // las páginas no pierden ni repiten nada y siempre avanzan.
    public sealed class PaginasSecretoRecompuestoTests
    {
        private const string Secreto = "Pq9Zt4Lm2Wx7";

        private static byte[] Utf8(string texto) => Encoding.UTF8.GetBytes(texto);

        // Una secuencia CSI, un BEL y una OSC, con la página como la ve el cliente (un CR suelto como en un terminal) y sin eso.
        public static TheoryData<string, bool> Separadores => new()
        {
            { "\u001b[0m", false },
            { "\u001b[0m", true },
            { "\u0007", false },
            { "\u0007", true },
            { "\u001b]0;titulo\u0007", false },
            { "\u001b]0;titulo\u0007", true },
        };

        // Un búfer de ssh_exec con la sesión y 'texto' escrito; el secreto, registrado antes (el búfer lo busca al escribir y no
        // lo ve, partido) o después (llega en claro).
        private static BufferSalida Buffer(string texto, bool isRegistradoAntes)
        {
            SecretosSesion sesion = new();
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            if (isRegistradoAntes)
                _ = sesion.Registrar(Utf8(Secreto));
            salida.Escribir(Utf8(texto));
            if (!isRegistradoAntes)
                _ = sesion.Registrar(Utf8(Secreto));
            return salida;
        }

        // El borde de la página de 64 bytes cae 2 bytes dentro de la segunda parte del secreto: la primera página acaba delante
        // de él y la segunda lo da como la marca.
        [Theory]
        [MemberData(nameof(Separadores))]
        public void BordeDePaginaDentroDeUnSecretoPartido_LaPrimeraAcabaDelanteYLaSegundaDaLaMarca(string separador, bool isComoTerminal)
        {
            foreach (bool isRegistradoAntes in new[] { false, true })
            {
                // Arrange
                int relleno = 56 - Utf8(separador).Length;
                BufferSalida salida = Buffer(new string('x', relleno) + Secreto[..6] + separador + Secreto[6..] + " fin\n", isRegistradoAntes);
                salida.Cerrar();

                // Act
                PaginaSalida primera = PaginadorSalida.Leer(salida, 0, 64, isFinalizada: true, isComoTerminal);
                PaginaSalida segunda = PaginadorSalida.Leer(salida, primera.Siguiente, 64, isFinalizada: true, isComoTerminal);

                // Assert
                using (new AssertionScope($"registrado {(isRegistradoAntes ? "antes" : "después")}"))
                {
                    _ = primera.Texto.Should().Be(new string('x', relleno));
                    _ = primera.Siguiente.Should().Be(relleno);
                    _ = segunda.Texto.Should().Be(TapadoSecretos.Marca + " fin\n");
                    _ = segunda.HasMas.Should().BeFalse();
                    _ = CorteSinTrozoFuzzTests.Trozo(primera.Texto + segunda.Texto, [Secreto]).Should().BeNull();
                }
            }
        }

        // Entero dentro de una página, sale como la marca (con lo de en medio).
        [Theory]
        [MemberData(nameof(Separadores))]
        public void SecretoPartidoDentroDeLaPagina_SaleComoLaMarca(string separador, bool isComoTerminal)
        {
            // Arrange
            BufferSalida salida = Buffer("a " + Secreto[..6] + separador + Secreto[6..] + " b\n", isRegistradoAntes: false);
            salida.Cerrar();

            // Act
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 0, 4096, isFinalizada: true, isComoTerminal);

            // Assert
            _ = pagina.Texto.Should().Be("a " + TapadoSecretos.Marca + " b\n");
        }

        // Con la salida en curso, lo del final que puede ser el principio de un secreto partido no se da hasta saberlo (como lo
        // dudoso en crudo); terminada así, sale como la marca, como en crudo lo que el búfer retuvo y enmascara al cerrarse. El
        // secreto se registra después de escribir la salida: la página no sabe cuándo se registró, y tapa (el lado seguro). Antes
        // salía en claro («terminada, ese final es el de verdad»), también con el secreto registrado antes.
        [Fact]
        public void SalidaEnCursoQueAcabaEnElPrincipioDeUnSecretoPartido_NoSeDaHastaSaberloYTerminadaSaleComoLaMarca()
        {
            // Arrange
            BufferSalida salida = Buffer("abc " + Secreto[..6] + "\u001b[0m" + Secreto[6..9], isRegistradoAntes: false);

            // Act
            PaginaSalida enCurso = PaginadorSalida.Leer(salida, 0, 64, isFinalizada: false, isComoTerminal: true);
            salida.Cerrar();
            PaginaSalida terminada = PaginadorSalida.Leer(salida, 0, 64, isFinalizada: true, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = enCurso.Texto.Should().Be("abc ");
                _ = enCurso.Siguiente.Should().Be(4);
                _ = enCurso.HasMas.Should().BeFalse("lo dudoso del final se retiene, como lo retenido del búfer");
                _ = terminada.Texto.Should().Be("abc " + TapadoSecretos.Marca, "terminada, lo que al final puede ser el principio de un secreto sale como la marca");
            }
        }

        // Partido en el principio de la página y más largo que ella (en crudo, con la secuencia de en medio): la página llega
        // hasta su final y sale como la marca; la siguiente empieza detrás. Si la página acabara dentro, la siguiente empezaría
        // más lejos de su principio que el margen de delante y enseñaría su final.
        [Fact]
        public void SecretoPartidoEnElPrincipioYMasLargoQueLaPagina_LaPaginaLlegaHastaSuFinal()
        {
            // Arrange: 30 + 11 + 30 bytes en crudo, páginas de 64.
            const string Largo = "TOK_SEC_BloqueSecreto00_BloqueSecreto01_BloqueSecreto02_FIN!";
            string partido = Largo[..30] + "\u001b]0;titulo\u0007" + Largo[30..];
            SecretosSesion sesion = new();
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            salida.Escribir(Utf8(partido + " fin\n"));
            _ = sesion.Registrar(Utf8(Largo));
            salida.Cerrar();

            // Act
            PaginaSalida primera = PaginadorSalida.Leer(salida, 0, 64, isFinalizada: true, isComoTerminal: true);
            PaginaSalida segunda = PaginadorSalida.Leer(salida, primera.Siguiente, 64, isFinalizada: true, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = primera.Texto.Should().Be(TapadoSecretos.Marca);
                _ = primera.Siguiente.Should().Be(Utf8(partido).Length);
                _ = segunda.Texto.Should().Be(" fin\n");
                _ = CorteSinTrozoFuzzTests.Trozo(primera.Texto + segunda.Texto, [Largo]).Should().BeNull();
            }
        }

        // Pedida desde dentro de la secuencia que parte el secreto (con su principio dentro del margen de delante): la página
        // empieza con la marca. Limpia desde su principio, sin el margen, enseñaría el final del secreto.
        [Fact]
        public void PaginaPedidaDesdeDentroDeUnSecretoPartido_EmpiezaConLaMarca()
        {
            // Arrange: «abc » [0,4), el principio [4,10), la secuencia [10,14), el final [14,20), « fin» [20,25).
            BufferSalida salida = Buffer("abc " + Secreto[..6] + "\u001b[0m" + Secreto[6..] + " fin\n", isRegistradoAntes: false);
            salida.Cerrar();

            // Act
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 12, 64, isFinalizada: true, isComoTerminal: true);

            // Assert
            _ = pagina.Texto.Should().Be(TapadoSecretos.Marca + " fin\n");
        }

        // Pedida desde dentro de un secreto partido que pasa del final de la página: la página lo cubre entero (una marca) y llega
        // hasta su final; la siguiente empieza detrás.
        [Fact]
        public void PaginaPedidaDesdeDentroDeUnSecretoPartidoMasLargoQueElla_LlegaHastaSuFinal()
        {
            // Arrange: 30 + 4 + 30 bytes en crudo; la página pedida desde el byte 2, de 16.
            const string Largo = "TOK_SEC_BloqueSecreto00_BloqueSecreto01_BloqueSecreto02_FIN!";
            string partido = Largo[..30] + "\u001b[0m" + Largo[30..];
            SecretosSesion sesion = new();
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            salida.Escribir(Utf8(partido + " fin\n"));
            _ = sesion.Registrar(Utf8(Largo));
            salida.Cerrar();

            // Act
            PaginaSalida primera = PaginadorSalida.Leer(salida, 2, 16, isFinalizada: true, isComoTerminal: true);
            PaginaSalida segunda = PaginadorSalida.Leer(salida, primera.Siguiente, 16, isFinalizada: true, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = primera.Texto.Should().Be(TapadoSecretos.Marca);
                _ = primera.Siguiente.Should().Be(Utf8(partido).Length);
                _ = segunda.Texto.Should().Be(" fin\n");
            }
        }

        // Muchos seguidos, cada uno partido por un BEL: juntos son un tramo más largo que la página. Las páginas leídas seguidas
        // llegan hasta el final (la que da entero ese tramo no se queda sin más) y ninguna deja ver un trozo.
        [Fact]
        public void SecretosPartidosSeguidosMasLargosQueLaPagina_LasPaginasLleganAlFinal()
        {
            // Arrange
            string uno = Secreto[..6] + "\u0007" + Secreto[6..];
            string texto = string.Concat(Enumerable.Repeat(uno, 12)) + " fin\n";
            BufferSalida salida = Buffer(texto, isRegistradoAntes: false);
            salida.Cerrar();

            // Act
            StringBuilder juntas = new();
            long desde = 0;
            PaginaSalida pagina;
            int paginas = 0;
            do
            {
                pagina = PaginadorSalida.Leer(salida, desde, 64, isFinalizada: true, isComoTerminal: true);
                _ = juntas.Append(pagina.Texto);
                desde = pagina.Siguiente;
            }
            while (pagina.HasMas && ++paginas < 1000);

            // Assert
            using (new AssertionScope())
            {
                _ = pagina.Siguiente.Should().Be(Utf8(texto).Length);
                _ = juntas.ToString().Should().EndWith(" fin\n");
                _ = CorteSinTrozoFuzzTests.Trozo(juntas.ToString(), [Secreto]).Should().BeNull();
            }
        }

        // Fuzz con semilla fija: salidas con secretos enteros o partidos en dos o tres por secuencias de terminal o BEL, entre
        // relleno; páginas de tamaño al azar (de 64 a 200: el secreto partido más largo ocupa como mucho 80 bytes en crudo)
        // leídas seguidas desde 0. Ninguna deja un trozo de un secreto ni parte la marca, todas avanzan, y la última llega al
        // final de lo que se puede leer.
        [Fact]
        public void PaginasSeguidas_ConSecretosPartidosPorSecuencias_SinTrozoYAvanzando()
        {
            // Arrange
            string[][] familias =
            [
                ["s3cr3tsZ", "aX9kLm7Qa"],
                ["hunter2Q", "hunter2-prod-2024"],
                ["ClaveAdminA", "AlphaKey99"],
                ["TOK_SEC_BloqueSecreto00_BloqueSecreto01_BloqueSecreto02_FIN!"],
                ["clave€ñandú😀Q"],
            ];
            string[] separadores = ["\u001b[0m", "\u0007", "\u001b[1;31m", "\u001b]0;t\u0007"];
            const string Relleno = ".~#=%+,/ ";
            Random azar = new(20261210);
            List<string> fallos = [];

            // Act
            for (int it = 0; it < 1500; it++)
            {
                string[] familia = familias[azar.Next(familias.Length)];
                StringBuilder generado = new();
                for (int ficha = azar.Next(1, 20); ficha > 0; ficha--)
                {
                    if (azar.Next(100) >= 35)
                    {
                        _ = generado.Append(Relleno[azar.Next(Relleno.Length)], azar.Next(1, 40));
                        continue;
                    }

                    // Un secreto entero o partido por los separadores, en puntos que no parten un carácter.
                    string secreto = familia[azar.Next(familia.Length)];
                    int[] cortes = [.. Enumerable.Range(1, secreto.Length - 1).Where(i => !char.IsLowSurrogate(secreto[i])).OrderBy(_ => azar.Next()).Take(azar.Next(0, 3)).Order()];
                    int hecho = 0;
                    foreach (int corte in cortes)
                    {
                        _ = generado.Append(secreto[hecho..corte]).Append(separadores[azar.Next(separadores.Length)]);
                        hecho = corte;
                    }

                    _ = generado.Append(secreto[hecho..]);
                }

                string texto = generado.ToString();
                SecretosSesion sesion = new();
                BufferSalida salida = new(1024 * 1024, TimeProvider.System);
                salida.UsarSecretosSesion(sesion);
                salida.Escribir(Utf8(texto));
                foreach (string secreto in familia)
                    _ = sesion.Registrar(Utf8(secreto));
                bool isTerminada = azar.Next(3) != 0;
                if (isTerminada)
                    salida.Cerrar();
                bool isComoTerminal = azar.Next(2) == 0;
                int maxBytes = azar.Next(64, 201);

                long desde = 0;
                PaginaSalida pagina = default;
                for (int n = 0; n < 100_000; n++)
                {
                    pagina = PaginadorSalida.Leer(salida, desde, maxBytes, isFinalizada: isTerminada, isComoTerminal);
                    string? trozo = CorteSinTrozoFuzzTests.Trozo(pagina.Texto, familia);
                    if (trozo is not null || CorteSinTrozoFuzzTests.IsMarcaPartida(pagina.Texto))
                        fallos.Add($"it={it} max={maxBytes} terminal={isComoTerminal} desde={desde} trozo «{trozo}» en «{pagina.Texto}» de «{texto}»");
                    if (!pagina.HasMas)
                        break;
                    if (pagina.Siguiente <= desde)
                    {
                        fallos.Add($"it={it} max={maxBytes} sin avanzar en {desde} de «{texto}»");
                        break;
                    }

                    desde = pagina.Siguiente;
                }

                if (isTerminada && pagina.Siguiente != Utf8(texto).Length)
                    fallos.Add($"it={it} max={maxBytes} la última acaba en {pagina.Siguiente} de {Utf8(texto).Length}: «{texto}»");
            }

            // Assert
            _ = fallos.Should().BeEmpty($"de 1500 iteraciones, {fallos.Count} fallaron; las primeras:\n{string.Join('\n', fallos.Take(6))}");
        }

        // Terminada la salida, lo que al final puede ser el principio de un secreto sale como la marca: en crudo, con un color o
        // con un BEL detrás de su primer byte, registrado el secreto antes o después, y también si es de 1 o 2 bytes. Es el texto
        // que da el búfer en crudo con el secreto registrado antes, que al cerrarse enmascara lo que retuvo (el lado seguro).
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(6)]
        public void SalidaTerminadaQueAcabaEnElPrincipioDeUnSecreto_SaleComoLaMarca(int largo)
        {
            // Arrange
            string principio = Secreto[..largo];
            string[] impresos = [principio, principio[..1] + "\u001b[31m" + principio[1..], principio[..1] + "\u0007" + principio[1..]];
            bool[] registros = [true, false];
            List<string> mal = [];

            // Act
            foreach (string impreso in impresos)
                foreach (bool isRegistradoAntes in registros)
                {
                    BufferSalida salida = Buffer("A:" + impreso, isRegistradoAntes);
                    salida.Cerrar();
                    PaginaSalida pagina = PaginadorSalida.Leer(salida, 0, 4096, isFinalizada: true, isComoTerminal: true);
                    string visto = impreso.Replace("\u001b", "\\e", StringComparison.Ordinal).Replace("\u0007", "\\a", StringComparison.Ordinal);
                    if (pagina.Texto != "A:" + TapadoSecretos.Marca || pagina.HasMas)
                        mal.Add($"«{visto}», registrado {(isRegistradoAntes ? "antes" : "después")}: «{pagina.Texto}»{(pagina.HasMas ? " y hay más" : string.Empty)}");
                }

            // Assert
            _ = mal.Should().BeEmpty();
        }

        // Una página pedida dentro de ese principio, con la salida terminada: lo ve desde el margen y lo da como la marca, no su
        // resto en claro.
        [Theory]
        [InlineData("\u001b[31m", 2 + 3 + 5)]
        [InlineData("\u0007", 2 + 3 + 1)]
        [InlineData("", 2 + 3)]
        public void PaginaPedidaDentroDelPrincipioDeUnSecreto_ConLaSalidaTerminada_SaleComoLaMarca(string separador, int desde)
        {
            // Arrange
            bool[] registros = [true, false];
            List<string> mal = [];

            // Act
            foreach (bool isRegistradoAntes in registros)
            {
                BufferSalida salida = Buffer("A:" + Secreto[..3] + separador + Secreto[3..6], isRegistradoAntes);
                salida.Cerrar();
                PaginaSalida pagina = PaginadorSalida.Leer(salida, desde, 4096, isFinalizada: true, isComoTerminal: true);
                if (pagina.Texto != TapadoSecretos.Marca)
                    mal.Add($"registrado {(isRegistradoAntes ? "antes" : "después")}: «{pagina.Texto}»");
            }

            // Assert
            _ = mal.Should().BeEmpty();
        }
    }
}

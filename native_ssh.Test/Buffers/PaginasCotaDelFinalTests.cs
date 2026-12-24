using System.Globalization;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Buffers
{
    // Ninguna página pasa del final de lo que se puede leer: ni la primera tras un descarte del búfer cuando lo que queda tras
    // el punto del descarte no llega a lo que se mira hacia atrás (un tope por debajo del margen más MiradaSecuencias), ni una
    // pedida con un desdeByte más allá del final. Su principio y su siguiente (lo que se anota como dado) quedan en el final, y
    // lo que llegue después se da desde ahí.
    public sealed class PaginasCotaDelFinalTests
    {
        private const string Secreto = "Zq8mK3vR7tLp";

        private static byte[] Utf8(string texto) => Encoding.UTF8.GetBytes(texto);

        private static long Final(BufferSalida salida) => salida.Leer(0, []).Fin;

        // El búfer con el secreto en su sesión, y lo que se mira hacia atrás con él (el margen más MiradaSecuencias).
        private static (BufferSalida Salida, int Atras) ConSecreto(int capacidad)
        {
            SecretosSesion sesion = new();
            BufferSalida salida = new(capacidad, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            _ = sesion.Registrar(Utf8(Secreto));
            return (salida, sesion.MaxBytes - 1 + PaginadorSalida.MiradaSecuencias);
        }

        private static int Atras()
        {
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Utf8(Secreto));
            return sesion.MaxBytes - 1 + PaginadorSalida.MiradaSecuencias;
        }

        // El tope: 1 byte, 1000 y uno menos que lo que se mira hacia atrás (0); con la salida terminada y en curso. Se suelta el
        // primer segmento y lo que queda tras él no llega a lo que se mira hacia atrás: la página no tiene nada que dar, y su
        // principio y su siguiente son el final, no el punto del descarte más lo que se mira hacia atrás.
        [Theory]
        [InlineData(1, true)]
        [InlineData(1, false)]
        [InlineData(1000, true)]
        [InlineData(1000, false)]
        [InlineData(0, true)]
        [InlineData(0, false)]
        public void DescarteConMenosDetrasQueLaMirada_LaPaginaNoPasaDelFinal(int tope, bool isTerminada)
        {
            // Arrange
            int atras = Atras();
            int capacidad = tope > 0 ? tope : atras - 1;
            int quedan = Math.Min(capacidad + 100, atras - 1);
            (BufferSalida salida, _) = ConSecreto(capacidad);
            salida.Escribir(Utf8(new string('x', BufferSalida.TamanoSegmento + quedan)));
            if (isTerminada)
                salida.Cerrar();
            long final = Final(salida);

            // Act
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 0, 4096, isTerminada, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = final.Should().Be(BufferSalida.TamanoSegmento + quedan);
                _ = pagina.HasDatosDescartados.Should().BeTrue();
                _ = pagina.Texto.Should().BeEmpty();
                _ = pagina.Desde.Should().Be(final);
                _ = pagina.Siguiente.Should().Be(final);
                _ = pagina.Fin.Should().BeLessThanOrEqualTo(final);
            }
        }

        // Lo que llega después de esa página se da desde lo que se mira hacia atrás tras el punto del descarte: lo de antes solo
        // sirve para mirar atrás y cuenta como descartado (lo que llegó entre el final de entonces y ese punto, también). Ni
        // se da nada de ello ni se salta más.
        [Fact]
        public void TrasLaPaginaDelFinal_LoQueLlegaDespuesSeDaDesdeLaMirada()
        {
            // Arrange: con el tope de 1000 quedan 1100 'x' tras el punto del descarte; después llegan tantas 'y' como lo que se
            // mira hacia atrás, sin otro descarte.
            (BufferSalida salida, int atras) = ConSecreto(1000);
            salida.Escribir(Utf8(new string('x', BufferSalida.TamanoSegmento + 1100)));
            PaginaSalida primera = PaginadorSalida.Leer(salida, 0, 4096, isFinalizada: false, isComoTerminal: true);
            salida.Escribir(Utf8(new string('y', atras)));
            salida.Cerrar();

            // Act
            PaginaSalida segunda = PaginadorSalida.Leer(salida, primera.Siguiente, 64 * 1024, isFinalizada: true, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = primera.Siguiente.Should().Be(BufferSalida.TamanoSegmento + 1100);
                _ = segunda.HasDatosDescartados.Should().BeTrue();
                _ = segunda.Desde.Should().Be(BufferSalida.TamanoSegmento + atras);
                _ = segunda.Texto.Should().Be(new string('y', 1100));
                _ = segunda.Siguiente.Should().Be(Final(salida));
            }
        }

        // Un desdeByte más allá del final, con secretos en la sesión y sin ellos, da la página vacía del final: no una que
        // empieza y sigue más allá (lo que se anotaba como dado saltaba lo que llegara hasta ahí).
        [Theory]
        [InlineData(true, 6)]
        [InlineData(true, 1_000_000)]
        [InlineData(true, long.MaxValue)]
        [InlineData(false, 6)]
        [InlineData(false, 1_000_000)]
        [InlineData(false, long.MaxValue)]
        public void DesdeMasAllaDelFinal_DaLaPaginaVaciaDelFinal(bool isConSecretos, long desde)
        {
            // Arrange: «hola\n», 5 bytes, en curso.
            BufferSalida salida = isConSecretos ? ConSecreto(1024 * 1024).Salida : new(1024 * 1024, TimeProvider.System);
            salida.Escribir(Utf8("hola\n"));

            // Act
            PaginaSalida pagina = PaginadorSalida.Leer(salida, desde, 4096, isFinalizada: false, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = pagina.Texto.Should().BeEmpty();
                _ = pagina.Desde.Should().Be(5);
                _ = pagina.Siguiente.Should().Be(5);
                _ = pagina.Fin.Should().Be(5);
                _ = pagina.HasMas.Should().BeFalse();
            }
        }

        // Al azar (semilla fija): topes de 1 byte a tres segmentos; salidas de hasta cuatro segmentos con y sin el secreto
        // (entero o partido por un código de color), terminadas o no, con secretos en la sesión o sin ellos; y principios
        // pedidos en 0, en el final, más allá (hasta dos miradas) o en cualquier punto. Ninguna página empieza ni sigue más
        // allá del final, ni da un final más allá del de lo leído.
        [Fact]
        public void AlAzar_NingunaPaginaPasaDelFinal()
        {
            // Arrange
            Random azar = new(20261211);
            int atras = Atras();
            List<string> fallos = [];

            for (int caso = 0; caso < 400; caso++)
            {
                int capacidad = azar.Next(1, (3 * BufferSalida.TamanoSegmento) + 1);
                bool isConSecretos = azar.Next(4) != 0;
                bool isTerminada = azar.Next(2) == 0;
                BufferSalida salida = isConSecretos ? ConSecreto(capacidad).Salida : new(capacidad, TimeProvider.System);
                StringBuilder texto = new();
                int largo = azar.Next(0, (4 * BufferSalida.TamanoSegmento) + 1);
                while (texto.Length < largo)
                    _ = azar.Next(6) switch
                    {
                        0 => texto.Append(Secreto),
                        1 => texto.Append(Secreto[..5]).Append("\u001b[01;31m\u001b[K").Append(Secreto[5..]),
                        _ => texto.Append('x', azar.Next(1, 2000)),
                    };

                salida.Escribir(Utf8(texto.ToString()));
                if (isTerminada)
                    salida.Cerrar();
                long final = Final(salida);
                long desde = azar.Next(4) switch
                {
                    0 => 0,
                    1 => final,
                    2 => final + azar.Next(1, (2 * atras) + 1),
                    _ => azar.NextInt64(0, final + 1),
                };
                int maxBytes = azar.Next(4, (64 * 1024) + 1);

                // Act
                PaginaSalida pagina = PaginadorSalida.Leer(salida, desde, maxBytes, isTerminada, isComoTerminal: azar.Next(2) == 0);

                if (pagina.Desde > final || pagina.Siguiente > final || pagina.Fin > final || pagina.Desde > pagina.Siguiente)
                    fallos.Add(string.Create(CultureInfo.InvariantCulture, $"caso {caso}: tope {capacidad}, secretos {isConSecretos}, terminada {isTerminada}, {largo} bytes, final {final}, desde {desde}: página [{pagina.Desde}, {pagina.Siguiente}) con fin {pagina.Fin}"));
            }

            // Assert
            _ = fallos.Should().BeEmpty();
        }
    }
}

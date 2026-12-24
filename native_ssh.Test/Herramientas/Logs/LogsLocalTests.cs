using System.Text;
using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Logs
{
    // guardarLocal de pm2: las cabeceras '==> «archivo» <==' se cuentan al escribir el archivo local, sin releerlo (hasta
    // 64 MiB) después. Cuentan las líneas guardadas que son exactamente una cabecera de esos archivos, aunque lleguen
    // partidas entre escrituras o el archivo se corte.
    public sealed class LogsLocalTests
    {
        private static readonly string[] Archivos = ["web-out.log", "web-error.log"];
        private const string Contenido = "==> «web-out.log» <==\nsalida uno\n==> «web-out.log» <==x\n==> «otro-out.log» <==\n==> «web-error.log» <==\nfallo\n";

        private static HerramientasSsh.TopeLogLocal Escribir(string contenido, long tope, int trozo)
        {
            HerramientasSsh.TopeLogLocal flujo = new(new MemoryStream(), tope, Archivos);
            byte[] bytes = Encoding.UTF8.GetBytes(contenido);
            for (int i = 0; i < bytes.Length; i += trozo)
                flujo.Write(bytes.AsSpan(i, Math.Min(trozo, bytes.Length - i)));
            return flujo;
        }

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(7)]
        [InlineData(4096)]
        public void Cabeceras_SeCuentanAlEscribir_AunquePartidasEntreEscrituras(int trozo)
        {
            // Act
            HerramientasSsh.TopeLogLocal flujo = Escribir(Contenido, long.MaxValue, trozo);

            // Assert: la de 'otro-out.log' no es de estos archivos y la que lleva 'x' detrás no es exacta.
            _ = flujo.Cabeceras.Should().Be(2);
            _ = flujo.Lineas.Should().Be(6);
        }

        // Una línea más larga que la cabecera más larga deja de compararse; la siguiente vuelve a contar.
        [Theory]
        [InlineData(1)]
        [InlineData(4096)]
        public void Cabeceras_TrasUnaLineaLarga_SeVuelvenACompararLasLineas(int trozo)
        {
            // Act
            HerramientasSsh.TopeLogLocal flujo = Escribir(new string('X', 40) + "\n==> «web-out.log» <==\nfin\n", long.MaxValue, trozo);

            // Assert
            _ = flujo.Cabeceras.Should().Be(1);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(4096)]
        public void Cabeceras_ConElArchivoCortado_SoloLasGuardadas(int trozo)
        {
            // Arrange: se corta en mitad de la cabecera de 'web-error.log'.
            int tope = Encoding.UTF8.GetByteCount(Contenido[..Contenido.IndexOf("==> «web-error.log»", StringComparison.Ordinal)]) + 8;

            // Act
            HerramientasSsh.TopeLogLocal flujo = Escribir(Contenido, tope, trozo);

            // Assert
            _ = flujo.IsCortado.Should().BeTrue();
            _ = flujo.Cabeceras.Should().Be(1);
        }

        [Fact]
        public void Cabeceras_UltimaLineaSinSalto_Cuenta()
        {
            // Act: cortado justo tras la cabecera, sin el '\n' (como la última línea sin salto de Lineas).
            HerramientasSsh.TopeLogLocal flujo = Escribir("salida\n==> «web-error.log» <==", long.MaxValue, 5);

            // Assert
            _ = flujo.Cabeceras.Should().Be(1);
            _ = flujo.Lineas.Should().Be(2);
        }

        // Con la marca de las cabeceras (MarcaCabeceraPm2), corte a corte: lo que cuenta para el tope es lo que queda en el
        // archivo cuando se quitan las marcas, y en él nunca queda una marca a medias.
        [Theory]
        [InlineData(1)]
        [InlineData(7)]
        [InlineData(4096)]
        public void ConMarca_ElTopeCuentaSinMarcasYNuncaQuedaUnaAMedias(int trozo)
        {
            // Arrange
            const string Marca = " ns0123456789abcdef0123456789abcdef";
            string contenido = $"==> «web-out.log» <=={Marca}\nsalida uno\n==> «web-error.log» <=={Marca}\nfallo\n";
            byte[] bytes = Encoding.UTF8.GetBytes(contenido);
            int sinMarcas = Encoding.UTF8.GetByteCount(contenido.Replace(Marca, string.Empty, StringComparison.Ordinal));

            for (int tope = 0; tope <= sinMarcas; tope++)
            {
                // Act
                using MemoryStream destino = new();
                HerramientasSsh.TopeLogLocal flujo = new(destino, tope, Archivos, Marca);
                for (int i = 0; i < bytes.Length; i += trozo)
                    flujo.Write(bytes.AsSpan(i, Math.Min(trozo, bytes.Length - i)));
                // Latin1: un carácter por byte, también con el corte en mitad de una «.
                string limpio = Encoding.Latin1.GetString(destino.ToArray()).Replace(Marca, string.Empty, StringComparison.Ordinal);

                // Assert
                _ = limpio.Should().NotContain(" ns", $"tope {tope}: ninguna marca a medias");
                _ = flujo.Escritos.Should().Be(limpio.Length, $"tope {tope}: cuenta lo que queda sin las marcas");
                _ = flujo.Escritos.Should().Be(tope, $"tope {tope}");
                _ = flujo.IsCortado.Should().Be(tope < sinMarcas, $"tope {tope}");
            }
        }

        [Fact]
        public void Cabeceras_SinArchivosDePm2_Cero()
        {
            // Act
            HerramientasSsh.TopeLogLocal flujo = new(new MemoryStream(), long.MaxValue, []);
            flujo.Write(Encoding.UTF8.GetBytes(Contenido));

            // Assert
            _ = flujo.Cabeceras.Should().Be(0);
        }
    }
}

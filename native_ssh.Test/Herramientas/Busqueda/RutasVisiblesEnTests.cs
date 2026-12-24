using System.Text;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Salida;

namespace NativeSsh.Test.Herramientas.Busqueda
{
    // RutasVisiblesEn escapa en el texto de un script la ruta y su directorio, tal cual o como los deja la limpieza de la salida
    // del terminal (LimpiarAnsi). Con un control en un directorio de la ruta, la forma limpia del directorio es parte de lo que
    // ya se había sustituido por la ruta visible, y se volvía a sustituir: el control salía dos veces (\u0007\u0007). Con un
    // directorio que la limpieza deja en '/', cada barra del texto pasaba a ser el directorio visible.
    public sealed class RutasVisiblesEnTests
    {
        private static string Limpia(string texto)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(texto);
            return Encoding.UTF8.GetString(bytes, 0, ConversorTexto.LimpiarAnsi(bytes));
        }

        [Theory]
        [InlineData("/srv/d\u0007/f.txt", false)]
        [InlineData("/srv/d\u0007/f.txt", true)]
        [InlineData("/srv/d\u001b[0m/f.txt", false)]
        [InlineData("/srv/d\u001b[0m/f.txt", true)]
        public void ControlEnElDirectorio_LaRutaSaleUnaVezEscapada(string ruta, bool isLimpia)
        {
            // Arrange
            string enTexto = isLimpia ? Limpia(ruta) : ruta;
            string texto = $"Error: no se pudo escribir {enTexto}\n";

            // Act
            string visible = HerramientasSsh.RutasVisiblesEn(texto, ruta);

            // Assert
            _ = visible.Should().Be($"Error: no se pudo escribir {HerramientasSsh.RutaVisible(ruta)}\n");
        }

        [Fact]
        public void DirectorioQueLaLimpiezaDejaEnLaRaiz_NoTocaLasDemasBarras()
        {
            // Arrange
            string ruta = "/\u001b[0m/f.txt";
            string texto = $"Error: no se pudo escribir {Limpia(ruta)}: la copia de /tmp/otra/x sigue ahí\n";

            // Act
            string visible = HerramientasSsh.RutasVisiblesEn(texto, ruta);

            // Assert
            _ = visible.Should().Be($"Error: no se pudo escribir {HerramientasSsh.RutaVisible(ruta)}: la copia de /tmp/otra/x sigue ahí\n");
        }

        [Fact]
        public void DirectorioYRutaConControl_CadaUnoSaleUnaVezEscapado()
        {
            // Arrange
            string ruta = "/srv/d\u0007/f.txt";
            string directorio = "/srv/d\u0007";
            string texto = $"Error: sin permiso en {directorio}; no se escribió {ruta}\n";

            // Act
            string visible = HerramientasSsh.RutasVisiblesEn(texto, ruta);

            // Assert
            _ = visible.Should().Be($"Error: sin permiso en {HerramientasSsh.RutaVisible(directorio)}; no se escribió {HerramientasSsh.RutaVisible(ruta)}\n");
        }
    }
}

using System.Linq;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Busqueda
{
    // El aviso de rg tras un binario cuando la búsqueda llega a su límite (salidas fabricadas): ni el límite de coincidencias
    // ni una salida con justo las líneas del tope de head lo hacen desaparecer.
    public sealed class AvisoRgEnElLimiteTests
    {
        private const string Aviso = ": WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 7)";

        private static string Interpretar(string salida, int limite, string nombreModo, long tope = 0) =>
            HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, MarcasLecturaFalsas.MotorPrueba + "rg\n" + salida, string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", "/srv", limite, Enum.Parse<HerramientasSsh.ModoBusquedaEnum>(nombreModo), tope: tope);

        [Theory]
        [InlineData("Lineas")]
        [InlineData("Contexto")]
        public void AvisoTrasElLimite_SaleConElAvisoDeLimite(string modo)
        {
            // Arrange: límite 1; la segunda coincidencia (de /srv/b) pasa del límite, y el aviso de /srv/b va detrás.
            string salida = "/srv/a\u00001:ERROR\n/srv/b\u00001:ERROR\n/srv/b" + Aviso + "\n";

            // Act
            string texto = Interpretar(salida, 1, modo);

            // Assert
            _ = texto.Should().Contain("/srv/a:1:ERROR\n").And.NotContain("/srv/b:1:ERROR")
                .And.Contain("/srv/b" + Aviso + "\n").And.Contain("[Límite alcanzado: se muestran 1 coincidencias.");
        }

        [Fact]
        public void AvisoEnLaUltimaLineaDelTope_SinCorteDeHead_Sale()
        {
            // Arrange: límite 2 (tope 3): dos coincidencias y el aviso, justo 3 líneas; head no cortó nada.
            long tope = HerramientasSsh.TopeLineas(2, 0, isContar: false);
            string salida = "/srv/a\u00001:ERROR\n/srv/b\u00001:ERROR\n/srv/b" + Aviso + "\n";

            // Act
            string texto = Interpretar(salida, 2, "Lineas", tope);

            // Assert
            _ = texto.Should().Contain("/srv/b" + Aviso + "\n");
        }

        // Con varios archivos así, el aviso de cada uno queda pegado a la ruta del registro siguiente. El del último sale en su línea: es de
        // la ruta que va detrás del aviso anterior.
        [Theory]
        [InlineData("Lineas")]
        [InlineData("Contexto")]
        public void VariosArchivosConAviso_ElDelUltimoSale(string modo)
        {
            // Arrange
            string salida = string.Concat(((string[])["a", "b", "c"]).Select(n => $"/srv/{n}\u00001:ERROR {n}\n/srv/{n}{Aviso}\n"));

            // Act
            string texto = Interpretar(salida, 50, modo);

            // Assert
            _ = texto.Should().StartWith("/srv/a:1:ERROR a\n").And.Contain("/srv/b\":1:ERROR b\n").And.Contain("/srv/c\":1:ERROR c\n").And.Contain($"\n/srv/c{Aviso}\n").And.NotContain("Puede haber más");
        }

        // Un nombre puede llevar un aviso como el de rg, y saltos. El aviso del final es de la ruta entera del último registro o de lo que va
        // detrás de un aviso exacto y su salto. Si no, no se separa ni sale en una línea: puede ser el trozo de un nombre.
        [Theory]
        [InlineData("/srv/a" + Aviso + "\n/srv/b", "/srv/a" + Aviso + "\n/srv/b", true)]
        [InlineData("/srv/a" + Aviso + "\n/srv/b", "/srv/b", true)]
        [InlineData("/srv/a" + Aviso + "\n/srv/b", "b", false)]
        [InlineData("/srv/a" + Aviso + "\n/srv/b", "/srv/a", false)]
        [InlineData("/srv/a" + Aviso + "/srv/b", "/srv/b", false)]
        [InlineData("/srv/a" + Aviso + "x/srv/b", "/srv/b", false)]
        [InlineData("/srv/a" + Aviso + " \n/srv/b", "/srv/b", false)]
        [InlineData("/srv/a: WARNING\n/srv/b", "/srv/b", false)]
        [InlineData("/srv/a\n/srv/b", "/srv/b", false)]
        public void AvisoDelFinal_SoloDelArchivoDelUltimoRegistro(string registro, string ruta, bool isSuyo)
        {
            foreach (string modo in (string[])["Lineas", "Contexto"])
            {
                // Act
                string texto = Interpretar($"{registro}\u00001:ERROR uno\n{ruta}{Aviso}\n", 50, modo);

                // Assert
                _ = texto.Contains("Puede haber más coincidencias de las 1 que se muestran", StringComparison.Ordinal).Should().Be(!isSuyo, texto);
                _ = texto.Contains((ruta.Contains('\n') ? "\\n/srv/b\"" : $"\n{ruta}") + Aviso + "\n", StringComparison.Ordinal).Should().Be(isSuyo, texto);
            }
        }

        // Lo que va detrás de la ruta del último registro solo es el aviso de rg si está entero y sin nada más: cortado o con otra cosa en su
        // sitio es el trozo de un nombre, y no se enseña.
        [Theory]
        [InlineData(": WARNING: stopped searching binary file after match")]
        [InlineData(": WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 7")]
        [InlineData(": WARNING: stopped searching binary file after match (found \"\\0\" byte around offset )")]
        [InlineData(": WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 7x)")]
        [InlineData(Aviso + ".log")]
        public void AvisoDelFinalSinSerElDeRg_NoSale(string aviso)
        {
            foreach (string modo in (string[])["Lineas", "Contexto"])
            {
                // Act
                string texto = Interpretar($"/srv/a\u00001:ERROR uno\n/srv/a{aviso}\n", 50, modo);

                // Assert
                _ = texto.Should().StartWith("/srv/a:1:ERROR uno\n").And.Contain("Puede haber más coincidencias de las 1 que se muestran").And.NotContain("stopped searching");
            }
        }

        // El aviso no da como causa el tope de líneas cuando no se llegó a él (un final que no es una
        // coincidencia completa), y con el tope pasado por avisos de rg los nombra.
        [Theory]
        [InlineData("Lineas")]
        [InlineData("Contexto")]
        public void AvisoDeLimite_DiceSuCausa(string modo)
        {
            // Arrange
            long tope = HerramientasSsh.TopeLineas(4, modo == "Contexto" ? 1 : 0, isContar: false);
            string avisos = string.Concat(Enumerable.Range(0, (int)tope).Select(i => $"/srv/bin{i}" + Aviso + "\n"));

            // Act
            string cola = Interpretar("/srv/a\u00001:ERROR\nbasura-sin-nul", 4, modo, tope);
            string conAvisos = Interpretar("/srv/a\u00001:ERROR\n" + avisos, 4, modo, tope);

            // Assert
            _ = cola.Should().Contain("no es una coincidencia completa").And.NotContain("tope de líneas");
            _ = conAvisos.Should().Contain("tope de líneas").And.Contain("avisos de rg");
        }

        [Fact]
        public void SalidaConMasLineasQueElTope_DaElAvisoDeLimite()
        {
            // Arrange: límite 2 (tope 3) y 4 líneas: head pudo cortar el resto.
            long tope = HerramientasSsh.TopeLineas(2, 0, isContar: false);
            string salida = "/srv/a\u00001:ERROR\n/srv/b\u00001:ERROR\n/srv/c\u00001:x\n/srv/d\u00001:x\n";

            // Act
            string texto = Interpretar(salida, 50, "Lineas", tope);

            // Assert
            _ = texto.Should().Contain("[Puede haber más coincidencias de las 4 que se muestran:");
        }

        [Theory]
        [InlineData(0)]
        [InlineData(2)]
        public void Comando_HeadDejaPasarUnaLineaMasQueElTope(int contexto)
        {
            // Arrange
            long tope = HerramientasSsh.TopeLineas(50, contexto, isContar: false);

            // Act
            string comando = HerramientasSsh.ConstruirComandoBusqueda(MarcasLecturaFalsas.IdPrueba, "ERROR", "/srv", null, 50, contexto: contexto);

            // Assert
            _ = comando.Should().Contain($"head -n {tope + 1}").And.NotContain($"head -n {tope}\n").And.NotContain($"head -n {tope} ");
        }
    }
}

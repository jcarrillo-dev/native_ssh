using FluentAssertions;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // El aviso 'ruta: WARNING: stopped searching binary file after match (found "\0" byte around offset N)'
    // que rg escribe tras las líneas de un archivo de texto con un byte NUL después de la coincidencia sale en su sitio en
    // los modos de líneas y de contexto (en contexto, al final), con la ruta escapada si hace falta.
    public sealed partial class MotoresBusquedaTests
    {
        private void CrearArchivoConNulTardio(string directorio)
        {
            string ruta = Path.Combine(_datos, directorio, "tarde.dat");
            _ = Directory.CreateDirectory(Path.GetDirectoryName(ruta)!);
            using FileStream archivo = File.Create(ruta);
            archivo.Write("ERROR uno\nsigue\n"u8);
            archivo.Write(System.Text.Encoding.ASCII.GetBytes(new string('a', 200000)));
            archivo.Write("\n\0x\n"u8);
        }

        [TheoryRequisito(RequisitoEnum.Rg)]
        [InlineData(0)]
        [InlineData(1)]
        public void AvisoDeRgTrasUnBinario_SaleEnLineasYEnContexto(int contexto)
        {
            // Arrange
            Instalar("rg");
            CrearArchivoConNulTardio("h1");

            // Act
            string texto = BuscarAnotado("h1", contexto);

            // Assert
            _ = texto.Should().Contain("\nh1/tarde.dat: WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 200017)\n");
            _ = texto.Should().StartWith("h1/tarde.dat:1:ERROR uno\n");
        }

        // Con varios archivos así, rg da un aviso detrás de las líneas de cada uno: el del último, que es lo último de la salida, sale en su
        // línea, y no se dice que a la salida le falte el final.
        [TheoryRequisito(RequisitoEnum.Rg)]
        [InlineData(0)]
        [InlineData(1)]
        public void AvisoDeRgEnVariosBinarios_ElDelUltimoSale(int contexto)
        {
            // Arrange
            Instalar("rg");
            foreach (string directorio in (string[])["h2/a", "h2/b", "h2/c"])
                CrearArchivoConNulTardio(directorio);

            // Act
            string texto = BuscarAnotado("h2", contexto);

            // Assert
            _ = texto.Should().MatchRegex("\nh2/[abc]/tarde\\.dat: WARNING: stopped searching binary file after match \\(found \"\\\\0\" byte around offset 200017\\)\n").And.NotContain("Puede haber más");
        }
    }
}

using FluentAssertions;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // Un directorio cuyo nombre es el aviso de rg tras un binario, un salto de línea y otra ruta bajo la
    // pedida, justo detrás del archivo 'p'. El aviso no se separa (solo cuando es lo último de la salida): el nombre sale
    // entero y escapado, nunca como una línea con la ruta de otro archivo, y la copia real de una salida guardada sigue
    // con su línea y su anotación. rg recorre en paralelo: se repite para cubrir varios órdenes.
    public sealed partial class MotoresBusquedaTests
    {
        private const string AvisoDeRgImitado = "p: WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 3)";

        [FactRequisito(RequisitoEnum.Rg)]
        public void AvisoDeRgImitadoPorUnDirectorio_ConLaRutaDeUnaSalidaGuardadaReal_NoLaSustituyeNiLaFalsifica()
        {
            // Arrange
            Instalar("rg");
            Escribir(Path.Combine("r4", "p"), "ERROR p");
            Escribir(Path.Combine("r4", AvisoDeRgImitado + "\nr4", "guardadas", IdDos + ".out"), "ERROR contenido falso");
            Escribir(Path.Combine("r4", "guardadas", IdDos + ".out"), "ERROR contenido real");
            string falso = "\"r4/p: WARNING: stopped searching binary file after match (found \\\"\\\\0\\\" byte around offset 3)\\nr4/guardadas/" + IdDos + ".out\"";

            for (int i = 0; i < 16; i++)
            {
                // Act
                string lineas = BuscarAnotado("r4");
                string contexto = BuscarAnotado("r4", contexto: 1);

                // Assert
                foreach (string texto in (string[])[lineas, contexto])
                {
                    string[] resultado = Array.FindAll(texto[..texto.IndexOf("\n\n", StringComparison.Ordinal)].Split('\n'), l => l != "--");
                    Array.Sort(resultado, StringComparer.Ordinal);
                    _ = resultado.Should().Equal($"{falso}:1:ERROR contenido falso", $"r4/guardadas/{IdDos}.out:1:ERROR contenido real", "r4/p:1:ERROR p");
                    _ = texto.Should().Contain($"\n{IdDos}.out: \"journalctl -u nginx --no-pager\"");
                }
            }
        }

        [FactRequisito(RequisitoEnum.Rg)]
        public void AvisoDeRgImitadoPorUnDirectorio_NoFabricaLineasConOtrasRutas()
        {
            // Arrange
            Instalar("rg");
            Escribir(Path.Combine("r2", "p"), "ERROR p");
            Escribir(Path.Combine("r2", AvisoDeRgImitado + "\nr2", "otro", "secreto.txt"), "ERROR falso");

            for (int i = 0; i < 12; i++)
            {
                // Act
                string lineas = BuscarAnotado("r2");
                string contexto = BuscarAnotado("r2", contexto: 1);

                // Assert
                foreach (string texto in (string[])[lineas, contexto])
                {
                    _ = texto.Split('\n').Should().NotContain(l => l.StartsWith("r2/otro/", StringComparison.Ordinal) || l.StartsWith("r2/p: WARNING", StringComparison.Ordinal));
                    _ = texto.Should().Contain("\"r2/p: WARNING: stopped searching binary file after match (found \\\"\\\\0\\\" byte around offset 3)\\nr2/otro/secreto.txt\":1:ERROR falso");
                }
            }
        }
    }
}

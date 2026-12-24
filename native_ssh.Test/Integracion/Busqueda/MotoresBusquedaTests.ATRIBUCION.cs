using FluentAssertions;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // En el modo de líneas los cuatro motores dan la ruta terminada en NUL, así que un nombre que imita una salida
    // guardada ('<id>.out:1:falso', 'a⏎<id>.out') no se queda con su comando y sale igual que en contexto (escapado si
    // lleva un salto de línea); un nombre normal sale como siempre. Con busybox, las rutas sin ':' ni saltos de línea van
    // en un solo grep por lote y las demás, en el bucle por archivo: la salida es la misma.
    public sealed partial class MotoresBusquedaTests
    {
        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void Lineas_NombresQueImitanUnaSalidaGuardada_NoSeAnotanEnNingunMotor(string motor)
        {
            // Arrange
            Instalar(motor);
            string raiz = Path.Combine(_datos, "atr");
            Escribir(Path.Combine("atr", IdUno + ".out:1:falso"), "ERROR plantado");
            Escribir(Path.Combine("atr", "a\n" + IdUno + ".out"), "ERROR con salto");
            Escribir(Path.Combine("atr", "normal.txt"), "ERROR normal");
            Escribir(Path.Combine("atr", IdDos + ".out"), "ERROR guardada");

            // Act
            string texto = BuscarAnotado(raiz);

            // Assert
            string[] lineas = texto[..texto.IndexOf("\n\n", StringComparison.Ordinal)].Split('\n');
            Array.Sort(lineas, StringComparer.Ordinal);
            _ = lineas.Should().Equal(
                $"\"{raiz}/a\\n{IdUno}.out\":1:ERROR con salto",
                $"{raiz}/{IdDos}.out:1:ERROR guardada",
                $"{raiz}/{IdUno}.out:1:falso:1:ERROR plantado",
                $"{raiz}/normal.txt:1:ERROR normal");
            _ = texto.Should().Contain($"\n{IdDos}.out: ").And.NotContain($"\n{IdUno}.out: ");
        }
    }
}

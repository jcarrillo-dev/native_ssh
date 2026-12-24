using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Transferencia;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // El temporal que escribe el canal de preparación de una escritura grande (un solo trozo): si el servidor da otro tamaño o
    // otro sha256 que el del contenido, no se coloca y el error lo dice. ComprobarSubidaDirecta es privado de HerramientasSsh:
    // se llama por reflexión, y si deja de existir la prueba lo dice.
    public sealed class SubidaDirectaTests
    {
        private const string Parcial = "/home/ana/.ns_subida_prueba";
        private static readonly byte[] Contenido = Encoding.UTF8.GetBytes("contenido de la subida directa\n");

        private static void Comprobar(HerramientasSsh.InformeScript informe)
        {
            MethodInfo comprobar = typeof(HerramientasSsh).GetMethod("ComprobarSubidaDirecta", BindingFlags.NonPublic | BindingFlags.Static) ?? throw new InvalidOperationException("HerramientasSsh ya no tiene ComprobarSubidaDirecta: esta prueba hay que llevarla a donde se compruebe ahora el temporal de la subida directa.");
            try
            {
                _ = comprobar.Invoke(null, [informe, new HuellaArchivo(Contenido.Length, SHA256.HashData(Contenido), 0, []), Parcial]);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                // Relanza la excepción del método, no la de la reflexión.
                throw ex.InnerException;
            }
        }

        [Fact]
        public void Sha256DistintoDelContenido_NoSeColocaYLoDice()
        {
            // Arrange
            byte[] otro = SHA256.HashData("otra cosa\n"u8);
            HerramientasSsh.InformeScript informe = new() { Suma = "sha256", Tamano = Contenido.Length, Sha256 = otro };

            // Act
            Action comprobar = () => Comprobar(informe);

            // Assert
            _ = comprobar.Should().Throw<NativeSshException>().Which.Message.Should().Be($"El sha256 del temporal subido ({Parcial}) no es el del contenido ('{Convert.ToHexStringLower(otro)}'): no llegó íntegro. No se ha colocado nada.");
        }

        [Fact]
        public void TamanoDistintoDelContenido_NoSeColocaYLoDice()
        {
            // Arrange
            HerramientasSsh.InformeScript informe = new() { Suma = "sha256", Tamano = 3, Sha256 = SHA256.HashData(Contenido) };

            // Act
            Action comprobar = () => Comprobar(informe);

            // Assert
            _ = comprobar.Should().Throw<NativeSshException>().Which.Message.Should().Be($"Para el temporal subido ({Parcial}) el servidor dio 3 bytes, y el contenido mide {Contenido.Length} bytes: no llegó entero. No se ha colocado nada.");
        }

        [Fact]
        public void TamanoYSha256DelContenido_SeAcepta()
        {
            // Arrange
            HerramientasSsh.InformeScript informe = new() { Suma = "sha256", Tamano = Contenido.Length, Sha256 = SHA256.HashData(Contenido) };

            // Act
            Action comprobar = () => Comprobar(informe);

            // Assert
            _ = comprobar.Should().NotThrow();
        }
    }
}

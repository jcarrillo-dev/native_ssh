using System.Reflection;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Transferencia;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // Lo que da un script de transferencia y native_ssh no entiende, citado en un error: el tamaño de una línea S que no es un
    // número (DescribirTamano, y el de la comprobación de una bajada) y la suma de una línea H cuando el sha256 no cuadra. Es texto
    // del servidor: sale tapado y escapado.
    public sealed class TransferenciaTextoServidorTests
    {
        private const string Ilegible = "12\u001b[2J\u2028x";
        private const string IlegibleEscapado = "12\\u001B[2J\\u2028x";

        [Fact]
        public void InterpretarScript_UnTamanoIlegibleConControles_SeDescribeEscapado()
        {
            // Act
            HerramientasSsh.InformeScript informe = HerramientasSsh.InterpretarScript($"S {Ilegible}\n");

            // Assert
            _ = informe.DescribirTamano().Should().Be($"un tamaño ilegible ('{IlegibleEscapado}')");
        }

        // La subida por el shell de ssh_write_file: el sha256 del temporal no cuadra y no llegó (sin línea W), así que se cita la
        // suma que dio el script.
        [Fact]
        public void SubidaDirecta_ConUnaSumaQueNoCuadra_LaCitaEscapada()
        {
            // Arrange
            HerramientasSsh.InformeScript informe = HerramientasSsh.InterpretarScript($"H sha{Ilegible}\nS 5\n");
            HuellaArchivo huella = new(5, new byte[32], 0, []);
            MethodInfo comprobar = typeof(HerramientasSsh).GetMethod("ComprobarSubidaDirecta", BindingFlags.NonPublic | BindingFlags.Static)!;

            // Act
            TargetInvocationException excepcion = FluentActions.Invoking(() => comprobar.Invoke(null, [informe, huella, "/tmp/parcial"])).Should().Throw<TargetInvocationException>().Which;

            // Assert
            _ = excepcion.InnerException.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain($"('sha{IlegibleEscapado}')").And.NotContain("\u001b").And.NotContain("\u2028");
        }

        // La bajada: el script de comprobación da un tamaño que no es un número (DescribirSinTamanoRemoto, el error de esa
        // comprobación).
        [Fact]
        public void ComprobacionDeUnaBajada_ConUnTamanoIlegible_ElErrorLoCitaEscapado()
        {
            // Arrange
            HerramientasSsh.InformeScript remoto = HerramientasSsh.InterpretarScript($"S {Ilegible}\n");

            // Act
            string error = HerramientasSsh.DescribirSinTamanoRemoto(remoto);

            // Assert
            _ = error.Should().Be($"El script de comprobación no dio el tamaño del archivo remoto: dio '{IlegibleEscapado}'.");
        }
    }
}

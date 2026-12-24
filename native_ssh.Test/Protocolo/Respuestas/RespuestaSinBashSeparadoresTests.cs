using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Protocolo.Respuestas;

namespace NativeSsh.Test.Protocolo.Respuestas
{
    // RespuestaSinBash.Limpiar da la línea del servidor que citan los errores de la apertura del shell (lo último que escribió
    // el login) y el de «no tiene bash»: sin controles (el ruido del terminal) ni separadores de línea y de párrafo de Unicode,
    // que partirían la cita como un salto. Los separadores se quitan después de tapar: un secreto de ssh_input puede llevarlos
    // (no son controles), y quitados antes ya no sería él.
    public sealed class RespuestaSinBashSeparadoresTests
    {
        private const string Secreto = "Qx7v\"Wz\u2028n-k9";

        [Fact]
        public void Limpiar_ConSeparadoresYUnSecretoQueLosLleva_TapaYDespuesLosQuita()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));

            // Act
            string linea = RespuestaSinBash.Limpiar("perfil " + Secreto + " fin\u2028warn: NativeSsh.FalsoLS[996]\u2029warn: NativeSsh.FalsoPS[994]\r\u0085", secretos);
            secretos.Liberar();

            // Assert
            _ = linea.Should().Be("perfil " + TapadoSecretos.Marca + " finwarn: NativeSsh.FalsoLS[996]warn: NativeSsh.FalsoPS[994]");
        }

        // El de «no tiene bash» (RespuestaSinBash.Describir, con la línea que da BuscarLinea).
        [Fact]
        public void SinBash_LaLineaDelServidorConSeparadores_SaleSinEllos()
        {
            // Arrange
            string linea = RespuestaSinBash.BuscarLinea("ash: bash: not found\u2028warn: NativeSsh.FalsoLS[996] separador\u2029fin\n")!;

            // Act
            string mensaje = RespuestaSinBash.Describir("ana@servidor:22", linea, isLogin: false);

            // Assert
            _ = mensaje.Should().Contain("respondió: «ash: bash: not foundwarn: NativeSsh.FalsoLS[996] separadorfin»").And.NotContain("\u2028").And.NotContain("\u2029");
        }
    }
}

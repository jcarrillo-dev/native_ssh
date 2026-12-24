using System.Reflection;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using Renci.SshNet.Messages.Transport;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // El texto libre del servidor (ITextoLibreServidor: la descripción con que cerró la conexión, el mensaje de estado de sftp) en
    // cada error de las transferencias que cita una excepción: el de una que no es de sftp (MensajeDe), el de la colocación
    // cortada (MensajeCitado) y el «Error interno» de una transferencia o una escritura volcada cuyo catch falló
    // (TextoErrorInterno). Cada uno lo acota a 256 caracteres con «…», como el error de sftp (EscaparMensajeExcepcion).
    public sealed class TextoLibreAcotadoEnLosErroresTests
    {
        private const int Cota = 256;

        private static readonly MethodInfo MensajeDe = typeof(HerramientasSsh).GetMethod("MensajeDe", BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo MensajeCitado = typeof(HerramientasSsh).GetMethod("MensajeCitado", BindingFlags.NonPublic | BindingFlags.Static)!;

        [Fact]
        public void MensajeDe_UnaQueNoEsDeSftpConUnTextoDeMilesDeCaracteres_LoAcota()
        {
            // Act
            string mensaje = (string)MensajeDe.Invoke(null, [Desconexion(), null, null])!;

            // Assert
            ExigirAcotado(mensaje);
        }

        [Fact]
        public void MensajeCitado_ConUnTextoDeMilesDeCaracteres_LoAcota()
        {
            // Act
            string mensaje = (string)MensajeCitado.Invoke(null, [Desconexion(), null])!;

            // Assert
            ExigirAcotado(mensaje);
        }

        // El motivo de una escritura volcada o de una colocación cortada (MensajeCitado, MensajeDe con los secretos y sin sesión) tapa
        // la excepción imprevista con los secretos de su sesión, sin el contexto de una llamada (con una comilla y un separador de
        // línea, escapado antes, un secreto ya no se reconocía).
        [Fact]
        public void MensajeCitadoYMensajeDe_ConLosSecretosDeLaSesion_LaExcepcionImprevistaSaleTapada()
        {
            // Arrange
            const string Secreto = "Qx7v\"Wz\u2028n-k9";
            NativeSsh.Buffers.SecretosSesion secretos = new();
            _ = secretos.Registrar(System.Text.Encoding.UTF8.GetBytes(Secreto));
            InvalidOperationException ex = new("fallo " + Secreto + " fin");

            // Act
            string citado = (string)MensajeCitado.Invoke(null, [ex, secretos])!;
            string de = (string)MensajeDe.Invoke(null, [ex, null, secretos])!;

            // Assert
            _ = new[] { citado, de }.Should().AllSatisfy(m => m.Should().Contain(NativeSsh.Buffers.TapadoSecretos.Marca).And.NotContain("Qx7v").And.NotContain("n-k9"));
        }

        [Theory]
        [InlineData("ssh_download_file")]
        [InlineData("ssh_upload_file")]
        [InlineData("ssh_write_file")]
        public void TextoErrorInterno_ConUnTextoDeMilesDeCaracteres_LoAcota(string herramienta)
        {
            // Arrange
            EstadoTransferencia estado = new(herramienta, "/srv/origen", "/srv/destino", TimeProvider.System);

            // Act
            string mensaje = HerramientasSsh.TextoErrorInterno(estado, Desconexion(), "/tmp/parcial");

            // Assert
            _ = mensaje.Should().StartWith("Error interno de native_ssh al terminar la ");
            ExigirAcotado(mensaje);
        }

        private static ConexionCerradaPorElServidorException Desconexion() => new(new string('Z', 4000), DisconnectReason.ByApplication);

        private static void ExigirAcotado(string mensaje) =>
            _ = mensaje.Should().Contain(new string('Z', Cota) + "…").And.NotContain(new string('Z', Cota + 1), "el texto del servidor sale acotado a 256 caracteres");
    }
}

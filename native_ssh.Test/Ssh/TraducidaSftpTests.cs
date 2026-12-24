using System.Reflection;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace NativeSsh.Test.Ssh
{
    // TextoServidorSshNet.Traducida con los fallos de sftp: cada uno sale como ErrorSftpException de su tipo, con el texto del
    // servidor aparte. Las operaciones sftp traducen por ErrorSftp; a Traducida solo llega la apertura del canal sftp
    // (CanalSftpSshNet.Abrir: el estado de error con que el servidor contesta al arrancar sftp). La ruta que no existe sin mensaje
    // de estado (un servidor de la versión 2 del protocolo) va entera detrás y sin la excepción de la biblioteca dentro.
    public sealed class TraducidaSftpTests
    {
        [Theory]
        [InlineData("no_existe", TipoErrorSftpEnum.NoExiste)]
        [InlineData("sin_permiso", TipoErrorSftpEnum.SinPermiso)]
        [InlineData("otro", TipoErrorSftpEnum.Otro)]
        public void ConMensajeDelServidor_SaleConSuTipoYElTextoAparte(string caso, TipoErrorSftpEnum tipo)
        {
            // Arrange
            SftpException original = caso switch
            {
                "no_existe" => new SftpPathNotFoundException("No such file", "/srv/x"),
                "sin_permiso" => new SftpPermissionDeniedException("Permission denied"),
                _ => new SftpException(StatusCode.Failure, "Failure")
            };
            string mensaje = $"mensaje del servidor ({caso})";
            typeof(SftpException).GetField("<ServerErrorMessage>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(original, mensaje);

            // Act
            Exception? traducida = TextoServidorSshNet.Traducida(original);

            // Assert
            ErrorSftpException error = traducida.Should().BeOfType<ErrorSftpException>().Subject;
            using (new AssertionScope())
            {
                _ = error.Tipo.Should().Be(tipo);
                _ = error.TextoServidor.Should().Be(mensaje);
                _ = error.InnerException.Should().BeNull();
            }
        }

        [Fact]
        public void RutaQueNoExiste_SinMensajeDelServidor_SaleConLaRutaDetrasYSinLaDeDentro()
        {
            // Arrange
            SftpPathNotFoundException original = new(null, "/srv/no-existe");

            // Act
            Exception? traducida = TextoServidorSshNet.Traducida(original);

            // Assert
            ErrorSftpException error = traducida.Should().BeOfType<ErrorSftpException>().Subject;
            using (new AssertionScope())
            {
                _ = error.Tipo.Should().Be(TipoErrorSftpEnum.NoExiste);
                _ = error.Detras.Should().Be(original.Message, "el mensaje de la biblioteca, con la ruta, va entero detrás");
                _ = error.InnerException.Should().BeNull();
            }
        }

        // Un fallo de sftp sin nada del servidor no se traduce: sale el mismo, con su pila.
        [Fact]
        public void SinTextoDelServidor_NoSeTraduce()
        {
            // Arrange
            SftpException original = new(StatusCode.Failure, "Failure");

            // Act
            Exception? traducida = TextoServidorSshNet.Traducida(original);

            // Assert
            _ = traducida.Should().BeNull();
        }
    }
}

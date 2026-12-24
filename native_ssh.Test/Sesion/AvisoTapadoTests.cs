using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Sesion
{
    // El aviso final de una petición cita a veces lo que dio el servidor (su $HOME, un directorio, el motivo de guardarSalida,
    // el mensaje de una excepción) y se conserva con la petición, también tras ssh_disconnect, cuando la sesión cerrada ya no
    // se tapa en la respuesta: se guarda con los secretos de la sesión tapados.
    public sealed class AvisoTapadoTests
    {
        private const string Secreto = "Gt5Hy8Ju2Ki6Lo9Pz3Xc";

        private static Peticion Nueva(SecretosSesion secretos)
        {
            _ = DestinoSsh.TryParse("ana@servidor", "x", out DestinoSsh destino);
            Peticion peticion = new(destino, "ls", TimeSpan.FromSeconds(10), 1024, TimeProvider.System);
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
            return peticion;
        }

        [Fact]
        public void TryFinalizar_UnAvisoQueCitaElSecreto_SeGuardaTapadoYSigueAsiAlCerrarLaSesion()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Peticion peticion = Nueva(secretos);

            // Act
            _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, $"El directorio de trabajo /home/{Secreto}/app ya no existe.");
            secretos.Liberar();

            // Assert
            _ = peticion.Aviso.Should().NotContain(Secreto).And.Be($"El directorio de trabajo /home/{TapadoSecretos.Marca}/app ya no existe.");
        }

        [Fact]
        public void TryFinalizar_SinSecretosEnLaSesion_ElAvisoQuedaTalCual()
        {
            // Arrange
            Peticion peticion = Nueva(new SecretosSesion());

            // Act
            _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, $"El directorio de trabajo /home/{Secreto}/app ya no existe.");

            // Assert
            _ = peticion.Aviso.Should().Be($"El directorio de trabajo /home/{Secreto}/app ya no existe.");
        }
    }
}

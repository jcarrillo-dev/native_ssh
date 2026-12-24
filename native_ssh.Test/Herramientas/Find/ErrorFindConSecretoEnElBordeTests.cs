using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Find
{
    // El error de find que cita ssh_find, con un secreto que acaba en un espacio justo al final: se tapa antes de recortar los
    // espacios de los lados. Recortado antes, salía sin su espacio («k9Wq2»), que ya no es ninguna de sus formas.
    public sealed class ErrorFindConSecretoEnElBordeTests
    {
        [Fact]
        public void ErrorDeFindQueAcabaEnUnSecretoConEspacio_SaleTapado()
        {
            // Arrange
            const string Id = "0123456789abcdef0123456789abcdef";
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes("k9Wq2 "));
            // Como lo da el script: el código y, detrás, la línea vacía de delante del stderr (no se cortó) y el stderr.
            string salida = "__NS_FIND_FALLO_" + Id + "__2 \nfind: '/srv/k9Wq2 \0";

            // Act
            Action interpretar = () => HerramientasSsh.InterpretarBusquedaNombre(salida, Id, "*", "/", 10, 100, isCruzarMontajes: true, secretos: secretos);

            // Assert
            _ = interpretar.Should().Throw<NativeSsh.Comun.NativeSshException>().Which.Message.Should().Contain("/srv/" + TapadoSecretos.Marca).And.NotContain("k9Wq2");
            secretos.Liberar();
        }
    }
}

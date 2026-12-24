using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Protocolo.Comando
{
    public sealed class FiltroMarcaInicioBorradoTests
    {
        // Lo que el filtro de la marca de inicio de un canal exec guardó de delante de la marca (lo que escribió el shell de
        // login, o todo stdout si la marca no llegó) queda a cero cuando quien lo usa termina de leer.
        [Fact]
        public void FiltroMarcaInicio_Borrar_LoGuardadoQuedaACero()
        {
            // Arrange
            FiltroMarcaInicio filtro = default;
            _ = filtro.Filtrar("bienvenida del perfil: CLAVE_SECRETA=valor-de-prueba\n"u8);
            byte[] previo = (byte[])typeof(FiltroMarcaInicio).GetField("_previo", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(filtro)!;
            string antes = Encoding.ASCII.GetString(previo);
            int recortadoAntes = filtro.Recortado.Length;

            // Act
            filtro.Borrar();

            // Assert
            _ = antes.Should().Contain("CLAVE_SECRETA=valor-de-prueba");
            _ = recortadoAntes.Should().BePositive();
            _ = previo.Should().OnlyContain(b => b == 0);
            _ = filtro.Recortado.IsEmpty.Should().BeTrue();
        }
    }
}

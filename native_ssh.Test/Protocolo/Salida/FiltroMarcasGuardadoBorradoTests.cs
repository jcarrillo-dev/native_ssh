using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Protocolo.Salida;

namespace NativeSsh.Test.Protocolo.Salida
{
    // Lo que el filtro de las marcas de guardarSalida retiene entre dos escrituras es texto del terminal (el principio de lo
    // que puede ser una marca): en cuanto se une a lo siguiente o el comando termina, su array queda a cero. El filtro vive lo
    // que su petición en el registro (hasta 64 terminadas), y con él lo que no se borrara.
    public sealed class FiltroMarcasGuardadoBorradoTests
    {
        private const string Nonce = "0123456789abcdef0123456789abcdef";
        private static readonly FieldInfo CampoRetenido = typeof(FiltroMarcasGuardado).GetField("_retenido", BindingFlags.NonPublic | BindingFlags.Instance)!;

        private static FiltroMarcasGuardado Crear() => new(Guid.Parse(Nonce), new BufferSalida(1 << 20, TimeProvider.System));

        private static byte[] Retenido(FiltroMarcasGuardado filtro) => (byte[])CampoRetenido.GetValue(filtro)!;

        [Fact]
        public void LoRetenido_UnidoALoQueLlegaDespues_QuedaACero()
        {
            // Arrange
            FiltroMarcasGuardado filtro = Crear();
            filtro.Escribir("texto __NSG_0123"u8);
            byte[] retenido = Retenido(filtro);
            string antes = Encoding.ASCII.GetString(retenido);

            // Act
            filtro.Escribir("456 y el resto de la linea\n"u8);

            // Assert
            _ = antes.Should().Contain("__NSG_0123");
            _ = retenido.Should().OnlyContain(b => b == 0);
        }

        // Una marca a medias (con su nonce) al terminar el comando: no se emite y tampoco se queda.
        [Fact]
        public void MarcaAMedias_AlVaciar_QuedaACero()
        {
            // Arrange
            FiltroMarcasGuardado filtro = Crear();
            filtro.Escribir(Encoding.ASCII.GetBytes($"salida __NSG_{Nonce}_A_L3Zhci90bXAvc2VjcmV0bw"));
            byte[] retenido = Retenido(filtro);
            string antes = Encoding.ASCII.GetString(retenido);

            // Act
            filtro.Vaciar();

            // Assert
            _ = antes.Should().Contain("L3Zhci90bXAvc2VjcmV0bw");
            _ = retenido.Should().OnlyContain(b => b == 0);
        }

        // El principio de una cabecera al terminar el comando: se emite a la salida y no se queda en el filtro.
        [Fact]
        public void PrincipioDeCabecera_AlVaciar_SeEmiteYQuedaACero()
        {
            // Arrange
            BufferSalida salida = new(1 << 20, TimeProvider.System);
            FiltroMarcasGuardado filtro = new(Guid.Parse(Nonce), salida);
            filtro.Escribir("clave=4711 __NS"u8);
            byte[] retenido = Retenido(filtro);
            string antes = Encoding.ASCII.GetString(retenido);

            // Act
            filtro.Vaciar();

            // Assert
            byte[] emitido = new byte[64];
            int copiados = salida.Leer(0, emitido).Copiados;
            _ = antes.Should().Contain("__NS");
            _ = Encoding.ASCII.GetString(emitido, 0, copiados).Should().Be("clave=4711 __NS");
            _ = retenido.Should().OnlyContain(b => b == 0);
        }
    }
}

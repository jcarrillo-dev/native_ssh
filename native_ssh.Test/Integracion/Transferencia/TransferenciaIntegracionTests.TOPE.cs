using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // El tope NATIVE_SSH_MAX_BYTES_TRANSFERENCIA (OpcionesNativeSsh.MaxBytesTransferencia)
    // se aplica en las dos herramientas, no solo al leer la variable: un archivo de más bytes no se sube ni se baja.
    public abstract partial class TransferenciaIntegracionTests
    {
        [Fact]
        public async Task Subir_ArchivoMayorQueElTope_NoSubeNada()
        {
            // Arrange
            _ = EnEnvio("grande.bin", Aleatorio(200));
            HerramientasSsh h = Herramientas(Opciones with { MaxBytesTransferencia = 100 });

            // Act
            Func<Task> subir = () => h.SubirArchivoAsync(Destino, "grande.bin", Remoto("grande.bin"), false, sudo: false, timeoutSegundos: 60, esperarSegundos: 30);

            // Assert
            _ = (await subir.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("ocupa 200 bytes, más que el máximo de una transferencia (100 bytes");
            _ = File.Exists(Remoto("grande.bin")).Should().BeFalse();
        }

        [Fact]
        public async Task Bajar_ArchivoMayorQueElTope_NoBajaNada()
        {
            // Arrange
            await File.WriteAllBytesAsync(Remoto("grande.bin"), Aleatorio(200));
            HerramientasSsh h = Herramientas(Opciones with { MaxBytesTransferencia = 100 });

            // Act
            Func<Task> bajar = () => h.BajarArchivoAsync(Destino, Remoto("grande.bin"), "grande.bin", esperarSegundos: 60);

            // Assert
            _ = (await bajar.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("ocupa 200 bytes, más que el máximo de una transferencia (100 bytes");
            _ = File.Exists(Path.Combine(Recepcion, "grande.bin")).Should().BeFalse();
        }
    }
}

using FluentAssertions;
using NativeSsh.Configuracion;

namespace NativeSsh.Test.Configuracion
{
    // NATIVE_SSH_MAX_BYTES_TRANSFERENCIA: sin definir, el máximo por defecto (512 MiB); un tamaño con K, M o G; lo
    // que no se entiende deja el de por defecto y el error que darán las transferencias.
    public sealed class OpcionesNativeSshTests
    {
        private const long PorDefecto = 512L * 1024 * 1024;

        [Theory]
        [InlineData(null, PorDefecto)]
        [InlineData("", PorDefecto)]
        [InlineData("1000", 1000L)]
        [InlineData("64K", 64L * 1024)]
        [InlineData("2m", 2L * 1024 * 1024)]
        [InlineData(" 3G ", 3L * 1024 * 1024 * 1024)]
        public void MaxBytesDesde_EntiendeElTamano(string? valor, long esperado)
        {
            // Act
            (long bytes, string? error) = OpcionesNativeSsh.MaxBytesDesde(valor, PorDefecto);

            // Assert
            _ = bytes.Should().Be(esperado);
            _ = error.Should().BeNull();
        }

        [Theory]
        [InlineData("0")]
        [InlineData("-5")]
        [InlineData("10T")]
        [InlineData("abc")]
        [InlineData("9999999999999G")]
        public void MaxBytesDesde_LoQueNoSeEntiende_DejaElPorDefectoYElError(string valor)
        {
            // Act
            (long bytes, string? error) = OpcionesNativeSsh.MaxBytesDesde(valor, PorDefecto);

            // Assert
            _ = bytes.Should().Be(PorDefecto);
            _ = error.Should().Contain("NATIVE_SSH_MAX_BYTES_TRANSFERENCIA").And.Contain("no es un tamaño válido");
        }

        [Fact]
        public void PorDefecto_SonQuinientosDoceMiBTresCanalesYTrozosDeOchoMiB()
        {
            // Act
            OpcionesNativeSsh opciones = new();

            // Assert
            _ = opciones.MaxBytesTransferencia.Should().Be(PorDefecto);
            _ = opciones.CanalesTransferencia.Should().Be(3);
            _ = opciones.TamanoTrozoTransferencia.Should().Be(8 * 1024 * 1024);
        }
    }
}

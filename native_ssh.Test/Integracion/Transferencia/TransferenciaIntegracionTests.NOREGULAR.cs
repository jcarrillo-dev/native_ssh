using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using NativeSsh.Comun;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // docs/herramientas.md: antes de bajar se comprueba que la ruta es un archivo regular legible. Sin esa comprobación, una FIFO sin escritor
    // dejaba la bajada esperando hasta agotar su plazo.
    public abstract partial class TransferenciaIntegracionTests
    {
        [Theory]
        [InlineData("fifo", "Error: {0} no es un archivo regular (es una FIFO, un socket o un dispositivo): no se baja.")]
        [InlineData("directorio", "Error: la ruta es un directorio: {0}. Solo se bajan archivos.")]
        [InlineData("sin_permiso", "Error: sin permiso de lectura para {0} (ssh_download_file no usa sudo).")]
        [InlineData("no_existe", "Error: no existe el archivo: {0}")]
        public async Task Bajar_LoQueNoEsUnArchivoRegularLegible_DiceQueEsYNoDejaNada(string caso, string mensaje)
        {
            // Arrange
            string ruta = Remoto(caso);
            if (caso == "fifo")
            {
                using Process mkfifo = Process.Start("mkfifo", ruta);
                await mkfifo.WaitForExitAsync();
            }
            else if (caso == "directorio")
                _ = Directory.CreateDirectory(ruta);
            else if (caso == "sin_permiso")
            {
                await File.WriteAllTextAsync(ruta, "contenido\n");
                File.SetUnixFileMode(ruta, UnixFileMode.UserWrite);
            }

            try
            {
                // Act
                Func<Task> bajar = () => Herramientas().BajarArchivoAsync(Destino, ruta, "b.bin", timeoutSegundos: 15, esperarSegundos: 60);

                // Assert
                _ = (await bajar.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain(string.Format(CultureInfo.InvariantCulture, mensaje, ruta));
                _ = File.Exists(Path.Combine(Recepcion, "b.bin")).Should().BeFalse();
                _ = File.Exists(Path.Combine(ParcialesRecepcion, ".b.bin.ns_parcial")).Should().BeFalse();
            }
            finally
            {
                // Suelta a quien se hubiera quedado abriéndola para leer; ya borrada, no la vuelve a abrir.
                if (caso == "fifo")
                    using (File.OpenHandle(ruta, FileMode.Open, FileAccess.ReadWrite))
                        File.Delete(ruta);
            }
        }
    }
}

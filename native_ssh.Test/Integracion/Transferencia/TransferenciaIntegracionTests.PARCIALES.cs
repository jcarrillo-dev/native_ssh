using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // El temporal de una bajada no puede ser un archivo que el cliente nombra con 'nombreLocal'.
    // Antes vivía junto al destino (recv/.<nombre>.ns_parcial): un destino llamado así lo tomaba otra bajada como su temporal
    // (lo reanudaba y lo movía a su destino) y el barrido de las 24 h lo borraba como un temporal abandonado.
    public abstract partial class TransferenciaIntegracionTests
    {
        // Un archivo bajado con un nombre que imita al temporal de otro destino no es el temporal de esa otra bajada.
        [Fact]
        public async Task Bajar_UnDestinoConNombreDeTemporal_NoLoUsaOtraBajada()
        {
            // Arrange
            byte[] primero = Aleatorio((2 * Trozo) + 5);
            byte[] segundo = Aleatorio((2 * Trozo) + 5);
            await File.WriteAllBytesAsync(Remoto("p.bin"), primero);
            await File.WriteAllBytesAsync(Remoto("s.bin"), segundo);
            ResultadoComando imitador = await BajarAsync(Remoto("p.bin"), ".b.bin.ns_parcial");
            _ = imitador.Estado.Should().Be(EstadoPeticionEnum.Completado, imitador.Salida);

            // Act
            ResultadoComando r = await BajarAsync(Remoto("s.bin"), "b.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = r.Salida.Should().NotContain("Reanudada", "no hay nada bajado antes para b.bin");
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "b.bin")).Should().Equal(segundo);
            _ = File.ReadAllBytes(Path.Combine(Recepcion, ".b.bin.ns_parcial")).Should().Equal(primero, "el archivo del cliente sigue en su sitio");
        }

        // El barrido de los temporales abandonados no borra un archivo del cliente con ese nombre.
        [Fact]
        public async Task Bajar_ElBarridoNoBorraUnDestinoConNombreDeTemporal()
        {
            // Arrange
            byte[] datos = Aleatorio(100);
            await File.WriteAllBytesAsync(Remoto("p.bin"), datos);
            ResultadoComando imitador = await BajarAsync(Remoto("p.bin"), "sub/.viejo.bin.ns_parcial");
            _ = imitador.Estado.Should().Be(EstadoPeticionEnum.Completado, imitador.Salida);
            string delCliente = Path.Combine(Recepcion, "sub", ".viejo.bin.ns_parcial");
            File.SetLastWriteTimeUtc(delCliente, DateTime.UtcNow.AddDays(-2));
            await File.WriteAllBytesAsync(Remoto("b.bin"), Aleatorio(10));

            // Act
            ResultadoComando r = await BajarAsync(Remoto("b.bin"), "b.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.ReadAllBytes(delCliente).Should().Equal(datos);
        }

        // La bajada no sigue un enlace simbólico ni en el archivo final (con overwrite, el enlace se
        // sustituye por el archivo; sin overwrite, no se toca) ni en el temporal (se quita el enlace y se crea uno propio): lo
        // que hay al otro lado del enlace no cambia.
        [Fact]
        public async Task Bajar_ConUnEnlaceEnElDestino_NoLoSigue()
        {
            // Arrange
            byte[] datos = Aleatorio(Trozo + 7);
            await File.WriteAllBytesAsync(Remoto("b.bin"), datos);
            _ = EnEnvio("x", [1]);
            string fuera = Path.Combine(Directorio, "fuera.bin");
            await File.WriteAllTextAsync(fuera, "no se toca");
            string destino = Path.Combine(Recepcion, "b.bin");
            _ = File.CreateSymbolicLink(destino, fuera);

            // Act
            Func<Task> sinOverwrite = () => BajarAsync(Remoto("b.bin"), "b.bin");
            NativeSshException error = (await sinOverwrite.Should().ThrowAsync<NativeSshException>()).Which;
            ResultadoComando r = await BajarAsync(Remoto("b.bin"), "b.bin", isOverwrite: true);

            // Assert
            _ = error.Message.Should().Contain("Ya existe");
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = new FileInfo(destino).LinkTarget.Should().BeNull("el enlace se sustituye por el archivo");
            _ = File.ReadAllBytes(destino).Should().Equal(datos);
            _ = File.ReadAllText(fuera).Should().Be("no se toca");
        }

        [Fact]
        public async Task Bajar_ConUnEnlaceEnElTemporal_NoLoSigue()
        {
            // Arrange
            byte[] datos = Aleatorio(Trozo + 7);
            await File.WriteAllBytesAsync(Remoto("b.bin"), datos);
            _ = EnEnvio("x", [1]);
            string fuera = Path.Combine(Directorio, "fuera.bin");
            await File.WriteAllTextAsync(fuera, "no se toca");
            _ = File.CreateSymbolicLink(Path.Combine(ParcialesRecepcion, ".b.bin.ns_parcial"), fuera);

            // Act
            ResultadoComando r = await BajarAsync(Remoto("b.bin"), "b.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "b.bin")).Should().Equal(datos);
            _ = File.ReadAllText(fuera).Should().Be("no se toca");
        }
    }
}

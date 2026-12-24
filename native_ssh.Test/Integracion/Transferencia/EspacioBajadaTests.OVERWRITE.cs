using FluentAssertions;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Integracion.Busqueda;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // overwrite con NATIVE_SSH_RESERVAR_BAJADAS: el temporal nuevo se reserva y, aun así, la base (el archivo local que se
    // sustituye) se copia en él y sus trozos buenos se reaprovechan. Solo el recuento de trozos reaprovechados lo distingue:
    // sin la copia de la base el resultado también es bueno, porque se baja entero.
    // Y lo que ya ocupa un temporal con huecos: cuenta su tamaño, no solo lo asignado. Un temporal cortado con trozos en vuelo
    // tiene huecos (su tamaño es mayor que lo que tiene asignado); si el servidor tiene ceros ahí, esos trozos cuadran sin
    // escribir nada, y la bajada cabe aunque lo asignado diga que falta casi todo.
    public sealed partial class EspacioBajadaTests
    {
        [Theory]
        [InlineData(true, 0)]
        [InlineData(true, 1)]
        [InlineData(false, 0)]
        [InlineData(false, 1)]
        public async Task OverwriteConBaseLocal_LaBaseSeReaprovechaConYSinReserva(bool isReserva, int distintos)
        {
            // Arrange: el local anterior es el remoto con 'distintos' trozos cambiados.
            OpcionesNativeSsh opciones = _opciones with { RutaBandeja = Path.Combine(_directorio, "bandeja"), IsReservarBajadas = isReserva };
            PrepararBandeja(opciones);
            string nombre = $"o{(isReserva ? 1 : 0)}{distintos}.bin";
            byte[] remoto = Aleatorio(12 * Trozo);
            byte[] viejo = (byte[])remoto.Clone();
            if (distintos == 1)
                viejo[(5 * Trozo) + 7] ^= 0x55;
            await File.WriteAllBytesAsync(Remoto(nombre), remoto);
            string local = Path.Combine(Recepcion(opciones), nombre);
            await File.WriteAllBytesAsync(local, viejo);

            // Act
            ResultadoComando r = await BajarAsync(Herramientas(opciones), _sshd.Destino.Clave, Remoto(nombre), nombre, isOverwrite: true);

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.ReadAllBytes(local).Should().Equal(remoto);
            _ = r.Salida.Should().Contain($"Reanudada: {12 - distintos} de 12 trozos", "la base local se copia y sus trozos buenos se reaprovechan");
        }

        [FactUnshare]
        public async Task TemporalConHuecosQueElServidorTieneACero_CuentaSuTamanoYCabe()
        {
            // Arrange: 6 MiB en el servidor, el primer trozo aleatorio y el resto a cero; el temporal tiene el primer trozo
            // escrito y el resto en huecos (lo asignado es ese trozo). En el disco quedan menos de 6 MiB libres: por lo asignado
            // faltarían casi 6 MiB; por el tamaño, nada.
            (string raiz, OpcionesNativeSsh opciones) = await BandejaEnAsync("tmpfs", "size=8m,mode=0700");
            byte[] datos = new byte[6 * MiB];
            Random.Shared.NextBytes(datos.AsSpan(0, Trozo));
            await File.WriteAllBytesAsync(Remoto("h.bin"), datos);
            using (SafeFileHandle parcial = File.OpenHandle(Parcial(opciones, "h.bin"), FileMode.CreateNew, FileAccess.Write))
            {
                RandomAccess.Write(parcial, datos.AsSpan(0, Trozo), 0);
                RandomAccess.SetLength(parcial, datos.Length);
            }

            File.SetUnixFileMode(Parcial(opciones, "h.bin"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await RellenarAsync(raiz, 3 * MiB);
            _ = BytesAsignados(Parcial(opciones, "h.bin")).Should().BeLessThan(2 * Trozo, "el temporal tiene huecos");
            _ = Libres(raiz).Should().BeLessThan((6 * MiB) - (2 * Trozo));

            // Act
            ResultadoComando r = await BajarAsync(Herramientas(opciones), _sshd.Destino.Clave, Remoto("h.bin"), "h.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = r.Salida.Should().Contain("Reanudada: 24 de 24 trozos");
            _ = File.ReadAllBytes(Path.Combine(Recepcion(opciones), "h.bin")).Should().Equal(datos);
        }
    }
}

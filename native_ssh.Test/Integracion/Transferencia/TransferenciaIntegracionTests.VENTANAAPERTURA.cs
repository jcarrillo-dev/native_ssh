using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Transferencia;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // La ventana entre el open y el flock con que .NET abre el temporal de una bajada (dos llamadas al sistema): la bajada abre
    // el de una anterior y, antes de tener su bloqueo, la que lo tenía lo coloca como su archivo final (lo renombra) y una
    // tercera pone uno nuevo con el nombre. El gancho de después de abrir deja el temporal así, una vez.
    public abstract partial class TransferenciaIntegracionTests
    {
        [Fact]
        public async Task TemporalQueCambiaDeArchivoAlAbrirlo_NiSeEscribeEnElDeOtraNiSeColocaElNuevoComoVerificado()
        {
            // Arrange
            byte[] x = Aleatorio(3 * Trozo);
            byte[] deLaOtra = Aleatorio(3 * Trozo);
            byte[] deLaTercera = Aleatorio(100);
            await File.WriteAllBytesAsync(Remoto("x.bin"), x);
            AsegurarBandeja();
            _ = Directory.CreateDirectory(ParcialesRecepcion);
            string parcial = Path.Combine(ParcialesRecepcion, ".dest.bin.ns_parcial");
            string finalDeLaOtra = Path.Combine(Recepcion, "otra.bin");
            await File.WriteAllBytesAsync(parcial, deLaOtra);
            int veces = 0;
            ParcialBajada.DespuesDeAbrirPrueba.Value = ruta =>
            {
                if (Interlocked.Increment(ref veces) != 1)
                    return;

                File.Move(ruta, finalDeLaOtra);
                File.WriteAllBytes(ruta, deLaTercera);
            };
            HerramientasSsh h = Herramientas();

            // Act
            ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("x.bin"), "dest.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 0).ComoComando();
            ResultadoComando fin = r.Estado.IsFinal() ? r : await EsperarFinAsync(h, r.Id);

            // Assert
            _ = File.ReadAllBytes(finalDeLaOtra).Should().Equal(deLaOtra, "es el archivo final de otra bajada: nadie escribe en él");
            string destino = Path.Combine(Recepcion, "dest.bin");
            if (fin.Estado == EstadoPeticionEnum.Completado)
                _ = File.ReadAllBytes(destino).Should().Equal(x, "lo que se da por bajado y verificado es lo que queda en el archivo");
            else
                _ = File.Exists(destino).Should().BeFalse($"sin terminar no se coloca nada ({fin.Salida})");
        }

        // Sin overwrite, el destino aparece justo antes de colocar (el gancho lo crea). Con sha256 lo bajado y comprobado se
        // conserva para reanudar, y la respuesta lo dice una vez (el final del error).
        [Fact]
        public async Task DestinoQueApareceAlColocar_SinOverwrite_ConSha256_LoBajadoSeConservaYSeDice()
        {
            // Arrange
            byte[] x = Aleatorio(Trozo + 3);
            await File.WriteAllBytesAsync(Remoto("x.bin"), x);
            string destino = Path.Combine(Recepcion, "aparece.bin");
            HerramientasSsh h = new(_gestor, Opciones) { AntesDeColocarBajadaPrueba = () => File.WriteAllBytesAsync(destino, [1, 2, 3]) };

            // Act
            ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("x.bin"), "aparece.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 0).ComoComando();
            ResultadoComando fin = r.Estado.IsFinal() ? r : await EsperarFinAsync(h, r.Id);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Error, fin.Salida);
            _ = fin.Salida.Should().Contain("apareció mientras se bajaba").And.Contain($"Lo bajado se conserva en la bandeja ({Path.Combine(ParcialesRecepcion, ".aparece.bin.ns_parcial")})");
            _ = File.ReadAllBytes(destino).Should().Equal([1, 2, 3], "el archivo que apareció no se sobrescribe");
            _ = File.Exists(Path.Combine(ParcialesRecepcion, ".aparece.bin.ns_parcial")).Should().BeTrue("se conserva para reanudar");
        }

        // Una bandeja cuyo sistema de archivos no admite flock (ENOTSUP, simulado): la bajada termina y su respuesta no promete
        // que excluyó a otra bajada al mismo nombre, y dice por qué.
        [Fact]
        public async Task BandejaSinFlock_LaBajadaTerminaYDiceQueNoTuvoBloqueo()
        {
            // Arrange
            byte[] x = Aleatorio(Trozo + 7);
            await File.WriteAllBytesAsync(Remoto("x.bin"), x);
            ParcialBajada.ErrorBloqueoPrueba.Value = 95; // ENOTSUP
            HerramientasSsh h = Herramientas();

            // Act
            ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("x.bin"), "sinflock.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 0).ComoComando();
            ResultadoComando fin = r.Estado.IsFinal() ? r : await EsperarFinAsync(h, r.Id);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            _ = fin.Salida.Should().Contain("Sin bloqueo del temporal de la bandeja (flock: ").And.Contain("no excluyó a otra al mismo nombreLocal");
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "sinflock.bin")).Should().Equal(x);
        }
    }
}

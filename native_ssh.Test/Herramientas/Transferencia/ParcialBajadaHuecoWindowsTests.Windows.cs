using FluentAssertions;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Herramientas.Transferencia;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // Windows (solo se compila para Windows): el hueco entre cerrar el temporal y renombrarlo o borrarlo
    // (ParcialBajada.Windows.cs), provocado con los ganchos AntesDeRenombrarPrueba y AntesDeBorrarPrueba: otro abre el temporal
    // como una bajada (FileShare.None) justo en ese hueco, y el renombrado o el borrado fallan como «en uso», sin colocar ni
    // borrar nada. Corre donde haya Windows (una VM o CI).
    public sealed class ParcialBajadaHuecoWindowsTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_hueco_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        [Fact]
        public void Colocar_ConOtroQueAbreElTemporalEnElHueco_ElRenombradoFallaYNoSeColocaNada()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".g.bin.ns_parcial");
            string final = Path.Combine(_directorio, "g.bin");
            SafeFileHandle local = ParcialBajada.Abrir(temporal, 0, out _, out _);
            RandomAccess.Write(local, [7, 8, 9], 0);
            SafeFileHandle? otro = null;
            ParcialBajada.AntesDeRenombrarPrueba.Value = ruta => otro = File.OpenHandle(ruta, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            try
            {
                // Act
                Exception? error = Record.Exception(() => ParcialBajada.Colocar(local, temporal, final, isSobrescribir: false));

                // Assert
                _ = otro.Should().NotBeNull("el otro abrió el temporal en el hueco");
                _ = error.Should().BeAssignableTo<IOException>();
                _ = ParcialBajada.IsEnUso((IOException)error!).Should().BeTrue($"HResult 0x{error!.HResult:X8}: {error.Message}");
                _ = File.Exists(final).Should().BeFalse("no se coloca nada");
                _ = File.Exists(temporal).Should().BeTrue("el temporal sigue");
                _ = local.IsClosed.Should().BeTrue("Colocar cierra el temporal también si falla");
            }
            finally
            {
                otro?.Dispose();
            }

            _ = File.ReadAllBytes(temporal).Should().Equal([7, 8, 9]);
        }

        [Fact]
        public void Borrar_ConOtroQueAbreElTemporalEnElHueco_ElBorradoFallaYElTemporalSigue()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".b.bin.ns_parcial");
            SafeFileHandle local = ParcialBajada.Abrir(temporal, 0, out _, out _);
            RandomAccess.Write(local, [1, 2], 0);
            SafeFileHandle? otro = null;
            ParcialBajada.AntesDeBorrarPrueba.Value = ruta => otro = File.OpenHandle(ruta, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            try
            {
                // Act
                Exception? error = Record.Exception(() => ParcialBajada.Borrar(local, temporal));

                // Assert
                _ = otro.Should().NotBeNull("el otro abrió el temporal en el hueco");
                _ = error.Should().BeAssignableTo<IOException>();
                _ = ParcialBajada.IsEnUso((IOException)error!).Should().BeTrue($"HResult 0x{error!.HResult:X8}: {error.Message}");
                _ = File.Exists(temporal).Should().BeTrue("el temporal sigue");
                _ = local.IsClosed.Should().BeTrue("Borrar cierra el temporal también si falla");
            }
            finally
            {
                otro?.Dispose();
            }
        }

        // Control: sin nadie en el hueco, Colocar coloca y el temporal ya no está.
        [Fact]
        public void Colocar_SinNadieEnElHueco_LoColoca()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".c.bin.ns_parcial");
            string final = Path.Combine(_directorio, "c.bin");
            SafeFileHandle local = ParcialBajada.Abrir(temporal, 0, out _, out _);
            RandomAccess.Write(local, [4, 5, 6], 0);

            // Act
            ParcialBajada.Colocar(local, temporal, final, isSobrescribir: false);

            // Assert
            _ = File.ReadAllBytes(final).Should().Equal([4, 5, 6]);
            _ = File.Exists(temporal).Should().BeFalse();
        }

        // Windows: 'A.bin' y 'a.bin' son el mismo archivo para el sistema, y la segunda apertura como bajada es «en uso».
        [Fact]
        public void Abrir_ConOtrasMayusculasMientrasOtraLoTiene_EsEnUso()
        {
            // Arrange
            string mayusculas = Path.Combine(_directorio, ".M.bin.ns_parcial");
            string minusculas = Path.Combine(_directorio, ".m.bin.ns_parcial");
            using SafeFileHandle primero = ParcialBajada.Abrir(mayusculas, 0, out _, out _);

            // Act
            IOException? error = Record.Exception(() => ParcialBajada.Abrir(minusculas, 0, out _, out _)) as IOException;

            // Assert
            _ = error.Should().NotBeNull();
            _ = ParcialBajada.IsEnUso(error!).Should().BeTrue($"HResult 0x{error!.HResult:X8}: {error.Message}");
        }
    }
}

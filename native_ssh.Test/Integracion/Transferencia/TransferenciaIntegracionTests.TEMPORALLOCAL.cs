using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Transferencia;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // El temporal local de una bajada: su nombre cabe en el sistema de archivos aunque el de destino ya esté cerca del máximo,
    // «libera espacio» solo se dice cuando falta espacio, y uno recién creado del que no se llegó a escribir nada no se queda
    // para que la llamada siguiente lo abra como el de una bajada anterior.
    public abstract partial class TransferenciaIntegracionTests
    {
        // La bandeja con sus directorios, solo del usuario, como la crea native_ssh (para dejar antes un archivo en ella).
        private void AsegurarBandeja() => BandejaLocal.Crear(Opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName).Asegurar();

        // 250 bytes: cabe como nombre de archivo (255 en ext4, tmpfs o btrfs), pero no con los 12 que añadía el temporal.
        private static readonly string NombreLargo = new string('n', 246) + ".bin";

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NombreLocalCercaDelMaximo_SeBaja(bool isReservar)
        {
            // Arrange
            byte[] datos = Aleatorio((2 * Trozo) + 17);
            await File.WriteAllBytesAsync(Remoto("largo.bin"), datos);
            HerramientasSsh h = Herramientas(Opciones with { IsReservarBajadas = isReservar });

            // Act
            ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("largo.bin"), NombreLargo, overwrite: false, timeoutSegundos: 600, esperarSegundos: 120).ComoComando();
            ResultadoComando fin = r.Estado.IsFinal() ? r : await EsperarFinAsync(h, r.Id);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            _ = (await File.ReadAllBytesAsync(Path.Combine(Recepcion, NombreLargo))).Should().Equal(datos);
            _ = Directory.GetFiles(ParcialesRecepcion).Should().BeEmpty("el temporal se renombró al destino");
        }

        // El temporal de una bajada anterior desaparece entre ver que existe y abrirlo (otro proceso lo borra: el gancho de
        // ParcialBajada lo coloca ahí). Con la reserva puesta y espacio de sobra, eso no es falta de espacio.
        [Fact]
        public async Task TemporalQueDesapareceAlAbrirlo_ConLaReservaPuesta_NoDiceQueFalteEspacio()
        {
            // Arrange
            byte[] datos = Aleatorio(Trozo);
            await File.WriteAllBytesAsync(Remoto("carrera.bin"), datos);
            HerramientasSsh h = Herramientas(Opciones with { IsReservarBajadas = true });
            AsegurarBandeja();
            _ = Directory.CreateDirectory(ParcialesRecepcion);
            string parcial = Path.Combine(ParcialesRecepcion, ".carrera.bin.ns_parcial");
            await File.WriteAllBytesAsync(parcial, datos.AsSpan(0, 100).ToArray());
            ParcialBajada.AntesDeAbrirElExistentePrueba.Value = File.Delete;

            // Act: terminada con error dentro de esperarSegundos, la propia herramienta responde con el error.
            Exception? error;
            try
            {
                error = await Record.ExceptionAsync(() => h.BajarArchivoAsync(Destino, Remoto("carrera.bin"), "carrera.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 120));
            }
            finally
            {
                ParcialBajada.AntesDeAbrirElExistentePrueba.Value = null;
            }

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            _ = error!.Message.Should().NotContain("libera espacio", "había espacio de sobra: la causa es otra");
        }

        // Con overwrite, el temporal nuevo empieza siendo una copia del archivo local que se sustituye; si esa copia no se puede
        // hacer (sin permiso de lectura), el temporal recién creado no tiene nada bajado.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TemporalRecienCreadoSinNadaEscrito_NoSeQuedaComoUnoAnterior(bool isReservar)
        {
            // Arrange
            byte[] datos = Aleatorio(2 * Trozo);
            await File.WriteAllBytesAsync(Remoto("base.bin"), datos);
            HerramientasSsh h = Herramientas(Opciones with { IsReservarBajadas = isReservar });
            AsegurarBandeja();
            string local = Path.Combine(Recepcion, "base.bin");
            await File.WriteAllBytesAsync(local, datos.AsSpan(0, Trozo).ToArray());
            File.SetUnixFileMode(local, UnixFileMode.None);

            // Act: terminada con error dentro de esperarSegundos, la propia herramienta responde con el error.
            Exception? error = await Record.ExceptionAsync(() => h.BajarArchivoAsync(Destino, Remoto("base.bin"), "base.bin", overwrite: true, timeoutSegundos: 600, esperarSegundos: 120));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            _ = File.Exists(Path.Combine(ParcialesRecepcion, ".base.bin.ns_parcial")).Should().BeFalse("de un temporal recién creado no se bajó nada: no se deja para que la siguiente llamada lo abra como uno anterior");
            _ = error!.Message.Should().Contain("No queda nada a medias en la bandeja.");
        }
    }
}

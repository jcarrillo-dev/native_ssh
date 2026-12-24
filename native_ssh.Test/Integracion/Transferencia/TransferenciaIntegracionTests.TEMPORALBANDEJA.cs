using System.Diagnostics;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Transferencia;
using NativeSsh.Sistema;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // El temporal y el archivo de una bajada en la bandeja, frente a lo que no hace la propia bajada: una FIFO donde iría la
    // base de overwrite, un ssh_cancel que llega a la vez que el destino aparece, otra bajada al mismo nombre en el mismo
    // proceso y un temporal que otro cambia por su nombre justo antes de colocarlo. Cada respuesta dice lo que pasó de verdad.
    public abstract partial class TransferenciaIntegracionTests
    {
        // Una FIFO sin escritor en recv con el nombre del destino y overwrite=true: abrirla para leer se bloquea hasta que
        // alguien escriba en ella (sin plazo, sin que ssh_cancel ni ssh_disconnect lo corten). Solo un archivo regular sirve de
        // base: la bajada empieza de cero, termina y la sustituye.
        [Fact]
        public async Task BaseQueNoEsUnArchivoRegular_ConOverwrite_NoSeUsaYLaBajadaTermina()
        {
            // Arrange
            byte[] x = Aleatorio((2 * Trozo) + 5);
            await File.WriteAllBytesAsync(Remoto("x.bin"), x);
            AsegurarBandeja();
            string fifo = Path.Combine(Recepcion, "fifo.bin");
            using (Process mkfifo = Process.Start(new ProcessStartInfo("mkfifo", [fifo]) { RedirectStandardError = true })!)
            {
                await mkfifo.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                _ = mkfifo.ExitCode.Should().Be(0, await mkfifo.StandardError.ReadToEndAsync());
            }

            HerramientasSsh h = Herramientas();
            ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("x.bin"), "fifo.bin", overwrite: true, timeoutSegundos: 600, esperarSegundos: 0).ComoComando();
            ResultadoComando fin;
            try
            {
                // Act
                fin = r.Estado.IsFinal() ? r : await h.LeerSalidaAsync(r.Id, 0, 60).ComoComando();
            }
            finally
            {
                // Si se quedó abriendo la FIFO, se suelta: abierta para leer y escribir no se bloquea y cuenta como escritor.
                if (InteropLinux.TryLeerEstadoRuta(fifo, out InteropLinux.Estado estado, out _) && (estado.Modo & InteropLinux.TipoMascara) == InteropLinux.TipoFifo)
                {
                    using SafeFileHandle soltar = File.OpenHandle(fifo, FileMode.Open, FileAccess.ReadWrite);
                }

                _ = await EsperarFinAsync(h, r.Id);
            }

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            _ = (await File.ReadAllBytesAsync(fifo)).Should().Equal(x, "la FIFO se sustituye por el archivo bajado");
        }

        // Sin overwrite, el destino aparece mientras se coloca y a la vez llega ssh_cancel (ya mirada la cancelación antes de
        // colocar: AlColocarBajadaPrueba; uno que llega antes no deja colocar, BajadaReanudadaAtiendeLaCancelacionTests): la
        // respuesta no dice que lo bajado sigue en el temporal y que se borró a la vez, sino lo que pasó con él. Con flock, se borró; sin flock (simulado con el
        // gancho del bloqueo: ENOTSUP), no se sabe si lo tiene otra bajada y no se borra.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DestinoQueApareceAlColocarConSshCancel_LaRespuestaDiceSoloLoQuePasoConElTemporal(bool isSinFlock)
        {
            // Arrange
            byte[] x = Aleatorio(Trozo + 3);
            await File.WriteAllBytesAsync(Remoto("x.bin"), x);
            string destino = Path.Combine(Recepcion, "aparece.bin");
            string parcial = Path.Combine(ParcialesRecepcion, ".aparece.bin.ns_parcial");
            TaskCompletionSource<string> lanzada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ResultadoComando>? cancelacion = null;
            HerramientasSsh h = new(_gestor, Opciones)
            {
                AlColocarBajadaPrueba = async () =>
                {
                    await File.WriteAllBytesAsync(destino, [1, 2, 3]);
                    // CancelarAsync pide la cancelación antes de su primera espera: la bajada la ve al seguir.
                    cancelacion = Herramientas().CancelarAsync(await lanzada.Task.WaitAsync(TimeSpan.FromSeconds(30))).ComoComando();
                }
            };
            if (isSinFlock)
                ParcialBajada.ErrorBloqueoPrueba.Value = 95; // ENOTSUP

            // Act
            ResultadoComando fin;
            try
            {
                ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("x.bin"), "aparece.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 0).ComoComando();
                lanzada.SetResult(r.Id);
                fin = r.Estado.IsFinal() ? r : await EsperarFinAsync(h, r.Id);
            }
            finally
            {
                ParcialBajada.ErrorBloqueoPrueba.Value = null;
            }

            _ = await (cancelacion ?? throw new InvalidOperationException("la bajada no llegó a colocar"));

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Cancelado, fin.Salida);
            _ = fin.Salida.Should().Contain("apareció mientras se bajaba").And.NotContain("sigue en", "lo que pasó con el temporal se dice una vez, y es lo que pasó");
            _ = File.ReadAllBytes(destino).Should().Equal([1, 2, 3], "el archivo que apareció no se sobrescribe");
            if (isSinFlock)
            {
                _ = fin.Salida.Should().Contain("no se ha borrado: no se pudo tomar su bloqueo (flock: ").And.NotContain("Se borró");
                _ = File.Exists(parcial).Should().BeTrue("sin bloqueo no se sabe si es de otra bajada: no se borra");
            }
            else
            {
                _ = fin.Salida.Should().Contain("Se borró lo bajado.");
                _ = File.Exists(parcial).Should().BeFalse("ssh_cancel borra lo bajado");
            }
        }

        // Dos bajadas al mismo nombreLocal en el mismo proceso: la segunda falla al momento citando el id de la primera, sin
        // bajar nada y sin tocar su temporal; la primera termina con lo suyo.
        [Fact]
        public async Task DosBajadasAlMismoNombreLocalEnElMismoProceso_LaSegundaFallaAlMomentoCitandoLaPrimera()
        {
            // Arrange
            byte[] x = Aleatorio(Trozo + 5);
            byte[] y = Aleatorio(Trozo + 9);
            await File.WriteAllBytesAsync(Remoto("x.bin"), x);
            await File.WriteAllBytesAsync(Remoto("y.bin"), y);
            TaskCompletionSource llegada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource permiso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HerramientasSsh primera = new(_gestor, Opciones)
            {
                AntesDeColocarBajadaPrueba = async () =>
                {
                    _ = llegada.TrySetResult();
                    await permiso.Task.WaitAsync(TimeSpan.FromSeconds(60));
                }
            };
            ResultadoComando r = await primera.BajarArchivoAsync(Destino, Remoto("x.bin"), "mismo.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 0).ComoComando();

            // Act
            Exception? error;
            try
            {
                await llegada.Task.WaitAsync(TimeSpan.FromSeconds(60));
                error = await Record.ExceptionAsync(() => Herramientas().BajarArchivoAsync(Destino, Remoto("y.bin"), "mismo.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 30));
            }
            finally
            {
                _ = permiso.TrySetResult();
            }

            ResultadoComando fin = r.Estado.IsFinal() ? r : await EsperarFinAsync(primera, r.Id);

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            _ = error!.Message.Should().Contain($"Ya hay otra bajada en curso hacia {Path.Combine(Recepcion, "mismo.bin")} (petición {r.Id})").And.Contain("No se ha bajado nada");
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            _ = (await File.ReadAllBytesAsync(Path.Combine(Recepcion, "mismo.bin"))).Should().Equal(x);
        }

        // Justo antes de colocarlo, el nombre del temporal pasa a ser otro archivo (lo que deja .NET cuando a otro proceso le
        // falla la reserva: cierra y borra por su nombre el temporal que ya tenía abierto esta bajada, y un tercero crea otro con
        // ese nombre) o deja de existir (el mismo borrado, sin tercero). Lo que se coloca y se da por verificado tiene que ser
        // lo que se bajó y comprobó: se mira que el nombre siga siendo el archivo abierto, y si no, no se coloca nada, no se toca
        // lo que haya y la respuesta dice lo que queda de verdad.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TemporalQueOtroCambiaPorSuNombreAntesDeColocar_NoSeColocaComoVerificado(bool isOtroConElNombre)
        {
            // Arrange
            byte[] x = Aleatorio(Trozo + 11);
            byte[] deOtra = Aleatorio(Trozo + 11);
            await File.WriteAllBytesAsync(Remoto("x.bin"), x);
            string destino = Path.Combine(Recepcion, "cambiado.bin");
            string parcial = Path.Combine(ParcialesRecepcion, ".cambiado.bin.ns_parcial");
            int veces = 0;
            ParcialBajada.AntesDeRenombrarPrueba.Value = ruta =>
            {
                if (Interlocked.Increment(ref veces) != 1)
                    return;

                File.Delete(ruta);
                if (isOtroConElNombre)
                    File.WriteAllBytes(ruta, deOtra);
            };
            HerramientasSsh h = Herramientas();

            // Act
            ResultadoComando fin;
            try
            {
                ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("x.bin"), "cambiado.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 0).ComoComando();
                fin = r.Estado.IsFinal() ? r : await EsperarFinAsync(h, r.Id);
            }
            finally
            {
                ParcialBajada.AntesDeRenombrarPrueba.Value = null;
            }

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Error, fin.Salida);
            _ = fin.Salida.Should().NotContain("Verificado").And.NotContain("Se borró").And.NotContain("Lo bajado se conserva");
            _ = File.Exists(destino).Should().BeFalse("no se coloca lo que no es lo bajado y comprobado");
            if (isOtroConElNombre)
            {
                _ = fin.Salida.Should().Contain("es de otra bajada: no se ha tocado");
                _ = File.ReadAllBytes(parcial).Should().Equal(deOtra, "el temporal que ahora tiene el nombre es de otra bajada: no se toca");
            }
            else
            {
                _ = fin.Salida.Should().Contain("No queda nada a medias en la bandeja.").And.NotContain("es de otra bajada");
                _ = File.Exists(parcial).Should().BeFalse();
            }
        }

        // Lo mismo al borrarlo: una bajada que se cancela con su temporal abierto lo borra por su nombre, y si ese nombre ya es el
        // temporal de otra (el mismo borrado por nombre de .NET y una tercera), la dejaba sin nada que colocar. Se borra solo si
        // el nombre sigue siendo el archivo abierto.
        [Fact]
        public async Task TemporalQueOtroCambiaPorSuNombreAntesDeBorrarlo_NoSeBorraElDeLaOtra()
        {
            // Arrange
            byte[] x = Aleatorio(Trozo + 13);
            byte[] deOtra = Aleatorio(Trozo + 13);
            await File.WriteAllBytesAsync(Remoto("x.bin"), x);
            string parcial = Path.Combine(ParcialesRecepcion, ".borrado.bin.ns_parcial");
            TaskCompletionSource<string> lanzada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ResultadoComando>? cancelacion = null;
            int veces = 0;
            ParcialBajada.AntesDeBorrarPrueba.Value = ruta =>
            {
                if (Interlocked.Increment(ref veces) != 1)
                    return;

                File.Delete(ruta);
                File.WriteAllBytes(ruta, deOtra);
            };
            HerramientasSsh h = new(_gestor, Opciones)
            {
                AntesDeColocarBajadaPrueba = async () =>
                {
                    // ssh_cancel con el temporal aún abierto; la bajada lo ve en su paso siguiente (aquí, al volver del gancho).
                    cancelacion = Herramientas().CancelarAsync(await lanzada.Task.WaitAsync(TimeSpan.FromSeconds(30))).ComoComando();
                    throw new OperationCanceledException("ssh_cancel antes de colocar");
                }
            };

            // Act
            ResultadoComando fin;
            try
            {
                ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("x.bin"), "borrado.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 0).ComoComando();
                lanzada.SetResult(r.Id);
                fin = r.Estado.IsFinal() ? r : await EsperarFinAsync(h, r.Id);
            }
            finally
            {
                ParcialBajada.AntesDeBorrarPrueba.Value = null;
            }

            _ = await (cancelacion ?? throw new InvalidOperationException("la bajada no llegó a colocar"));

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Cancelado, fin.Salida);
            _ = veces.Should().Be(1, "la bajada cancelada fue a borrar su temporal abierto");
            _ = File.ReadAllBytes(parcial).Should().Equal(deOtra, "el temporal que ahora tiene el nombre es de otra bajada: no se borra");
            _ = File.Exists(Path.Combine(Recepcion, "borrado.bin")).Should().BeFalse();
        }
    }
}

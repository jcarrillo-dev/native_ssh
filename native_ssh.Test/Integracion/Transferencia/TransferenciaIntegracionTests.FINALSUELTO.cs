using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Transferencia;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // Cuando el final de una transferencia ya se lee (ssh_output, ssh_cancel, la propia respuesta), lo que necesita la llamada
    // siguiente ya está suelto: la reserva de su temporal y los archivos locales abiertos. Repetir la misma transferencia en
    // seguida (lo que pide el error de una cortada, para reanudar) no choca con ella («Ya hay otra … en curso», que es la suya).
    // El gancho TrasPublicarFinalPrueba retiene la transferencia justo después de publicar su final: la ventana que, con la
    // CPU saturada, quedaba abierta un instante. Terminada, cortada por su plazo y cancelada con ssh_cancel.
    public abstract partial class TransferenciaIntegracionTests
    {
        private static readonly TimeSpan LimiteRetenida = TimeSpan.FromSeconds(60);

        // Los descriptores de este proceso abiertos sobre un archivo de 'isRuta'.
        private static string[] DescriptoresAbiertos(Func<string, bool> isRuta)
        {
            List<string> abiertos = [];
            foreach (string descriptor in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
            {
                string? destino;
                try
                {
                    destino = new FileInfo(descriptor).LinkTarget;
                }
                catch (FileNotFoundException)
                {
                    // Flujo normal: el descriptor se cerró entre listarlo y leerlo (no es de la transferencia retenida).
                    continue;
                }

                if (destino is not null && isRuta(destino))
                    abiertos.Add(destino);
            }

            return [.. abiertos];
        }

        // La primera transferencia de la prueba, con el gancho que la retiene tras publicar su final: 'publicado' se completa
        // entonces y la transferencia espera a 'soltar'. Con un final cortado, una pausa larga antes de cada trozo: el plazo de
        // 1 s o ssh_cancel la cortan antes de que mueva ninguno.
        private HerramientasSsh Retenida(string fin, TaskCompletionSource publicado, TaskCompletionSource soltar) => new(_gestor, Opciones)
        {
            PausaEntreTrozos = fin == "completada" ? TimeSpan.Zero : TimeSpan.FromSeconds(30),
            TrasPublicarFinalPrueba = async peticion =>
            {
                _ = publicado.TrySetResult();
                await soltar.Task.WaitAsync(LimiteRetenida).ConfigureAwait(false);
            }
        };

        private static EstadoPeticionEnum EstadoDeFin(string fin) => fin switch
        {
            "completada" => EstadoPeticionEnum.Completado,
            "plazo" => EstadoPeticionEnum.TiempoAgotado,
            _ => EstadoPeticionEnum.Cancelado
        };

        // Con 'cancelada', ssh_cancel en cuanto la transferencia está en marcha (su respuesta espera al final publicado).
        private static async Task CortarSiHaceFaltaAsync(HerramientasSsh h, string fin, string id)
        {
            if (fin != "cancelada")
                return;

            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias?.SingleOrDefault(t => t.Id == id) is { Fase: "bajando" or "subiendo" }, EsperasPrueba.LimiteShell);
            ResultadoComando cancelada = await h.CancelarAsync(id).ComoComando();
            _ = cancelada.Estado.Should().Be(EstadoPeticionEnum.Cancelado, cancelada.Salida);
        }

        private static async Task<(ResultadoComando? Resultado, string? Error)> IntentarAsync(Task<ResultadoComando> llamada)
        {
            try
            {
                return (await llamada, null);
            }
            catch (NativeSshException ex)
            {
                return (null, ex.Message);
            }
        }

        [Theory]
        [InlineData("completada")]
        [InlineData("plazo")]
        [InlineData("cancelada")]
        public async Task Bajar_EnCuantoSeLeeSuFinal_RepetirlaNoChocaConEllaNiDejaNadaAbierto(string fin)
        {
            // Arrange
            byte[] datos = Aleatorio(4 * Trozo);
            await File.WriteAllBytesAsync(Remoto("f.bin"), datos);
            string rutaLocal = Path.Combine(Recepcion, "f.bin");
            TaskCompletionSource publicado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HerramientasSsh primera = Retenida(fin, publicado, soltar);
            try
            {
                ResultadoComando lanzada = await primera.BajarArchivoAsync(Destino, Remoto("f.bin"), "f.bin", overwrite: true, timeoutSegundos: fin == "plazo" ? 1 : 120, esperarSegundos: 0).ComoComando();
                await CortarSiHaceFaltaAsync(primera, fin, lanzada.Id);
                await publicado.Task.WaitAsync(LimiteRetenida);
                ResultadoComando final = await primera.LeerSalidaAsync(lanzada.Id, esperarSegundos: 0).ComoComando();
                string[] abiertos = DescriptoresAbiertos(d => d.StartsWith(ParcialesRecepcion, StringComparison.Ordinal) || d.StartsWith(rutaLocal, StringComparison.Ordinal));

                // Act: la misma bajada otra vez, con la primera aún retenida tras su final.
                (ResultadoComando? repetida, string? error) = await IntentarAsync(Herramientas().BajarArchivoAsync(Destino, Remoto("f.bin"), "f.bin", overwrite: true, esperarSegundos: 120).ComoComando());

                // Assert: todas a la vez (cada una es parte de lo mismo: lo que necesita la siguiente ya está suelto).
                using (new AssertionScope())
                {
                    _ = final.Estado.Should().Be(EstadoDeFin(fin), final.Salida);
                    _ = abiertos.Should().BeEmpty("con el final publicado, el temporal y el archivo bajado ya están cerrados");
                    _ = error.Should().BeNull("la primera ya dijo su final: repetirla no puede chocar con ella");
                }

                _ = repetida!.Estado.Should().Be(EstadoPeticionEnum.Completado, repetida.Salida);
                _ = File.ReadAllBytes(rutaLocal).Should().Equal(datos);
            }
            finally
            {
                _ = soltar.TrySetResult();
            }
        }

        [Theory]
        [InlineData("completada")]
        [InlineData("plazo")]
        [InlineData("cancelada")]
        public async Task Subir_EnCuantoSeLeeSuFinal_RepetirlaNoChocaConEllaNiDejaNadaAbierto(string fin)
        {
            // Arrange
            byte[] datos = EnEnvio("s.bin", Aleatorio(4 * Trozo));
            string rutaEnvio = Path.Combine(Envio, "s.bin");
            TaskCompletionSource publicado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HerramientasSsh primera = Retenida(fin, publicado, soltar);
            try
            {
                ResultadoComando lanzada = await primera.SubirArchivoAsync(Destino, "s.bin", Remoto("s.bin"), overwrite: true, timeoutSegundos: fin == "plazo" ? 1 : 120, esperarSegundos: 0).ComoComando();
                await CortarSiHaceFaltaAsync(primera, fin, lanzada.Id);
                await publicado.Task.WaitAsync(LimiteRetenida);
                ResultadoComando final = await primera.LeerSalidaAsync(lanzada.Id, esperarSegundos: 0).ComoComando();
                string[] abiertos = DescriptoresAbiertos(d => d.StartsWith(rutaEnvio, StringComparison.Ordinal));

                // Act: la misma subida otra vez, con la primera aún retenida tras su final.
                (ResultadoComando? repetida, string? error) = await IntentarAsync(Herramientas().SubirArchivoAsync(Destino, "s.bin", Remoto("s.bin"), overwrite: true, esperarSegundos: 120).ComoComando());

                // Assert: todas a la vez (cada una es parte de lo mismo: lo que necesita la siguiente ya está suelto).
                using (new AssertionScope())
                {
                    _ = final.Estado.Should().Be(EstadoDeFin(fin), final.Salida);
                    _ = abiertos.Should().BeEmpty("con el final publicado, el archivo local de la subida ya está cerrado");
                    _ = error.Should().BeNull("la primera ya dijo su final: repetirla no puede chocar con ella");
                }

                _ = repetida!.Estado.Should().Be(EstadoPeticionEnum.Completado, repetida.Salida);
                _ = File.ReadAllBytes(Remoto("s.bin")).Should().Equal(datos);
            }
            finally
            {
                _ = soltar.TrySetResult();
            }
        }

        // La reserva se suelta antes de publicar el final y, por si algo falla antes (dentro del propio catch), otra vez en el
        // finally. Aquí falla el borrado del temporal recién creado de una bajada cancelada, con una excepción que
        // ResolverParcialLocal no espera: sin el finally, la reserva quedaba tomada para siempre y toda bajada a ese nombreLocal
        // chocaba con «Ya hay otra bajada en curso». Se cancela pidiéndoselo a la petición, sin ssh_cancel: su respuesta
        // esperaría a un final que esa bajada ya no publica.
        [Fact]
        public async Task Bajar_SiFallaAlResolverSuTemporal_ElFinallySueltaLaReserva()
        {
            // Arrange
            byte[] datos = Aleatorio(2 * Trozo);
            await File.WriteAllBytesAsync(Remoto("r.bin"), datos);
            TaskCompletionSource<string> borrando = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ParcialBajada.AntesDeBorrarPrueba.Value = parcial =>
            {
                _ = borrando.TrySetResult(parcial);
                throw new InvalidOperationException("Fallo simulado al borrar el temporal de la bajada.");
            };
            string clave;
            try
            {
                // Act: cancelada antes del primer trozo (la pausa de 30 s), con su temporal recién creado y sin datos, que se borra.
                HerramientasSsh h = Herramientas(pausa: TimeSpan.FromSeconds(30));
                ResultadoComando lanzada = await h.BajarArchivoAsync(Destino, Remoto("r.bin"), "r.bin", overwrite: true, esperarSegundos: 0).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias?.SingleOrDefault(t => t.Id == lanzada.Id) is { Fase: "bajando" }, EsperasPrueba.LimiteShell);
                _ = _gestor.BuscarPeticion(lanzada.Id).SolicitarCancelacion();
                clave = ParcialBajada.ClaveEnUso(await borrando.Task.WaitAsync(LimiteRetenida));
            }
            finally
            {
                ParcialBajada.AntesDeBorrarPrueba.Value = null;
            }

            // Assert: suelta, y la misma bajada otra vez llega a su fin.
            await EsperasPrueba.EsperarHastaAsync(() => HerramientasSsh.ReservaDeTemporal(clave) is null, EsperasPrueba.LimiteShell);
            ResultadoComando repetida = await Herramientas().BajarArchivoAsync(Destino, Remoto("r.bin"), "r.bin", overwrite: true, esperarSegundos: 120).ComoComando();
            _ = repetida.Estado.Should().Be(EstadoPeticionEnum.Completado, repetida.Salida);
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "r.bin")).Should().Equal(datos);
        }

        // La reserva de una bajada cortada se suelta después de resolver su temporal (borrarlo o conservarlo), no antes: es lo que
        // protege, y otra bajada al mismo nombreLocal no puede tomarlo mientras esta lo borra. Aquí, cancelada antes del primer
        // trozo: su temporal, recién creado y sin datos, se borra.
        [Fact]
        public async Task Bajar_Cancelada_MientrasBorraSuTemporalLaReservaSigueSiendoSuya()
        {
            // Arrange
            await File.WriteAllBytesAsync(Remoto("o.bin"), Aleatorio(2 * Trozo));
            TaskCompletionSource<(string Clave, string? Reserva)> alBorrar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ParcialBajada.AntesDeBorrarPrueba.Value = parcial => _ = alBorrar.TrySetResult((ParcialBajada.ClaveEnUso(parcial), HerramientasSsh.ReservaDeTemporal(ParcialBajada.ClaveEnUso(parcial))));
            HerramientasSsh h = Herramientas(pausa: TimeSpan.FromSeconds(30));
            ResultadoComando lanzada;
            ResultadoComando cancelada;
            (string Clave, string? Reserva) visto;
            try
            {
                // Act
                lanzada = await h.BajarArchivoAsync(Destino, Remoto("o.bin"), "o.bin", overwrite: true, esperarSegundos: 0).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias?.SingleOrDefault(t => t.Id == lanzada.Id) is { Fase: "bajando" }, EsperasPrueba.LimiteShell);
                cancelada = await h.CancelarAsync(lanzada.Id).ComoComando();
                visto = await alBorrar.Task.WaitAsync(LimiteRetenida);
            }
            finally
            {
                ParcialBajada.AntesDeBorrarPrueba.Value = null;
            }

            // Assert
            _ = cancelada.Estado.Should().Be(EstadoPeticionEnum.Cancelado, cancelada.Salida);
            _ = visto.Reserva.Should().Be(lanzada.Id, "mientras borra su temporal, la reserva sigue siendo de la bajada cancelada");
            _ = HerramientasSsh.ReservaDeTemporal(visto.Clave).Should().BeNull("con su final ya publicado, la reserva está suelta");
        }
    }
}

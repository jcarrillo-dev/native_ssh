using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Seguridad;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Seguridad
{
    // La lectura de las entradas al arrancar (DestinosSoloLectura.LeerAlArrancar): nadie la espera, y la de una entrada que no se pudo leer se
    // repite cada vez más tarde, sin que nadie compruebe nada entretanto. El tiempo lo mueve la prueba.
    public sealed partial class DestinosSoloLecturaTests
    {
        private static readonly TimeSpan LimiteAlArrancar = TimeSpan.FromSeconds(30);

        private static TimeSpan[] Segundos(params int[] segundos) => Array.ConvertAll(segundos, s => TimeSpan.FromSeconds(s));

        // La lectura número 'vez' ya falló, y la siguiente espera su turno.
        private static Task EsperarTurnoAsync(RelojManual reloj, int vez) => EsperasPrueba.EsperarHastaAsync(() => reloj.Plazos.Length == vez, LimiteAlArrancar);

        // Con ella en marcha, native_ssh ya ha arrancado. Un fallo imprevisto queda observado, y la comprobación, que lee otra vez, no espera a que
        // se repita.
        [Fact]
        public async Task LeerAlArrancar_NiEsperaNiImpideArrancar()
        {
            // Arrange
            InvalidOperationException fallo = new("no se pudo leer");
            int lecturas = 0;
            using ManualResetEventSlim sigue = new();
            using CancellationTokenSource cierre = new();
            DestinosSoloLectura destinos = ConConfiguracion("prod.ejemplo", (_, _, _) =>
                Interlocked.Increment(ref lecturas) == 1 && sigue.Wait(LimiteAlArrancar) ? throw fallo : "10.0.0.6");
            TaskCompletionSource<string> observado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void AlObservar(string que, Exception ex)
            {
                if (ReferenceEquals(ex.InnerException, fallo))
                    _ = observado.TrySetResult(que);
            }

            TareasAbandonadas.OnFalloObservadoPruebaEvent += AlObservar;
            try
            {
                // Act
                destinos.LeerAlArrancar(new RelojManual(), cierre.Token);
                bool isEsperada = destinos.LecturaAlArrancar!.IsCompleted;
                sigue.Set();
                string que = await observado.Task.WaitAsync(LimiteAlArrancar);
                ComprobacionSoloLectura alDeSiempre = await ComprobarAsync(destinos, "root@10.0.0.6");

                // Assert
                _ = isEsperada.Should().BeFalse();
                _ = que.Should().Be("la lectura de las entradas de solo lectura al arrancar");
                _ = alDeSiempre.Should().Be(Protegido);
            }
            finally
            {
                TareasAbandonadas.OnFalloObservadoPruebaEvent -= AlObservar;
                cierre.Cancel();
            }
        }

        // Falla dos veces por algo pasajero y a la tercera sale: desde ahí su servidor está protegido, aunque el archivo se quede después a medias
        // y nadie haya comprobado nada antes. Se repite solo la que falló, para no ejecutar otra vez los Match exec de las demás; con un fallo
        // imprevisto no se sabe cuál fue, y se repiten todas.
        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 3)]
        public async Task LeerAlArrancar_EntradaQueNoSePudoLeer_SeRepiteHastaQueSale(bool isImprevisto, int lecturasDeLaOtra)
        {
            // Arrange
            RelojManual reloj = new();
            Exception fallo = isImprevisto ? new InvalidOperationException("imprevisto") : new NativeSshException("no se pudo leer");
            string? hostName = "10.0.0.6";
            int lecturas = 0;
            int deLaOtra = 0;
            DestinosSoloLectura destinos = ConConfiguracion("prod.ejemplo, mi-portatil", (_, servidor, _) =>
            {
                if (servidor == "prod.ejemplo")
                    return Interlocked.Increment(ref lecturas) > 2 ? hostName : throw fallo;
                _ = Interlocked.Increment(ref deLaOtra);
                return null;
            });

            // Act
            destinos.LeerAlArrancar(reloj, CancellationToken.None);
            await EsperarTurnoAsync(reloj, 1);
            reloj.Avanzar(TimeSpan.FromSeconds(1));
            await EsperarTurnoAsync(reloj, 2);
            reloj.Avanzar(TimeSpan.FromSeconds(2));
            await destinos.RepeticionAlArrancar!.WaitAsync(LimiteAlArrancar);
            (int lecturasAlArrancar, int deLaOtraAlArrancar) = (lecturas, deLaOtra);
            hostName = null;
            ComprobacionSoloLectura alDeSiempre = await ComprobarAsync(destinos, "root@10.0.0.6");

            // Assert
            _ = alDeSiempre.Should().Be(Protegido);
            _ = reloj.Plazos.Should().Equal(Segundos(1, 2));
            _ = lecturasAlArrancar.Should().Be(3);
            _ = deLaOtraAlArrancar.Should().Be(lecturasDeLaOtra);
        }

        // Un Match exec que siempre agota su plazo no se ejecuta sin fin: diez lecturas en unos ocho minutos y medio.
        [Fact]
        public async Task LeerAlArrancar_EntradaQueNuncaSeLee_DejaDeRepetirse()
        {
            // Arrange
            TimeSpan[] esperas = Segundos(1, 2, 4, 8, 16, 32, 64, 128, 256);
            RelojManual reloj = new();
            int lecturas = 0;
            DestinosSoloLectura destinos = ConConfiguracion("prod.ejemplo", (_, _, _) =>
            {
                _ = Interlocked.Increment(ref lecturas);
                throw new NativeSshException("no se pudo leer");
            });

            // Act
            destinos.LeerAlArrancar(reloj, CancellationToken.None);
            for (int i = 0; i < esperas.Length; i++)
            {
                await EsperarTurnoAsync(reloj, i + 1);
                reloj.Avanzar(esperas[i]);
            }

            await destinos.RepeticionAlArrancar!.WaitAsync(LimiteAlArrancar);

            // Assert
            _ = reloj.Plazos.Should().Equal(esperas);
            _ = lecturas.Should().Be(10);
        }

        // Al cerrarse native_ssh no empieza ninguna más: ni la que esperaba su turno ni la siguiente a la que estaba en marcha.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task LeerAlArrancar_AlCerrarseNativeSsh_NoEmpiezaOtra(bool isLeyendo)
        {
            // Arrange
            RelojManual reloj = new();
            int lecturas = 0;
            using ManualResetEventSlim sigue = new(!isLeyendo);
            using CancellationTokenSource cierre = new();
            DestinosSoloLectura destinos = ConConfiguracion("prod.ejemplo", (_, _, _) =>
            {
                _ = Interlocked.Increment(ref lecturas);
                _ = sigue.Wait(LimiteAlArrancar);
                throw new NativeSshException("no se pudo leer");
            });
            destinos.LeerAlArrancar(reloj, cierre.Token);
            await EsperasPrueba.EsperarHastaAsync(() => isLeyendo ? Volatile.Read(ref lecturas) == 1 : reloj.Plazos.Length == 1, LimiteAlArrancar);

            // Act
            cierre.Cancel();
            sigue.Set();
            await destinos.RepeticionAlArrancar!.WaitAsync(LimiteAlArrancar);

            // Assert
            _ = lecturas.Should().Be(1);
        }
    }
}

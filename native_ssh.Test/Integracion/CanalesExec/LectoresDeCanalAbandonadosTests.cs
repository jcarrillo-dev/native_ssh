using NativeSsh.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.CanalesExec
{
    // Con el canal exec de verdad: si la conexión cae con el comando en curso, la operación termina con su error sin esperar a
    // sus lectores; si fallan después, su fallo se observa (TareasAbandonadas, EventId 17). El WhenAll de los lectores observaba
    // a los de dentro, pero no a sí mismo, y quedaba como una excepción de tarea sin observar.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed class LectoresDeCanalAbandonadosTests : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_lectores_{Guid.NewGuid():N}")).FullName;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _sshd.Dispose();
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ConexionQueCaeConElComandoEnCurso_SusLectoresQuedanObservados(bool isConFlujos)
        {
            // Arrange
            string empezado = Path.Combine(_directorio, $"empezado_{isConFlujos}");
            string script = $"printf x; : > '{empezado}'; sleep 30";
            ConcurrentBag<string> observadas = [];
            void AlObservar(string que, Task tarea)
            {
                if (que.Contains("canal exec", StringComparison.Ordinal))
                    observadas.Add(que);
            }

            SesionShell sesion = _sshd.Sshd.Sesion();
            await using (sesion.ConfigureAwait(false))
            {
                TareasAbandonadas.OnObservadaPruebaEvent += AlObservar;
                try
                {
                    Task canal = isConFlujos
                        ? sesion.EjecutarExecConFlujoAsync(script, null, Stream.Null, static _ => { }, TimeSpan.FromSeconds(60), null, CancellationToken.None)
                        : sesion.EjecutarExecAsync(script, TimeSpan.FromSeconds(60), CancellationToken.None);
                    await EsperasPrueba.EsperarHastaAsync(() => File.Exists(empezado) || canal.IsCompleted, TimeSpan.FromSeconds(30));
                    _ = canal.IsCompleted.Should().BeFalse("precondición: el comando sigue en curso");

                    // Act: la conexión cae (los procesos del sshd propio de esta conexión, por su pid).
                    _ = BashLocal.Ejecutar($"kill -KILL {string.Join(' ', _sshd.Sshd.ProcesosDeConexion())}");
                    Exception? error = await Record.ExceptionAsync(() => canal.WaitAsync(TimeSpan.FromSeconds(30)));

                    // Assert
                    _ = error.Should().NotBeNull("precondición: la operación termina con el error de la conexión caída").And.NotBeOfType<TimeoutException>();
                    _ = observadas.Should().NotBeEmpty("los lectores del canal que no se entregó quedan observados");
                }
                finally
                {
                    TareasAbandonadas.OnObservadaPruebaEvent -= AlObservar;
                }
            }
        }

        // Lo mismo con un lector que falla (la escritura de lo leído lanza, por el gancho de FlujoBorrable): la conexión cae, la
        // operación termina con su error sin esperar a los lectores, y el fallo del lector, que ya nadie espera, se observa
        // (TareasAbandonadas, EventId 17); antes quedaba como una excepción de tarea sin observar. La de arriba solo ve que los
        // lectores pasan a Observar; esta, que el fallo de uno llega a quien lo observa.
        [Fact]
        public async Task ConexionQueCaeConUnLectorQueFalla_SuFalloSeObserva()
        {
            // Arrange
            string empezado = Path.Combine(_directorio, "empezado_lector");
            IOException fallo = new("el lector falló (prueba)");
            TaskCompletionSource enElLector = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltarLector = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int llamadas = 0;
            TaskCompletionSource<string> observado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void AlObservar(string que, Exception ex)
            {
                if (ex is AggregateException agregada && agregada.Flatten().InnerExceptions.Any(i => ReferenceEquals(i, fallo)))
                    _ = observado.TrySetResult(que);
            }

            SesionShell sesion = _sshd.Sshd.Sesion();
            await using (sesion.ConfigureAwait(false))
            {
                TareasAbandonadas.OnFalloObservadoPruebaEvent += AlObservar;
                FlujoBorrable.EnEscrituraPrueba.Value = (_, _) =>
                {
                    if (Interlocked.Increment(ref llamadas) != 1)
                        return;
                    _ = enElLector.TrySetResult();
                    _ = soltarLector.Task.Wait(TimeSpan.FromSeconds(60));
                    throw fallo;
                };
                try
                {
                    Task canal = sesion.EjecutarExecAsync($"printf x; : > '{empezado}'; sleep 30", TimeSpan.FromSeconds(60), CancellationToken.None);
                    await enElLector.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    await EsperasPrueba.EsperarHastaAsync(() => File.Exists(empezado) || canal.IsCompleted, TimeSpan.FromSeconds(30));
                    _ = canal.IsCompleted.Should().BeFalse("precondición: el comando sigue en curso");

                    // Act: la conexión cae (los procesos del sshd propio de esta conexión, por su pid) y después el lector falla.
                    _ = BashLocal.Ejecutar($"kill -KILL {string.Join(' ', _sshd.Sshd.ProcesosDeConexion())}");
                    await EsperasPrueba.EsperarHastaAsync(() => !sesion.IsConectada, TimeSpan.FromSeconds(30));
                    _ = soltarLector.TrySetResult();
                    Exception? error = await Record.ExceptionAsync(() => canal.WaitAsync(TimeSpan.FromSeconds(30)));
                    string que = await observado.Task.WaitAsync(TimeSpan.FromSeconds(30));

                    // Assert
                    _ = error.Should().NotBeNull("precondición: la operación termina con un error").And.NotBeOfType<TimeoutException>();
                    _ = que.Should().Be("las lecturas de un canal exec que no se entregó");
                }
                finally
                {
                    _ = soltarLector.TrySetResult();
                    FlujoBorrable.EnEscrituraPrueba.Value = null;
                    TareasAbandonadas.OnFalloObservadoPruebaEvent -= AlObservar;
                }
            }
        }
    }
}

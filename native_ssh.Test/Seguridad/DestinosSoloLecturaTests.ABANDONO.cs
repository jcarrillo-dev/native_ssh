using System.Linq;
using System.Net;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Sistema;

namespace NativeSsh.Test.Seguridad
{
    public sealed partial class DestinosSoloLecturaTests
    {
        // Una resolución que vence su límite (contado desde que se pidió) antes que su propio plazo, como cuando el grupo de hilos
        // tarda en arrancarla, deja de esperar al resolver y lo para: el token que recibió se cancela antes de que la resolución
        // termine. Antes el plazo se liberaba sin cancelarse y, en Linux, el proceso de resolución seguía vivo hasta su tope
        // interno (30 s), fuera de los que se esperan al cerrar. La pedida se adelanta con el gancho, sin esperar por el reloj.
        [Fact]
        public async Task ResolucionQueVenceSuLimiteAntesQueSuPlazo_CancelaElTokenDelResolver()
        {
            // Arrange
            TaskCompletionSource<CancellationToken> recibido = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<ResultadoResolucion> nunca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ResultadoResolucion> ResolverDestino(string nombre, CancellationToken plazo)
            {
                _ = recibido.TrySetResult(plazo);
                return nunca.Task;
            }

            static Task<DireccionesPorFamilia> ResolverEntrada(string nombre, CancellationToken plazo) =>
                Task.FromResult(new DireccionesPorFamilia([IPAddress.Parse("10.0.0.5")], []));

            DestinosSoloLectura destinos = DestinosSoloLectura.ConResolutores("10.0.0.5", ResolverDestino, ResolverEntrada, () => []);
            destinos.AntiguedadPedidaPrueba = TimeSpan.FromMilliseconds(4000);

            // Act
            ComprobacionSoloLectura comprobacion = await destinos.ComprobarAsync(Destino("root@colgado.ejemplo"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            CancellationToken token = await recibido.Task.WaitAsync(TimeSpan.FromSeconds(10));
            bool isCancelado = token.IsCancellationRequested;
            _ = nunca.TrySetResult(new ResultadoResolucion([IPAddress.Parse("192.0.2.1")]));

            // Assert
            _ = comprobacion.IsSoloLectura.Should().BeTrue("precondición: sin resolver, falla cerrado");
            _ = isCancelado.Should().BeTrue("al dejar de esperar al resolver, se le cancela su plazo");
        }

        // La resolución que vence su límite (contado desde que se pidió, adelantado con el gancho) deja de esperarse y, si su
        // resolver falla después, su fallo tiene quien lo observe (TareasAbandonadas, «tras vencer su límite»). Sin esperas por
        // tiempo: el resolver falla cuando la prueba lo dice, ya devuelta la comprobación.
        [Fact]
        public async Task ResolucionQueVenceSuLimite_SiSuResolverFallaDespues_SuFalloSeObserva()
        {
            // Arrange
            IOException fallo = new("el resolver falló tras vencer el límite");
            TaskCompletionSource<ResultadoResolucion> resultado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ResultadoResolucion> ResolverDestino(string nombre, CancellationToken plazo) => resultado.Task;

            static Task<DireccionesPorFamilia> ResolverEntrada(string nombre, CancellationToken plazo) =>
                Task.FromResult(new DireccionesPorFamilia([IPAddress.Parse("10.0.0.5")], []));

            TaskCompletionSource<string> observado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void AlObservar(string que, Exception ex)
            {
                if (ReferenceEquals(ex, fallo) || (ex is AggregateException agregada && agregada.Flatten().InnerExceptions.Any(i => ReferenceEquals(i, fallo))))
                    _ = observado.TrySetResult(que);
            }

            NativeSsh.Comun.TareasAbandonadas.OnFalloObservadoPruebaEvent += AlObservar;
            try
            {
                DestinosSoloLectura destinos = DestinosSoloLectura.ConResolutores("10.0.0.5", ResolverDestino, ResolverEntrada, () => []);
                destinos.AntiguedadPedidaPrueba = TimeSpan.FromMilliseconds(4000);
                ComprobacionSoloLectura comprobacion = await destinos.ComprobarAsync(Destino("root@colgado.ejemplo"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

                // Act
                resultado.SetException(fallo);
                string que = await observado.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Assert
                _ = comprobacion.IsSoloLectura.Should().BeTrue("precondición: sin resolver, falla cerrado");
                _ = que.Should().Be("la resolución de un nombre de solo lectura tras vencer su límite");
            }
            finally
            {
                NativeSsh.Comun.TareasAbandonadas.OnFalloObservadoPruebaEvent -= AlObservar;
            }
        }

        // Quien espera la resolución compartida deja de esperarla al vencer su plazo de espera (la resolución no llegó a pedir al
        // resolver: el hilo que la corre está retenido dentro de él, como un getaddrinfo síncrono que no vuelve): si falla
        // después, su fallo tiene quien lo observe («que dejó de esperarse»). El plazo de espera es el de producción (unos 5 s:
        // la prueba no tiene reloj falso que darle); la prueba espera a sucesos, no a un tiempo. Va con las de Tiempos: depende
        // de ese plazo de reloj real.
        [Fact]
        [Trait("Categoria", "Tiempos")]
        public async Task ResolucionQueNoVuelveAntesDelPlazoDeEspera_SiFallaDespues_SuFalloSeObserva()
        {
            // Arrange
            IOException fallo = new("el resolver falló después del plazo de espera");
            using SemaphoreSlim retenido = new(0);
            Task<ResultadoResolucion> ResolverDestino(string nombre, CancellationToken plazo)
            {
                _ = retenido.Wait(TimeSpan.FromSeconds(60), CancellationToken.None);
                return Task.FromException<ResultadoResolucion>(fallo);
            }

            static Task<DireccionesPorFamilia> ResolverEntrada(string nombre, CancellationToken plazo) =>
                Task.FromResult(new DireccionesPorFamilia([IPAddress.Parse("10.0.0.5")], []));

            TaskCompletionSource<string> observado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void AlObservar(string que, Exception ex)
            {
                if (ReferenceEquals(ex, fallo) || (ex is AggregateException agregada && agregada.Flatten().InnerExceptions.Any(i => ReferenceEquals(i, fallo))))
                    _ = observado.TrySetResult(que);
            }

            NativeSsh.Comun.TareasAbandonadas.OnFalloObservadoPruebaEvent += AlObservar;
            try
            {
                DestinosSoloLectura destinos = DestinosSoloLectura.ConResolutores("10.0.0.5", ResolverDestino, ResolverEntrada, () => []);
                ComprobacionSoloLectura comprobacion = await destinos.ComprobarAsync(Destino("root@colgado.ejemplo"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

                // Act
                _ = retenido.Release();
                string que = await observado.Task.WaitAsync(TimeSpan.FromSeconds(30));

                // Assert
                _ = comprobacion.IsSoloLectura.Should().BeTrue("precondición: sin resolver, falla cerrado");
                _ = que.Should().Be("una resolución de solo lectura que dejó de esperarse");
            }
            finally
            {
                NativeSsh.Comun.TareasAbandonadas.OnFalloObservadoPruebaEvent -= AlObservar;
            }
        }


        // Quien espera una resolución compartida y se cancela la deja (la siguen otras esperas, o nadie): si después
        // falla con una excepción que la resolución no recoge, su fallo tiene quien lo observe (TareasAbandonadas).
        // Antes solo se observaba al vencer la espera, no al cancelarse. Sin esperas por tiempo: la llamada se cancela y
        // el resolver falla cuando la prueba lo dice.
        [Fact]
        public async Task ResolucionCompartidaQueSeDejaAlCancelarse_SiFallaDespues_SuFalloSeObserva()
        {
            // Arrange
            IOException fallo = new("el resolver falló después de dejarlo");
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<ResultadoResolucion> resultado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ResultadoResolucion> ResolverDestino(string nombre, CancellationToken plazo)
            {
                _ = llamado.TrySetResult();
                return resultado.Task;
            }

            static Task<DireccionesPorFamilia> ResolverEntrada(string nombre, CancellationToken plazo) =>
                Task.FromResult(new DireccionesPorFamilia([IPAddress.Parse("10.0.0.5")], []));

            TaskCompletionSource<string> observado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void AlObservar(string que, Exception ex)
            {
                if (ReferenceEquals(ex, fallo) || (ex is AggregateException agregada && agregada.Flatten().InnerExceptions.Any(i => ReferenceEquals(i, fallo))))
                    _ = observado.TrySetResult(que);
            }

            NativeSsh.Comun.TareasAbandonadas.OnFalloObservadoPruebaEvent += AlObservar;
            try
            {
                DestinosSoloLectura destinos = DestinosSoloLectura.ConResolutores("10.0.0.5", ResolverDestino, ResolverEntrada, () => []);
                using CancellationTokenSource llamada = new();
                Task<ComprobacionSoloLectura> comprobacion = destinos.ComprobarAsync(Destino("root@colgado.ejemplo"), llamada.Token);
                await llamado.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await llamada.CancelAsync();
                Exception? cancelada = await Record.ExceptionAsync(() => comprobacion.WaitAsync(TimeSpan.FromSeconds(10)));

                // Act
                resultado.SetException(fallo);
                string que = await observado.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Assert
                _ = cancelada.Should().BeAssignableTo<OperationCanceledException>("precondición: la espera se dejó al cancelarse");
                _ = que.Should().NotBeNullOrEmpty();
            }
            finally
            {
                NativeSsh.Comun.TareasAbandonadas.OnFalloObservadoPruebaEvent -= AlObservar;
            }
        }
    }
}

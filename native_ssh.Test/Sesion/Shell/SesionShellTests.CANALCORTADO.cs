using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using Renci.SshNet.Common;

namespace NativeSsh.Test.Sesion.Shell
{
    // El cierre de la sesión corta un canal exec en cada una de sus etapas. Solo con la apertura ya pedida la orden pudo llegar
    // al servidor, y solo entonces el error lleva dentro CanalCortadoPorElCierreException: quien borra un temporal por ese canal
    // dice que no se pudo comprobar si se borró. Esperando cupo o la conexión, seguro que no se envió nada: el error lleva la
    // causa tal cual, y el temporal se da por intacto («Sigue en ese servidor»). Un fallo con forma de fallo real de la conexión
    // (NativeSshException con su causa dentro) solo sigue con su diagnóstico en la etapa de la conexión; con la apertura ya
    // pedida, con la sesión cerrándose, es del cierre.
    public partial class SesionShellTests
    {
        private const string ColgarCanal = "colgar-canal";
        private const string FalloReal = "fallo-real";

        [Fact]
        public async Task CanalExec_CerradaEsperandoCupo_SinCanalCortado()
        {
            // Arrange: los cuatro canales aparte ocupados con órdenes que no terminan.
            FabricaFalsa fabrica = new(c => c.EndsWith("\n" + ColgarCanal, StringComparison.Ordinal) ? new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);
            Task[] ocupados = [.. Enumerable.Range(0, SesionShell.MaxCanalesExecSimultaneos).Select(_ => (Task)sesion.EjecutarExecAsync(ColgarCanal, TimeSpan.FromSeconds(60), CancellationToken.None))];
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima?.ExecActivos == SesionShell.MaxCanalesExecSimultaneos, EsperasPrueba.LimiteShell);
            int pedidos = fabrica.Ultima!.ComandosExec.Count;
            Task<ResultadoCanalExec> esperando = sesion.EjecutarExecAsync("echo esperando", TimeSpan.FromSeconds(60), CancellationToken.None);

            // Act
            await sesion.CerrarAsync();
            Exception? error = await Record.ExceptionAsync(() => esperando.WaitAsync(Limite));
            foreach (Task ocupado in ocupados)
                _ = await Record.ExceptionAsync(() => ocupado.WaitAsync(Limite));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(sesion.MensajeCerradaDuranteLaOperacion, "precondición: el cierre lo cortó esperando cupo, no antes de pedirlo");
            _ = error?.InnerException.Should().NotBeNull().And.NotBeOfType<CanalCortadoPorElCierreException>("esperando cupo no se envió nada");
            _ = fabrica.Ultima.ComandosExec.Count.Should().Be(pedidos, "no se pidió ningún canal más");
        }

        // El sitio puede llegar a la vez que la cancelación: al cerrarse la sesión, los que lo ocupan lo sueltan justo entonces, y
        // SemaphoreSlim da por buena la espera. El gancho cancela con el sitio recién cogido. El cierre se queda retenido en su
        // cancelación, con la conexión viva todavía: lo que se pidiera llegaría al servidor. Su registro es anterior al de la
        // orden, y los de un token corren del último al primero: cuando empieza, la orden ya está cancelada.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CanalExec_CogeElSitioYaCancelada_NoSePideNingunCanal(bool isPorElCierre)
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await sesion.EjecutarExecAsync("echo antes", TimeSpan.FromSeconds(60), CancellationToken.None).WaitAsync(Limite);
            int pedidos = fabrica.Ultima!.ComandosExec.Count;
            using CancellationTokenSource cancelacion = new();
            using ManualResetEventSlim retenido = new();
            using ManualResetEventSlim soltar = new();
            using CancellationTokenRegistration retener = sesion.TokenCierre.Register(() =>
            {
                retenido.Set();
                _ = soltar.Wait(Limite);
            });
            Task? cierre = null;
            sesion.AlTomarCupoExecPrueba = () =>
            {
                sesion.AlTomarCupoExecPrueba = null;
                if (isPorElCierre)
                {
                    cierre = Task.Run(() => sesion.CerrarAsync().AsTask());
                    _ = retenido.Wait(Limite);
                }
                else
                    cancelacion.Cancel();
            };

            // Act
            Exception? error = await Record.ExceptionAsync(() => sesion.EjecutarExecAsync("echo no-sale", TimeSpan.FromSeconds(60), cancelacion.Token).WaitAsync(Limite));
            int pedidosDespues = fabrica.Ultima.ComandosExec.Count;
            soltar.Set();
            if (cierre is not null)
                await cierre.WaitAsync(Limite);

            // Assert
            using AssertionScope condiciones = new();
            _ = retenido.IsSet.Should().Be(isPorElCierre, "precondición: la orden se canceló por donde dice la fila");
            _ = pedidosDespues.Should().Be(pedidos, "lo ya cancelado no se envía");
            if (isPorElCierre)
            {
                _ = error.Should().BeOfType<NativeSshException>();
                _ = error?.Message.Should().Be(sesion.MensajeCerradaDuranteLaOperacion);
                _ = error?.InnerException.Should().BeAssignableTo<OperationCanceledException>("no se envió nada: la causa tal cual");
            }
            else
                _ = error.Should().BeAssignableTo<OperationCanceledException>();
        }

        // El sitio que cogió una orden ya cancelada se devuelve: detrás caben otra vez todas las que admite el cupo.
        [Fact]
        public async Task CanalExec_CogeElSitioYaCancelada_LoDevuelve()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\n" + ColgarCanal, StringComparison.Ordinal) ? new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);
            using CancellationTokenSource cancelacion = new();
            sesion.AlTomarCupoExecPrueba = cancelacion.Cancel;
            Exception? cancelada = await Record.ExceptionAsync(() => sesion.EjecutarExecAsync("echo no-sale", TimeSpan.FromSeconds(60), cancelacion.Token).WaitAsync(Limite));
            sesion.AlTomarCupoExecPrueba = null;

            // Act
            Task[] ocupados = [.. Enumerable.Range(0, SesionShell.MaxCanalesExecSimultaneos).Select(_ => (Task)sesion.EjecutarExecAsync(ColgarCanal, TimeSpan.FromSeconds(60), CancellationToken.None))];
            Exception? sinSitio = await Record.ExceptionAsync(() => EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima?.ExecActivos == SesionShell.MaxCanalesExecSimultaneos, EsperasPrueba.LimiteShell));
            await sesion.CerrarAsync();
            foreach (Task ocupado in ocupados)
                _ = await Record.ExceptionAsync(() => ocupado.WaitAsync(Limite));

            // Assert
            _ = cancelada.Should().BeAssignableTo<OperationCanceledException>();
            _ = sinSitio.Should().BeNull("caben todas las que admite el cupo");
        }

        [Fact]
        public async Task CanalExec_CerradaEsperandoLaConexion_SinCanalCortado()
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0, 1);
            FabricaFalsa fabrica = new(Guion) { BloqueoConexion = bloqueo };
            await using SesionShell sesion = Crear(fabrica);
            Task<ResultadoCanalExec> esperando = sesion.EjecutarExecAsync("echo nunca", TimeSpan.FromSeconds(60), CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.ConexionesRetenidas == 1, EsperasPrueba.LimiteShell);

            // Act
            await sesion.CerrarAsync();
            Exception? error = await Record.ExceptionAsync(() => esperando.WaitAsync(Limite));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(sesion.MensajeCerradaDuranteLaOperacion, "precondición: el cierre lo cortó esperando la conexión");
            _ = error?.InnerException.Should().BeAssignableTo<OperationCanceledException>("sin conexión no se envió nada: la causa tal cual");
            _ = fabrica.Conexiones.Should().Be(0);
        }

        [Fact]
        public async Task CanalExec_CerradaConLaAperturaPedida_ConCanalCortado()
        {
            // Arrange: la apertura del canal pedida y sin respuesta del servidor.
            using SemaphoreSlim apertura = new(0, 1);
            FabricaFalsa fabrica = new(Guion) { BloqueoAperturaExec = apertura };
            await using SesionShell sesion = Crear(fabrica);
            Task<ResultadoCanalExec> pedida = sesion.EjecutarExecAsync("echo pedida", TimeSpan.FromSeconds(60), CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima?.Comandos.Any(c => c.EndsWith("\necho pedida", StringComparison.Ordinal)) == true, EsperasPrueba.LimiteShell);

            // Act
            ValueTask cierre = sesion.CerrarAsync();
            await EsperasPrueba.EsperarHastaAsync(() => sesion.TokenCierre.IsCancellationRequested, EsperasPrueba.LimiteShell);
            _ = apertura.Release();
            await cierre;
            Exception? error = await Record.ExceptionAsync(() => pedida.WaitAsync(Limite));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(sesion.MensajeCerradaDuranteLaOperacion);
            _ = error?.InnerException.Should().BeOfType<CanalCortadoPorElCierreException>("con la apertura pedida, la orden pudo llegar al servidor");
        }

        // Con la apertura ya pedida, el canal falla con forma de fallo real de la conexión (NativeSshException con su causa
        // dentro, como el del adaptador con la conexión cortada) cuando la sesión ya se cierra: es del cierre, no un fallo real
        // de la conexión con su diagnóstico.
        [Fact]
        public async Task CanalExec_FalloConSuCausaConLaAperturaPedidaYLaSesionCerrandose_ConCanalCortado()
        {
            // Arrange: el canal falla al instante (la tarea ya terminada al pedirla), con la sesión ya cerrándose.
            SesionShell? cerrando = null;
            Task? cierre = null;
            NativeSshException falloReal = new("Se perdió la conexión SSH (prueba).", new SshConnectionException("An established connection was aborted by the server."));
            FabricaFalsa fabrica = new(c =>
            {
                if (!c.EndsWith("\n" + FalloReal, StringComparison.Ordinal))
                    return Guion(c);
                cierre = Task.Run(() => cerrando!.CerrarAsync().AsTask());
                EsperasPrueba.EsperarHastaAsync(() => cerrando!.IsCerrada && cerrando.TokenCierre.IsCancellationRequested, EsperasPrueba.LimiteShell).GetAwaiter().GetResult();
                throw falloReal;
            });
            await using SesionShell sesion = Crear(fabrica);
            cerrando = sesion;

            // Act
            Exception? error = await Record.ExceptionAsync(() => sesion.EjecutarExecAsync(FalloReal, TimeSpan.FromSeconds(60), CancellationToken.None).WaitAsync(Limite));
            await cierre!.WaitAsync(Limite);

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(sesion.MensajeCerradaDuranteLaOperacion);
            _ = error?.InnerException.Should().BeOfType<CanalCortadoPorElCierreException>().Which.InnerException.Should().BeSameAs(falloReal, "precondición: lo que llegó es el fallo del canal, no la cancelación del cierre");
        }
    }
}

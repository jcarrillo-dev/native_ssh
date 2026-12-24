using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion
{
    // El cierre de native_ssh empieza al pararse el host (ApplicationStopping), sin esperar a que se liberen los servicios, y las
    // tres llamadas que no atendían la cancelación ya la atienden: ssh_disconnect deja de esperar (su cierre sigue, sin
    // esperarlo), ssh_reset_shell deja de esperar sin saltarse ningún paso, y la espera de una herramienta por el shell tras
    // cancelarla (EsperarFinalizacionAsync) termina al empezar el cierre de native_ssh. Con una conexión falsa, el reloj del gestor
    // (RelojManual: los topes no vencen solos, así que lo que termina lo hace por la cancelación) y llamadas que la prueba retiene.
    public sealed class CierreAlPararseTests
    {
        private const string Secreto = "ParadaSecreto-6Wd3";

        private static RespuestaFalsa Guion(string comando) =>
            comando == "colgado" ? new(string.Empty, 0, ComportamientoFalsoEnum.Colgado) : new($"eco:{comando}\n", 0);

        // El registro, con el reloj del gestor: poda las peticiones por su final, que va en el reloj de cada una (el del gestor).
        private static GestorSesiones Gestor(OpcionesNativeSsh opciones, FabricaFalsa fabrica, RelojManual reloj) =>
            new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, reloj), opciones, reloj, NullLoggerFactory.Instance);

        // Una sesión conectada (un comando por ella) con un secreto de ssh_input, y su conexión falsa.
        private static async Task<(SesionShell Sesion, ConexionFalsa Conexion)> AbrirAsync(GestorSesiones gestor, HerramientasSsh h, FabricaFalsa fabrica, string destino)
        {
            ResultadoComando comando = await h.EjecutarAsync(destino, "a", esperarSegundos: 10).ComoComando();
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado, comando.Salida);
            DestinoSsh resuelto = gestor.ParsearDestino(destino);
            SesionShell sesion = gestor.ListarSesiones().Single(s => s.Destino.ClaveSesion == resuelto.ClaveSesion);
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto)).Should().NotBeNull();
            return (sesion, fabrica.Ultima!);
        }

        // Una llamada por la frontera que anota la sesión del destino y no responde hasta 'soltar'.
        private static Task<CallToolResult> LlamadaRetenidaAsync(GestorSesiones gestor, string destino, Task soltar) =>
            FiltroPrueba.PorElFiltro(async () =>
            {
                _ = gestor.Seleccionar(gestor.ParsearDestino(destino));
                await soltar.ConfigureAwait(false);
                return new CallToolResult { Content = [new TextContentBlock { Text = $"respuesta de {destino}" }] };
            });

        private static async Task<bool> CumpleAsync(Func<bool> condicion)
        {
            try
            {
                await EsperasPrueba.EsperarHastaAsync(condicion, EsperasPrueba.LimiteShell);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        // La vida del host de la prueba: StopApplication cancela ApplicationStopping, como la parada de verdad.
        private sealed class VidaDePrueba : Microsoft.Extensions.Hosting.IHostApplicationLifetime, IDisposable
        {
            private readonly CancellationTokenSource _parandose = new();

            public CancellationToken ApplicationStarted => CancellationToken.None;

            public CancellationToken ApplicationStopping => _parandose.Token;

            public CancellationToken ApplicationStopped => CancellationToken.None;

            public void StopApplication() => _parandose.Cancel();

            public void Dispose() => _parandose.Dispose();
        }

        // Al pararse el host, las sesiones se cierran (su conexión se libera), se sellan y ponen sus secretos a cero, sin que
        // nadie libere los servicios: por stdio el host solo los libera cuando el SDK termina cada manejador, y por HTTP no los
        // liberaba nunca.
        [Fact]
        public async Task AlPararseElHost_LasSesionesSeCierranSinQueSeLiberenLosServicios()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion);
            GestorSesiones gestor = Gestor(opciones, fabrica, new RelojManual());
            HerramientasSsh h = new(gestor, opciones);
            (SesionShell sesion, ConexionFalsa conexion) = await AbrirAsync(gestor, h, fabrica, "ana@uno");
            using VidaDePrueba vida = new();
            ServiceCollection servicios = new();
            _ = servicios.AddSingleton(gestor);
            _ = servicios.AddSingleton<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(vida);
            await using ServiceProvider proveedor = servicios.BuildServiceProvider();
            Arranque.CerrarSesionesAlPararse(proveedor);
            try
            {
                // Act
                vida.StopApplication();
                bool isCerrada = await CumpleAsync(() => conexion.IsDispuesta && sesion.Secretos.IsLiberado);

                // Assert
                using AssertionScope condiciones = new();
                _ = isCerrada.Should().BeTrue("la parada del host lanza el cierre de las sesiones");
                _ = gestor.TokenCierreProceso.IsCancellationRequested.Should().BeTrue();
                _ = gestor.ListarSesiones().Should().BeEmpty();
            }
            finally
            {
                await gestor.DisposeAsync();
            }
        }

        // ssh_disconnect atiende la cancelación de su llamada: deja de esperar (OperationCanceledException) mientras el cierre de
        // la sesión sigue esperando a una llamada que no responde, con su tope (62 s en el reloj del gestor, que no avanza). Ese
        // cierre termina después, sin esperarlo, y sella y libera la sesión una vez. Antes no recibía el token: esperaba su tope
        // entero aunque la llamada se cancelara (también al cerrarse native_ssh, que lo esperaba antes de cerrar las demás).
        [Fact]
        public async Task SshDisconnectCancelado_DejaDeEsperar_YElCierreSigueSinEsperarlo()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(60) };
            FabricaFalsa fabrica = new(Guion);
            await using GestorSesiones gestor = Gestor(opciones, fabrica, new RelojManual());
            HerramientasSsh h = new(gestor, opciones);
            (SesionShell sesion, ConexionFalsa conexion) = await AbrirAsync(gestor, h, fabrica, "ana@uno");
            bool isEsperando = false;
            sesion.Secretos.ConsultaPrueba = consulta =>
            {
                if (consulta == "esperar")
                    Volatile.Write(ref isEsperando, true);
            };
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CallToolResult> llamada = LlamadaRetenidaAsync(gestor, "ana@uno", soltar.Task);
            using CancellationTokenSource cancelacion = new();
            Task<ResultadoAccion> desconexion = h.DesconectarAsync("ana@uno", cancelacion.Token);
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => Volatile.Read(ref isEsperando), EsperasPrueba.LimiteShell);

                // Act
                cancelacion.Cancel();
                bool isATiempo = await CumpleAsync(() => desconexion.IsCompleted);
                // Acotada: sin el token, ssh_disconnect esperaría su tope (que no vence: el reloj no avanza) y la prueba se colgaría.
                Exception? error = await Record.ExceptionAsync(() => desconexion.WaitAsync(EsperasPrueba.LimiteShell));
                bool isLiberadoAlCancelar = sesion.Secretos.IsLiberado;
                _ = soltar.TrySetResult();
                bool isLiberadoDespues = await CumpleAsync(() => sesion.Secretos.IsLiberado);
                string respuesta = string.Join("\n", (await llamada.WaitAsync(EsperasPrueba.LimiteShell)).Content.OfType<TextContentBlock>().Select(b => b.Text));

                // Assert
                using AssertionScope condiciones = new();
                _ = isATiempo.Should().BeTrue("ssh_disconnect deja de esperar al cancelarse su llamada");
                _ = error.Should().BeAssignableTo<OperationCanceledException>();
                _ = isLiberadoAlCancelar.Should().BeFalse("el cierre de la sesión sigue esperando a su llamada");
                _ = conexion.IsDispuesta.Should().BeTrue("la sesión ya se había cerrado");
                _ = isLiberadoDespues.Should().BeTrue("el cierre termina sin esperarlo y sella y libera la sesión");
                _ = respuesta.Should().Be("respuesta de ana@uno", "la llamada respondió antes de que se liberaran los secretos");
                _ = gestor.ListarSesiones().Should().BeEmpty();
            }
            finally
            {
                _ = soltar.TrySetResult();
            }
        }

        // ssh_reset_shell con su llamada ya cancelada no se salta ningún paso: cierra el shell, el comando en curso termina
        // Cancelado con su aviso, responde lo mismo y el comando siguiente abre un shell nuevo. Lo que deja es esperar.
        [Fact]
        public async Task SshResetShellCancelado_NoSeSaltaNingunPaso()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion);
            await using GestorSesiones gestor = Gestor(opciones, fabrica, new RelojManual());
            HerramientasSsh h = new(gestor, opciones);
            _ = await AbrirAsync(gestor, h, fabrica, "ana@uno");
            ResultadoComando colgado = await h.EjecutarAsync("ana@uno", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(gestor, colgado.Id);
            using CancellationTokenSource cancelada = new();
            cancelada.Cancel();

            // Act
            ResultadoAccion reset = h.ReiniciarShell("ana@uno", cancellationToken: cancelada.Token);
            ResultadoComando despues = await h.EjecutarAsync("ana@uno", "b", esperarSegundos: 10).ComoComando();
            Peticion peticion = gestor.BuscarPeticion(colgado.Id);

            // Assert
            using AssertionScope condiciones = new();
            _ = reset.IsHecho.Should().BeTrue(reset.Mensaje);
            _ = reset.Mensaje.Should().Contain("El próximo comando usará un shell nuevo.");
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = peticion.Aviso.Should().Be(SesionShell.AvisoCerradoPorReset);
            _ = despues.Estado.Should().Be(EstadoPeticionEnum.Completado, despues.Salida);
        }

        // La espera de una herramienta por el shell tras cancelarla (EsperarFinalizacionAsync: la de ssh_set_cwd, las escrituras
        // y los pasos por el shell de las demás) termina al empezar el cierre de native_ssh, aunque su petición siga sin terminar:
        // aquí, con el shell atascado en una escritura que el servidor no acepta, el Ctrl+C no llega, y su tope (la espera tras
        // Ctrl+C, 60 s, más 2 s) se notaría. Antes esperaba sin token y retenía la parada del host.
        [Fact]
        public async Task LaEsperaTrasCancelarUnaHerramientaPorElShell_TerminaAlEmpezarElCierreDeNativeSsh()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(60) };
            FabricaFalsa fabrica = new(Guion);
            GestorSesiones gestor = Gestor(opciones, fabrica, new RelojManual());
            HerramientasSsh h = new(gestor, opciones);
            _ = await AbrirAsync(gestor, h, fabrica, "ana@uno");
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            canal.RetenerEscrituras(retencion);
            using CancellationTokenSource cancelacion = new();
            Task<ResultadoDirectorioTrabajo> fijar = h.FijarDirectorioAsync("ana@uno", "/tmp", cancelacion.Token);
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => canal.EscriturasRetenidas > 0, EsperasPrueba.LimiteShell);
                cancelacion.Cancel();

                // Act
                _ = gestor.IniciarCierre();
                bool isATiempo = await CumpleAsync(() => fijar.IsCompleted);

                // Assert
                _ = isATiempo.Should().BeTrue("al empezar el cierre de native_ssh ya nadie leerá su error: deja de esperar");
            }
            finally
            {
                retencion.Set();
                _ = await Record.ExceptionAsync(() => fijar.WaitAsync(EsperasPrueba.LimiteShell));
                _ = await Record.ExceptionAsync(() => gestor.DisposeAsync().AsTask().WaitAsync(EsperasPrueba.LimiteShell));
            }
        }

        // Desde que empieza el cierre de native_ssh no se crea ninguna sesión: una llamada que llega tarde (por HTTP, mientras
        // Kestrel termina lo que tiene en curso) falla sin conectar ni dejar una sesión que el cierre ya no vería.
        [Fact]
        public async Task TrasEmpezarElCierre_UnaLlamadaNuevaFallaSinCrearSesion()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion);
            GestorSesiones gestor = Gestor(opciones, fabrica, new RelojManual());
            HerramientasSsh h = new(gestor, opciones);
            await gestor.IniciarCierre().WaitAsync(EsperasPrueba.LimiteShell);

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.EjecutarAsync("ana@uno", "a", esperarSegundos: 1));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<ObjectDisposedException>();
            _ = gestor.ListarSesiones().Should().BeEmpty();
            _ = fabrica.Ultima.Should().BeNull("no se conectó nada");
        }

        // ssh_reset_shell con su llamada ya cancelada no espera la confirmación del cierre del canal (aquí no llega: el canal
        // retiene su cierre), que sin el token espera hasta 1 s (EsperaCierreCanalShell). Por el binario no se ve: al cerrarse
        // native_ssh, el cierre de la sesión ya corta esas esperas. Cota de reloj real: Tiempos.
        [Fact]
        [Trait("Categoria", "Tiempos")]
        public async Task SshResetShellCancelado_NoEsperaLaConfirmacionDelCierreDelCanal()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion);
            await using GestorSesiones gestor = Gestor(opciones, fabrica, new RelojManual());
            HerramientasSsh h = new(gestor, opciones);
            _ = await AbrirAsync(gestor, h, fabrica, "ana@uno");
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim confirmacion = new(false);
            canal.RetenerCierre(confirmacion);
            using CancellationTokenSource cancelada = new();
            cancelada.Cancel();
            try
            {
                // Act
                System.Diagnostics.Stopwatch reloj = System.Diagnostics.Stopwatch.StartNew();
                ResultadoAccion reset = await Task.Run(() => h.ReiniciarShell("ana@uno", cancellationToken: cancelada.Token)).WaitAsync(EsperasPrueba.LimiteShell);
                TimeSpan tardo = reloj.Elapsed;

                // Assert
                using AssertionScope condiciones = new();
                _ = reset.IsHecho.Should().BeTrue(reset.Mensaje);
                _ = tardo.Should().BeLessThan(TimeSpan.FromMilliseconds(500), "con la llamada cancelada no espera la confirmación del cierre del canal (1 s)");
            }
            finally
            {
                confirmacion.Set();
            }
        }

        // ssh_reset_shell con su llamada ya cancelada no espera al candado de escritura del canal, que retiene una escritura que
        // el servidor no acepta (sin el token, hasta 2 s, EsperaMaxCandadoEntrada). Cota de reloj real: Tiempos.
        [Fact]
        [Trait("Categoria", "Tiempos")]
        public async Task SshResetShellCancelado_NoEsperaElCandadoDeEscritura()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion);
            await using GestorSesiones gestor = Gestor(opciones, fabrica, new RelojManual());
            HerramientasSsh h = new(gestor, opciones);
            _ = await AbrirAsync(gestor, h, fabrica, "ana@uno");
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            canal.RetenerEscrituras(retencion);
            _ = await h.EjecutarAsync("ana@uno", "b", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => canal.EscriturasRetenidas > 0, EsperasPrueba.LimiteShell);
            using CancellationTokenSource cancelada = new();
            cancelada.Cancel();
            try
            {
                // Act
                System.Diagnostics.Stopwatch reloj = System.Diagnostics.Stopwatch.StartNew();
                ResultadoAccion reset = await Task.Run(() => h.ReiniciarShell("ana@uno", cancellationToken: cancelada.Token)).WaitAsync(EsperasPrueba.LimiteShell);
                TimeSpan tardo = reloj.Elapsed;

                // Assert
                using AssertionScope condiciones = new();
                _ = reset.IsHecho.Should().BeTrue(reset.Mensaje);
                _ = tardo.Should().BeLessThan(TimeSpan.FromMilliseconds(500), "con la llamada cancelada no espera al candado de escritura (2 s)");
            }
            finally
            {
                retencion.Set();
            }
        }

        // Un ssh_reset_shell que se aplica mientras native_ssh empieza a cerrarse (el cierre de native_ssh empieza justo cuando el
        // reset espera al candado de escritura, con el gancho de la prueba) dice lo que hizo: el shell se cerró y la sesión se
        // cierra con native_ssh. Sin esa comprobación, como la sesión ya no está en el gestor, lo repetía sin sesión y respondía
        // «No había sesión con ese destino».
        [Fact]
        public async Task ResetQueSeAplicaMientrasEmpiezaElCierre_DiceLoQueHizo()
        {
            // Arrange
            GestorSesiones? gestor = null;
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", ResetEsperandoEscrituraPrueba = () => _ = gestor!.IniciarCierre() };
            FabricaFalsa fabrica = new(Guion);
            gestor = Gestor(opciones, fabrica, new RelojManual());
            HerramientasSsh h = new(gestor, opciones);
            _ = await AbrirAsync(gestor, h, fabrica, "ana@uno");
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            canal.RetenerEscrituras(retencion);
            _ = await h.EjecutarAsync("ana@uno", "b", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => canal.EscriturasRetenidas > 0, EsperasPrueba.LimiteShell);
            try
            {
                // Act
                ResultadoAccion reset = await Task.Run(() => h.ReiniciarShell("ana@uno")).WaitAsync(EsperasPrueba.LimiteShell);

                // Assert
                using AssertionScope condiciones = new();
                _ = gestor.TokenCierreProceso.IsCancellationRequested.Should().BeTrue("el cierre de native_ssh empezó durante el reset");
                _ = reset.IsHecho.Should().BeTrue(reset.Mensaje);
                _ = reset.Mensaje.Should().NotContain("No había sesión");
            }
            finally
            {
                retencion.Set();
                _ = await Record.ExceptionAsync(() => gestor.DisposeAsync().AsTask().WaitAsync(EsperasPrueba.LimiteShell));
            }
        }
    }
}

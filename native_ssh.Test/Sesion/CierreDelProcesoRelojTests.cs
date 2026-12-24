using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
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
    // El cierre de native_ssh (el del gestor de sesiones) con el reloj del gestor, un RelojManual: el tope único de todas las
    // sesiones vence cuando la prueba lo dice, con su valor (2,5 s: con el segundo del transporte y el medio de margen, todo
    // antes del SIGKILL de los 4 s), sin ventanas de reloj real. Con una conexión falsa y llamadas sintéticas que la prueba
    // retiene (la que anota una sesión con un secreto retiene su cierre hasta que responde o vence el tope).
    public sealed class CierreDelProcesoRelojTests
    {
        private const string Secreto = "RelojSecreto-4Qz8";

        private static readonly TimeSpan Tope = TimeSpan.FromSeconds(2.5);

        private static RespuestaFalsa Guion(string comando) => new($"eco:{comando}\n", 0);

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

        // Una llamada por la frontera que anota la sesión del destino y no responde hasta 'soltar': su texto.
        private static async Task<string> LlamadaRetenidaAsync(GestorSesiones gestor, string destino, Task soltar) =>
            string.Join("\n", (await FiltroPrueba.PorElFiltro(async () =>
            {
                _ = gestor.Seleccionar(gestor.ParsearDestino(destino));
                await soltar.ConfigureAwait(false);
                return new CallToolResult { Content = [new TextContentBlock { Text = $"respuesta de {destino}" }] };
            })).Content.OfType<TextContentBlock>().Select(b => b.Text));

        // Si la condición se cumple antes del límite de las pruebas del shell (sin lanzar si no: la prueba lo dice con su motivo).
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

        // El tope del cierre de native_ssh corre en el reloj del gestor y vale 2,5 s: con una llamada que no responde, la sesión
        // sigue sin sellar 1 tick antes y se sella y libera al llegar a él; lo que la llamada responde después falla cerrado.
        // Antes el tope corría en el reloj del sistema: ninguna prueba podía fijar su valor sin una ventana real (con 3,4 s, el
        // cierre ya no cabía antes del SIGKILL y nada lo veía en el carril ligero).
        [Fact]
        public async Task CierreDelProceso_SuTopeCorreEnElRelojDelGestorYValeDosSegundosYMedio()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion);
            RelojManual reloj = new();
            GestorSesiones gestor = Gestor(opciones, fabrica, reloj);
            HerramientasSsh h = new(gestor, opciones);
            (SesionShell sesion, _) = await AbrirAsync(gestor, h, fabrica, "ana@uno");
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string> llamada = LlamadaRetenidaAsync(gestor, "ana@uno", soltar.Task);
            try
            {
                // Act
                Task cierre = gestor.DisposeAsync().AsTask();
                bool isTopeProgramado = await CumpleAsync(() => reloj.Plazos.Contains(Tope));
                reloj.Avanzar(Tope - TimeSpan.FromTicks(1));
                bool isLiberadoAntes = sesion.Secretos.IsLiberado || cierre.IsCompleted;
                reloj.Avanzar(TimeSpan.FromTicks(1));
                bool isCerradoEnElTope = await CumpleAsync(() => cierre.IsCompleted && sesion.Secretos.IsLiberado);
                _ = soltar.TrySetResult();
                string respuesta = await llamada.WaitAsync(EsperasPrueba.LimiteShell);

                // Assert
                using AssertionScope condiciones = new();
                _ = isTopeProgramado.Should().BeTrue($"el tope del cierre (2,5 s) corre en el reloj del gestor; plazos programados: {string.Join(", ", reloj.Plazos)}");
                _ = isLiberadoAntes.Should().BeFalse("un tick antes del tope, la sesión espera aún a su llamada");
                _ = isCerradoEnElTope.Should().BeTrue("al llegar al tope, la sesión se sella y libera sus secretos y el cierre termina");
                _ = respuesta.Should().StartWith(TapadoSecretos.Marca, "lo que responde después del tope falla cerrado");
            }
            finally
            {
                _ = soltar.TrySetResult();
            }
        }

        // El caso mixto: una sesión atascada hasta el tope (su llamada no responde) y las demás, cuyo cierre responde, que se
        // cierran (su conexión se libera), se sellan y ponen sus secretos a cero sin esperar a la atascada ni al tope; la atascada,
        // al llegar a él. Con un cierre de una sesión detrás de otra y el tope compartido, la atascada (la primera, o la segunda)
        // consumía el tope y las de detrás lo encontraban vencido: no se cerraban, y su guardarSalida se quedaba en el servidor.
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task CierreDelProceso_UnaSesionAtascadaHastaElTope_NoRetieneElCierreDeLasDemas(int atascada)
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion);
            RelojManual reloj = new();
            GestorSesiones gestor = Gestor(opciones, fabrica, reloj);
            HerramientasSsh h = new(gestor, opciones);
            string[] destinos = ["ana@uno", "ana@dos", "ana@tres"];
            List<(SesionShell Sesion, ConexionFalsa Conexion)> abiertas = [];
            foreach (string destino in destinos)
                abiertas.Add(await AbrirAsync(gestor, h, fabrica, destino));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string> llamada = LlamadaRetenidaAsync(gestor, destinos[atascada], soltar.Task);
            (SesionShell Sesion, ConexionFalsa Conexion)[] demas = [.. abiertas.Where((_, i) => i != atascada)];
            try
            {
                // Act
                Task cierre = gestor.DisposeAsync().AsTask();
                bool isDemasCerradas = await CumpleAsync(() => Array.TrueForAll(demas, d => d.Conexion.IsDispuesta && d.Sesion.Secretos.IsLiberado));
                bool isAtascadaSinLiberar = !abiertas[atascada].Sesion.Secretos.IsLiberado && !cierre.IsCompleted;
                _ = await CumpleAsync(() => reloj.Plazos.Contains(Tope));
                reloj.Avanzar(Tope);
                bool isTerminado = await CumpleAsync(() => cierre.IsCompleted);
                // La conexión de la atascada puede liberarse después: al llegar al tope, lo que quede de su cierre sigue sin que nadie lo espere.
                bool isTodasLiberadas = await CumpleAsync(() => abiertas.TrueForAll(a => a.Conexion.IsDispuesta));

                // Assert
                using AssertionScope condiciones = new();
                _ = isDemasCerradas.Should().BeTrue("las sesiones cuyo cierre responde se cierran, sellan y liberan sin esperar a la atascada ni al tope");
                _ = isAtascadaSinLiberar.Should().BeTrue("la atascada espera a su llamada hasta el tope");
                _ = isTerminado.Should().BeTrue("al llegar al tope termina el cierre");
                _ = abiertas[atascada].Sesion.Secretos.IsLiberado.Should().BeTrue("agotado el tope, la atascada se sella y libera igual");
                _ = isTodasLiberadas.Should().BeTrue("todas las conexiones se liberan");
            }
            finally
            {
                _ = soltar.TrySetResult();
                _ = await Record.ExceptionAsync(() => llamada.WaitAsync(EsperasPrueba.LimiteShell));
            }
        }

        // La sesión que un ssh_disconnect en curso ya sacó del gestor (su cierre espera a una llamada que no responde, con el tope
        // largo de ssh_disconnect) también entra en el cierre de native_ssh: al llegar a su tope único se sella y libera sus
        // secretos, sin esperar al de ssh_disconnect. Antes el cierre de native_ssh solo veía las sesiones del gestor, y esa se
        // quedaba esperando su tope entero (aquí 62 s) mientras el proceso salía. Cuando el cierre de ssh_disconnect termina
        // después, no vuelve a sellar: con los secretos ya a cero, sellar otra vez taparía entero lo ya tapado (la descripción
        // de sus peticiones saldría como la marca).
        [Fact]
        public async Task CierreDelProceso_IncluyeLaSesionQueUnSshDisconnectEnCursoYaSacoDelGestor()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(60) };
            FabricaFalsa fabrica = new(Guion);
            RelojManual reloj = new();
            GestorSesiones gestor = Gestor(opciones, fabrica, reloj);
            HerramientasSsh h = new(gestor, opciones);
            (SesionShell sesion, _) = await AbrirAsync(gestor, h, fabrica, "ana@uno");
            Peticion inicial = gestor.ListarPeticiones().Single();
            bool isEsperando = false;
            sesion.Secretos.ConsultaPrueba = consulta =>
            {
                if (consulta == "esperar")
                    Volatile.Write(ref isEsperando, true);
            };
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string> llamada = LlamadaRetenidaAsync(gestor, "ana@uno", soltar.Task);
            Task<DestinoSsh[]> desconexion = gestor.DesconectarAsync("ana@uno");
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => Volatile.Read(ref isEsperando) && gestor.ListarSesiones().Length == 0, EsperasPrueba.LimiteShell);

                // Act
                Task cierre = gestor.DisposeAsync().AsTask();
                _ = await CumpleAsync(() => reloj.Plazos.Contains(Tope));
                reloj.Avanzar(Tope);
                bool isTerminado = await CumpleAsync(() => cierre.IsCompleted);
                bool isLiberado = sesion.Secretos.IsLiberado;
                bool isDesconexionEnCurso = !desconexion.IsCompleted;
                _ = soltar.TrySetResult();
                _ = await Record.ExceptionAsync(() => desconexion.WaitAsync(EsperasPrueba.LimiteShell));

                // Assert
                using AssertionScope condiciones = new();
                _ = isTerminado.Should().BeTrue();
                _ = isLiberado.Should().BeTrue("el cierre de native_ssh sella y libera también la sesión que ssh_disconnect está cerrando");
                _ = isDesconexionEnCurso.Should().BeTrue("ssh_disconnect sigue con su propio tope, más largo");
                _ = desconexion.IsCompletedSuccessfully.Should().BeTrue("ssh_disconnect termina cuando su llamada responde");
                _ = inicial.Descripcion.Should().Be("a", "la sesión se selló una sola vez: lo ya tapado no se vuelve a tapar entero");
            }
            finally
            {
                _ = soltar.TrySetResult();
                _ = await Record.ExceptionAsync(() => llamada.WaitAsync(EsperasPrueba.LimiteShell));
                _ = await Record.ExceptionAsync(() => desconexion.WaitAsync(EsperasPrueba.LimiteShell));
            }
        }
    }
}

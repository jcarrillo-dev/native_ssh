using System.Diagnostics.CodeAnalysis;
using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion
{
    // Ningún cierre de una sesión retrasa el arranque del cierre de las demás, ni en el cierre de native_ssh ni en un
    // ssh_disconnect que cierra varias: cada cierre empieza en su propia tarea (SesionShell.CerrarAsync). Antes se lanzaban en
    // un bucle en el mismo hilo, y la parte síncrona del cierre de cada sesión (su cancelación y, si su bucle ya había terminado,
    // la espera síncrona de hasta 1 s a que el servidor confirmara el cierre del canal del shell) corría antes de lanzar el de la
    // siguiente: con k servidores que no confirman, una sesión sana empezaba a cerrarse a 1+k s y, al cerrarse native_ssh con
    // k >= 3, su guardarSalida se quedaba en el servidor (medido con el binario: CierreConServidorCongeladoBinarioTests). Aquí la
    // parte síncrona del cierre de las de delante se retiene con un gancho (lo que se ejecuta al cancelarse su token de cierre,
    // dentro de esa parte) hasta que la prueba la suelta, sin reloj: la sana se cierra entera mientras tanto.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class CierreSinEsperarALasDemasTests : IAsyncLifetime
    {
        // Las sesiones de delante cuyo cierre se retiene, y la sana, la última en abrirse (el gestor las recorre en ese orden).
        private static readonly string[] Retenidas = ["k1", "k2", "k3"];
        private const string Sana = "k4";

        private readonly OpcionesNativeSsh _opciones = new() { UsuarioPorDefecto = "ana", MaxConexionesPorVentana = 16 };
        private readonly FabricaFalsa _fabrica = new(comando => new RespuestaFalsa($"eco:{comando}\n", 0));
        private readonly ManualResetEventSlim _soltar = new(false);
        private readonly List<CancellationTokenRegistration> _ganchos = [];
        private GestorSesiones _gestor = null!;

        // Cada alias kN lleva al mismo usuario@servidor:puerto (ana@uno:22) con su propia clave: una sesión distinta por alias,
        // y ssh_disconnect de ana@uno las cierra todas.
        private sealed class ResolutorDeAlias : IResolutorDestino
        {
            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) =>
                destino.Servidor.StartsWith('k') ? DestinoSsh.Resuelto("ana", "uno", 22, [$"/claves/{destino.Servidor}"], destino.Servidor) : destino;

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => servidor.StartsWith('k') ? "uno" : null;
        }

        public Task InitializeAsync()
        {
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorDeAlias());
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            _soltar.Set();
            try
            {
                await _gestor.DisposeAsync();
            }
            finally
            {
                foreach (CancellationTokenRegistration gancho in _ganchos)
                    gancho.Dispose();
                _soltar.Dispose();
            }
        }

        // Las cuatro sesiones conectadas (un comando por cada una); las de delante, con su cierre retenido en su parte síncrona.
        private async Task<(SesionShell[] Delante, SesionShell Sana, ConexionFalsa ConexionSana)> AbrirAsync()
        {
            HerramientasSsh h = new(_gestor, _opciones);
            List<SesionShell> delante = [];
            foreach (string alias in Retenidas)
            {
                ResultadoComando comando = await h.EjecutarAsync(alias, "a", esperarSegundos: 10).ComoComando();
                _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado, comando.Salida);
                SesionShell sesion = _gestor.ListarSesiones().Single(s => s.Destino.Alias == alias);
                _ganchos.Add(sesion.TokenCierre.Register(_soltar.Wait));
                delante.Add(sesion);
            }

            ResultadoComando deLaSana = await h.EjecutarAsync(Sana, "a", esperarSegundos: 10).ComoComando();
            _ = deLaSana.Estado.Should().Be(EstadoPeticionEnum.Completado, deLaSana.Salida);
            return ([.. delante], _gestor.ListarSesiones().Single(s => s.Destino.Alias == Sana), _fabrica.Ultima!);
        }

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

        [Fact]
        public async Task CierreDelProceso_ConElCierreDeLasDeDelanteRetenido_LaSanaSeCierraYLasDemasEmpiezan()
        {
            // Arrange
            (SesionShell[] delante, SesionShell sana, ConexionFalsa conexionSana) = await AbrirAsync();

            // Act
            Task cierre = _gestor.IniciarCierre();
            // Las dos cosas a la vez, por condición: el cierre de cada una puede empezar después de que termine el de la sana (cada
            // uno en su tarea); lo que no puede es esperar a que termine el de delante, retenido hasta que la prueba lo suelte.
            bool isSanaCerrada = await CumpleAsync(() => conexionSana.IsDispuesta && sana.Secretos.IsLiberado && Array.TrueForAll(delante, s => s.TokenCierre.IsCancellationRequested));
            bool isTodasEmpezadas = Array.TrueForAll(delante, s => s.TokenCierre.IsCancellationRequested);
            _soltar.Set();
            bool isTerminado = await CumpleAsync(() => cierre.IsCompleted);

            // Assert
            using AssertionScope condiciones = new();
            _ = isSanaCerrada.Should().BeTrue("el cierre de la sana no espera a la parte síncrona del de las de delante");
            _ = isTodasEmpezadas.Should().BeTrue("el cierre de cada una empezó sin esperar al de las demás");
            _ = isTerminado.Should().BeTrue("suelto el gancho, el cierre termina");
        }

        [Fact]
        public async Task Desconexion_DeVariasSesiones_ConElCierreDeLasDeDelanteRetenido_LaSanaSeCierraYLasDemasEmpiezan()
        {
            // Arrange
            (SesionShell[] delante, SesionShell sana, ConexionFalsa conexionSana) = await AbrirAsync();

            // Act: en otra tarea, porque sin el arreglo el gancho retiene al que llama a ssh_disconnect.
            Task<SesionCerrada[]> desconexion = Task.Run(() => _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino("ana@uno")));
            // Las dos cosas a la vez, por condición: el cierre de cada una puede empezar después de que termine el de la sana (cada
            // uno en su tarea); lo que no puede es esperar a que termine el de delante, retenido hasta que la prueba lo suelte.
            bool isSanaCerrada = await CumpleAsync(() => conexionSana.IsDispuesta && sana.Secretos.IsLiberado && Array.TrueForAll(delante, s => s.TokenCierre.IsCancellationRequested));
            bool isTodasEmpezadas = Array.TrueForAll(delante, s => s.TokenCierre.IsCancellationRequested);
            _soltar.Set();
            SesionCerrada[] cerradas = await desconexion.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = isSanaCerrada.Should().BeTrue("el cierre de la sana no espera a la parte síncrona del de las de delante");
            _ = isTodasEmpezadas.Should().BeTrue("el cierre de cada una empezó sin esperar al de las demás");
            _ = cerradas.Should().HaveCount(Retenidas.Length + 1, "ssh_disconnect de ana@uno cierra las cuatro");
        }
    }
}

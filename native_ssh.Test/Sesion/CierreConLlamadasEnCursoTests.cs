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
    // El cierre de una sesión (ssh_disconnect y el cierre de native_ssh) y las llamadas que siguen en curso con ella anotada
    // (ContextoTapado): con secretos de ssh_input, el cierre espera a que respondan, con su tope, antes de sellar y liberar, y
    // lo que no responde en él falla cerrado (su respuesta sale entera como la marca). Al cerrarse native_ssh, un tope único
    // para todas las sesiones, que se cierran a la vez. Sin secretos no espera (no hay nada que tapar con ellos); una llamada
    // que ya respondió no cuenta aunque algo que lanzó la anote después; una llamada que espera en otra sesión no retiene el
    // cierre de esta; y, con varias sesiones, el fallo del cierre de una no deja a las demás sin cerrar, sellar ni liberar. Con
    // una conexión falsa y llamadas sintéticas que la prueba retiene: lo que se mide es el cierre. Los topes del cierre corren en
    // el reloj del gestor, un RelojManual: solo vencen cuando la prueba avanza el reloj, sin ventanas de reloj real.
    public sealed class CierreConLlamadasEnCursoTests
    {
        private const string Secreto = "EnCursoSecreto-7Hq2";

        // Resuelve el destino con las claves que diga la prueba en cada momento: el mismo usuario@servidor:puerto con otras
        // claves es otra sesión.
        private sealed class ResolutorConClaves : IResolutorDestino
        {
            public string[] Claves { get; set; } = ["/claves/id_a"];

            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) =>
                DestinoSsh.Resuelto(destino.Usuario, destino.Servidor, destino.Puerto, Claves, alias: null);

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => null;
        }

        private static RespuestaFalsa Guion(string comando) =>
            comando == "colgado" ? new(string.Empty, 0, ComportamientoFalsoEnum.Colgado) : new($"eco:{comando}\n", 0);

        private static readonly TimeSpan TopeCierreProceso = TimeSpan.FromSeconds(2.5);

        // El registro, con el reloj del gestor: poda las peticiones por su final, que va en el reloj de cada una (el del gestor).
        private static GestorSesiones Gestor(OpcionesNativeSsh opciones, FabricaFalsa? fabrica = null, RelojManual? reloj = null)
        {
            RelojManual delGestor = reloj ?? new RelojManual();
            return new(fabrica ?? new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, delGestor), opciones, delGestor, NullLoggerFactory.Instance);
        }

        // Avanza el reloj del gestor hasta 'plazo' en cuanto la espera que lo usa ha programado su tope (por condición).
        private static async Task AvanzarCuandoEsteProgramadoAsync(RelojManual reloj, TimeSpan plazo)
        {
            await EsperasPrueba.EsperarHastaAsync(() => reloj.Plazos.Contains(plazo), EsperasPrueba.LimiteShell);
            reloj.Avanzar(plazo);
        }

        // Una sesión del destino sin conectar (la crea ssh_reset_shell sin perfil) y, si se pide, con un secreto de ssh_input.
        private static SesionShell Abrir(GestorSesiones gestor, string destino, bool isConSecreto = true)
        {
            DestinoSsh resuelto = gestor.ParsearDestino(destino);
            _ = gestor.ReiniciarShellConLimpieza(resuelto, isSinPerfil: true, isVaciarCola: false).IsSesionNueva.Should().BeTrue();
            SesionShell sesion = gestor.ListarSesiones().Single(s => s.Destino.ClaveSesion == resuelto.ClaveSesion);
            if (isConSecreto)
                _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto)).Should().NotBeNull();
            return sesion;
        }

        // Una llamada por la frontera que anota la sesión del destino y no responde hasta 'soltar': su texto (lo que respondería,
        // o la marca si su sesión ya liberó los secretos).
        private static async Task<string> LlamadaRetenidaAsync(GestorSesiones gestor, string destino, Task soltar) =>
            Texto(await FiltroPrueba.PorElFiltro(async () =>
            {
                _ = gestor.Seleccionar(gestor.ParsearDestino(destino));
                await soltar.ConfigureAwait(false);
                return Respuesta($"respuesta de {destino}");
            }));

        private static CallToolResult Respuesta(string texto) => new() { Content = [new TextContentBlock { Text = texto }] };

        private static string Texto(CallToolResult resultado) => string.Join("\n", resultado.Content.OfType<TextContentBlock>().Select(b => b.Text));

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

        // Al cerrarse native_ssh, las sesiones se cierran a la vez: las tres empiezan a esperar a su llamada (el gancho
        // 'esperar') antes de que ninguna responda, y las tres responden con los secretos de su sesión aún activos. Cerradas una
        // detrás de otra, la primera agotaba el tope antes de que la segunda empezara y su llamada salía como la marca.
        [Fact]
        public async Task CierreDelProceso_EsperaALaVezALasLlamadasDeTodasLasSesiones()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            GestorSesiones gestor = Gestor(opciones);
            string[] destinos = ["ana@uno", "ana@dos", "ana@tres"];
            int esperando = 0;
            foreach (string destino in destinos)
                Abrir(gestor, destino).Secretos.ConsultaPrueba = consulta =>
                {
                    if (consulta == "esperar")
                        _ = Interlocked.Increment(ref esperando);
                };
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string>[] llamadas = [.. destinos.Select(d => LlamadaRetenidaAsync(gestor, d, soltar.Task))];

            // Act
            Task cierre = gestor.DisposeAsync().AsTask();
            bool isTodasEsperando = await CumpleAsync(() => Volatile.Read(ref esperando) >= destinos.Length);
            _ = soltar.TrySetResult();
            await cierre.WaitAsync(EsperasPrueba.LimiteShell);
            string[] respuestas = await Task.WhenAll(llamadas).WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = isTodasEsperando.Should().BeTrue("el cierre de native_ssh espera a la vez a las llamadas de todas sus sesiones");
            _ = respuestas.Should().Equal(destinos.Select(d => $"respuesta de {d}"), "cada llamada respondió antes de que su sesión liberara los secretos");
        }

        // ssh_disconnect con usuario@servidor:puerto cierra todas sus sesiones (aquí dos, con otras claves) a la vez: las dos
        // empiezan a esperar a la llamada que las anota antes de que responda, y la llamada responde con los secretos de las dos
        // aún activos. Cerradas una detrás de otra, la primera agotaba su tope antes de que la segunda empezara y la llamada
        // salía como la marca.
        [Fact]
        public async Task Desconexion_VariasSesionesDelServidor_EsperaALaVezALasLlamadas()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(1) };
            ResolutorConClaves resolutor = new();
            RelojManual reloj = new();
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, reloj), opciones, reloj, NullLoggerFactory.Instance, resolutor);
            int esperando = 0;
            foreach (string clave in (string[])["/claves/id_a", "/claves/id_b"])
            {
                resolutor.Claves = [clave];
                Abrir(gestor, "ana@servidor").Secretos.ConsultaPrueba = consulta =>
                {
                    if (consulta == "esperar")
                        _ = Interlocked.Increment(ref esperando);
                };
            }

            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string> llamada = LlamadaRetenidaAsync(gestor, "ana@servidor", soltar.Task);
            try
            {
                // Act
                Task<DestinoSsh[]> desconexion = gestor.DesconectarAsync("ana@servidor");
                bool isLasDosEsperando = await CumpleAsync(() => Volatile.Read(ref esperando) >= 2);
                _ = soltar.TrySetResult();
                DestinoSsh[] cerradas = await desconexion.WaitAsync(EsperasPrueba.LimiteShell);
                string respuesta = await llamada.WaitAsync(EsperasPrueba.LimiteShell);

                // Assert
                using AssertionScope condiciones = new();
                _ = cerradas.Should().HaveCount(2);
                _ = isLasDosEsperando.Should().BeTrue("ssh_disconnect espera a la vez a las llamadas de las sesiones que cierra");
                _ = respuesta.Should().Be("respuesta de ana@servidor", "la llamada respondió antes de que sus sesiones liberaran los secretos");
            }
            finally
            {
                _ = soltar.TrySetResult();
            }
        }

        // Con varias sesiones (el mismo usuario@servidor:puerto con otras claves), el cierre de cada una va aparte, en
        // ssh_disconnect y al cerrarse native_ssh: si el de una falla (aquí, la espera a sus llamadas en curso lanza en la primera
        // sesión que llega a ella, sea cual sea), las demás se cierran (su conexión se libera), sellan lo que guardan sus
        // peticiones y ponen sus secretos a cero igual; la que falló también sella y los pone a cero; y el fallo sale después, sin
        // la excepción de dentro (va al log de la sesión: GestorSesiones.FalloDelCierre).
        // Cerradas una detrás de otra y cortando en la primera excepción, las de detrás se quedaban abiertas, sin sellar y con
        // sus secretos en memoria.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task VariasSesiones_ElFalloDelCierreDeUna_NoDejaALasDemasSinCerrarSellarNiLiberar(bool isDesconexion)
        {
            // Arrange
            const string Fallo = "fallo de prueba en el cierre de una sesión";
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            ResolutorConClaves resolutor = new();
            FabricaFalsa fabrica = new(Guion);
            RelojManual reloj = new();
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, reloj), opciones, reloj, NullLoggerFactory.Instance, resolutor);
            HerramientasSsh h = new(gestor, opciones);
            List<(string Clave, SesionShell Sesion, ConexionFalsa Conexion, Peticion Peticion)> abiertas = [];
            int fallos = 0;
            foreach (string clave in (string[])["/claves/id_a", "/claves/id_b", "/claves/id_c"])
            {
                resolutor.Claves = [clave];
                ResultadoComando comando = await h.EjecutarAsync("ana@servidor", "antes", esperarSegundos: 10).ComoComando();
                _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado, comando.Salida);
                DestinoSsh resuelto = gestor.ParsearDestino("ana@servidor");
                SesionShell sesion = gestor.ListarSesiones().Single(s => s.Destino.ClaveSesion == resuelto.ClaveSesion);
                _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto)).Should().NotBeNull();
                sesion.Secretos.ConsultaPrueba = consulta =>
                {
                    if (consulta == "esperar" && Interlocked.Exchange(ref fallos, 1) == 0)
                        throw new InvalidOperationException(Fallo);
                };
                abiertas.Add((clave, sesion, fabrica.Ultima!, gestor.ListarPeticiones().Single(p => p.IdTexto == comando.Id)));
            }

            // Act
            Exception? error = await Record.ExceptionAsync(() => (isDesconexion ? gestor.DesconectarAsync("ana@servidor") : gestor.DisposeAsync().AsTask()).WaitAsync(EsperasPrueba.LimiteShell));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<CierreFallidoException>("el cierre de una sesión falló y el fallo sale después").Which.Message.Should().Contain(nameof(InvalidOperationException));
            _ = error!.InnerException.Should().BeNull("sin la excepción de dentro");
            _ = abiertas.Select(a => a.Conexion).Distinct().Should().HaveCount(3, "cada sesión tiene su conexión");
            foreach ((string clave, SesionShell sesion, ConexionFalsa conexion, Peticion peticion) in abiertas)
            {
                _ = conexion.IsDispuesta.Should().BeTrue($"la sesión de {clave} se cerró");
                _ = peticion.Salida.Leer(0, []).IsSellada.Should().BeTrue($"la sesión de {clave} selló lo que guardan sus peticiones");
                _ = sesion.Secretos.IsLiberado.Should().BeTrue($"la sesión de {clave} puso sus secretos a cero");
            }
        }

        // Al cerrarse native_ssh con una llamada que no responde: el cierre termina en su tope, la sesión queda sellada y a cero,
        // y lo que la llamada responde después sale entero como la marca (falla cerrado).
        [Fact]
        public async Task CierreDelProceso_ConUnaLlamadaQueNoResponde_TerminaEnSuTopeYFallaCerrado()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            RelojManual reloj = new();
            GestorSesiones gestor = Gestor(opciones, reloj: reloj);
            SesionShell sesion = Abrir(gestor, "ana@uno");
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string> llamada = LlamadaRetenidaAsync(gestor, "ana@uno", soltar.Task);
            try
            {
                // Act
                Task cierre = gestor.DisposeAsync().AsTask();
                await AvanzarCuandoEsteProgramadoAsync(reloj, TopeCierreProceso);
                await cierre.WaitAsync(EsperasPrueba.LimiteShell);
                bool isLiberado = sesion.Secretos.IsLiberado;
                _ = soltar.TrySetResult();
                string respuesta = await llamada.WaitAsync(EsperasPrueba.LimiteShell);

                // Assert
                using AssertionScope condiciones = new();
                _ = isLiberado.Should().BeTrue("agotado el tope, la sesión libera sus secretos aunque la llamada no haya respondido");
                _ = respuesta.Should().StartWith(TapadoSecretos.Marca).And.NotContain("respuesta de", "lo que responde después falla cerrado");
            }
            finally
            {
                _ = soltar.TrySetResult();
            }
        }

        // ssh_disconnect con una llamada que no responde: responde en su tope (EsperaTrasCtrlC + 2 s), con la sesión sellada y a
        // cero, y lo que la llamada responde después sale entero como la marca.
        [Fact]
        public async Task Desconexion_ConUnaLlamadaQueNoResponde_TerminaEnSuTopeYFallaCerrado()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(200) };
            RelojManual reloj = new();
            await using GestorSesiones gestor = Gestor(opciones, reloj: reloj);
            SesionShell sesion = Abrir(gestor, "ana@uno");
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string> llamada = LlamadaRetenidaAsync(gestor, "ana@uno", soltar.Task);
            try
            {
                // Act
                Task<DestinoSsh[]> desconexion = gestor.DesconectarAsync("ana@uno");
                await AvanzarCuandoEsteProgramadoAsync(reloj, gestor.EsperaTransferenciasCortadas);
                DestinoSsh[] cerradas = await desconexion.WaitAsync(EsperasPrueba.LimiteShell);
                bool isLiberado = sesion.Secretos.IsLiberado;
                _ = soltar.TrySetResult();
                string respuesta = await llamada.WaitAsync(EsperasPrueba.LimiteShell);

                // Assert
                using AssertionScope condiciones = new();
                _ = cerradas.Should().ContainSingle();
                _ = isLiberado.Should().BeTrue();
                _ = respuesta.Should().StartWith(TapadoSecretos.Marca).And.NotContain("respuesta de", "lo que responde después falla cerrado");
            }
            finally
            {
                _ = soltar.TrySetResult();
            }
        }

        // En cuanto la llamada que el cierre espera responde, el cierre sigue: ssh_disconnect no se queda hasta su tope (62 s aquí,
        // que se notarían), y la llamada sale tapada con los secretos de la sesión, aún activos.
        [Fact]
        public async Task Desconexion_LaLlamadaQueResponde_DejaSeguirAlCierreSinAgotarSuTope()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(60) };
            await using GestorSesiones gestor = Gestor(opciones);
            bool isEsperando = false;
            Abrir(gestor, "ana@uno").Secretos.ConsultaPrueba = consulta =>
            {
                if (consulta == "esperar")
                    Volatile.Write(ref isEsperando, true);
            };
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string> llamada = LlamadaRetenidaAsync(gestor, "ana@uno", soltar.Task);
            try
            {
                Task<DestinoSsh[]> desconexion = gestor.DesconectarAsync("ana@uno");
                await EsperasPrueba.EsperarHastaAsync(() => Volatile.Read(ref isEsperando), EsperasPrueba.LimiteShell);

                // Act
                _ = soltar.TrySetResult();
                bool isATiempo = await CumpleAsync(() => desconexion.IsCompleted);
                string respuesta = await llamada.WaitAsync(EsperasPrueba.LimiteShell);

                // Assert
                using AssertionScope condiciones = new();
                _ = isATiempo.Should().BeTrue("la llamada ya respondió: el cierre no espera más");
                _ = respuesta.Should().Be("respuesta de ana@uno");
            }
            finally
            {
                _ = soltar.TrySetResult();
            }
        }

        // Al cerrarse native_ssh con el shell de una sesión atascado en una escritura que el servidor no acepta (el cierre de la
        // sesión no termina mientras tanto): el tope cubre también ese cierre, y la sesión se sella y libera sus secretos igual.
        [Fact]
        public async Task CierreDelProceso_ConElCierreDeUnaSesionAtascado_TerminaEnSuTopeYLaSella()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion);
            RelojManual reloj = new();
            GestorSesiones gestor = Gestor(opciones, fabrica, reloj);
            HerramientasSsh h = new(gestor, opciones);
            _ = await h.EjecutarAsync("ana@uno", "a", esperarSegundos: 10).ComoComando();
            SesionShell sesion = gestor.ListarSesiones().Single();
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto)).Should().NotBeNull();
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            canal.RetenerEscrituras(retencion);
            _ = await h.EjecutarAsync("ana@uno", "b", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => canal.EscriturasRetenidas > 0, EsperasPrueba.LimiteShell);
            try
            {
                // Act
                Task cierre = gestor.DisposeAsync().AsTask();
                await AvanzarCuandoEsteProgramadoAsync(reloj, TopeCierreProceso);
                bool isATiempo = await CumpleAsync(() => cierre.IsCompleted);
                bool isLiberado = sesion.Secretos.IsLiberado;

                // Assert
                using AssertionScope condiciones = new();
                _ = isATiempo.Should().BeTrue("el tope del cierre de native_ssh cubre también el cierre atascado de la sesión");
                _ = isLiberado.Should().BeTrue("la sesión se sella y libera sus secretos aunque su cierre no haya terminado");
            }
            finally
            {
                retencion.Set();
            }
        }

        // Sin secretos no hay nada que tapar con ellos: ssh_disconnect no espera a la llamada en curso (con un tope de 62 s, la
        // espera se notaría) y la llamada responde después tal cual.
        [Fact]
        public async Task Desconexion_SinSecretos_NoEsperaALasLlamadasEnCurso()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(60) };
            await using GestorSesiones gestor = Gestor(opciones);
            _ = Abrir(gestor, "ana@uno", isConSecreto: false);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string> llamada = LlamadaRetenidaAsync(gestor, "ana@uno", soltar.Task);
            try
            {
                // Act
                Task<DestinoSsh[]> desconexion = gestor.DesconectarAsync("ana@uno");
                bool isATiempo = await CumpleAsync(() => desconexion.IsCompleted);
                bool isRetenida = !llamada.IsCompleted;
                _ = soltar.TrySetResult();
                string respuesta = await llamada.WaitAsync(EsperasPrueba.LimiteShell);

                // Assert
                using AssertionScope condiciones = new();
                _ = isATiempo.Should().BeTrue("sin secretos el cierre no espera a las llamadas");
                _ = isRetenida.Should().BeTrue("la llamada seguía sin responder cuando ssh_disconnect terminó");
                _ = respuesta.Should().Be("respuesta de ana@uno");
            }
            finally
            {
                _ = soltar.TrySetResult();
            }
        }

        // Algo que una llamada lanzó en segundo plano (hereda su contexto) anota la sesión después de que la llamada respondiera:
        // no cuenta como llamada en curso, y ssh_disconnect no la espera (con un tope de 62 s, se notaría).
        [Fact]
        public async Task Desconexion_LoQueAnotaUnaLlamadaYaRespondida_NoSeEspera()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(60) };
            await using GestorSesiones gestor = Gestor(opciones);
            _ = Abrir(gestor, "ana@uno");
            TaskCompletionSource anotar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? tarde = null;
            string respuesta = Texto(await FiltroPrueba.PorElFiltro(() =>
            {
                tarde = Task.Run(async () =>
                {
                    await anotar.Task.ConfigureAwait(false);
                    _ = gestor.Seleccionar(gestor.ParsearDestino("ana@uno"));
                });
                return Task.FromResult(Respuesta("hecho"));
            }));
            _ = anotar.TrySetResult();
            await tarde!.WaitAsync(EsperasPrueba.LimiteShell);

            // Act
            Task<DestinoSsh[]> desconexion = gestor.DesconectarAsync("ana@uno");
            bool isATiempo = await CumpleAsync(() => desconexion.IsCompleted);

            // Assert
            using AssertionScope condiciones = new();
            _ = respuesta.Should().Be("hecho");
            _ = isATiempo.Should().BeTrue("la llamada ya había respondido: no queda ninguna en curso");
        }

        // Un ssh_input que espera (esperarSegundos largo) al comando de otra sesión no retiene el cierre de esta, que tiene un
        // secreto: ssh_input solo anota la sesión de su petición. Antes anotaba todas (al mirar el shell de la suya) y, con el
        // cierre que espera a las llamadas en curso, ssh_disconnect de la otra esperaba su tope entero (62 s aquí).
        [Fact]
        public async Task Desconexion_UnSshInputQueEsperaEnOtraSesion_NoLaRetiene()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(60) };
            FabricaFalsa fabrica = new(Guion);
            await using GestorSesiones gestor = Gestor(opciones, fabrica);
            HerramientasSsh h = new(gestor, opciones);
            _ = Abrir(gestor, "ana@uno");
            ResultadoComando colgado = await h.EjecutarAsync("ana@dos", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(gestor, colgado.Id);
            int escriturasAntes = fabrica.Ultima!.EscriturasRecibidas;
            Task<CallToolResult> entrada = FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(colgado.Id, "hola", esperarSegundos: 60));
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima.EscriturasRecibidas > escriturasAntes, EsperasPrueba.LimiteShell);

            // Act
            Task<DestinoSsh[]> desconexion = gestor.DesconectarAsync("ana@uno");
            bool isATiempo = await CumpleAsync(() => desconexion.IsCompleted);
            bool isEntradaEnCurso = !entrada.IsCompleted;
            _ = await gestor.DesconectarAsync("ana@dos");
            _ = await Record.ExceptionAsync(() => entrada.WaitAsync(EsperasPrueba.LimiteShell));

            // Assert
            using AssertionScope condiciones = new();
            _ = isEntradaEnCurso.Should().BeTrue("el ssh_input seguía esperando a su comando");
            _ = isATiempo.Should().BeTrue("ssh_disconnect de la otra sesión no espera al ssh_input");
        }

        // Lo mismo con un ssh_set_cwd a un destino sin sesión al entrar (mira si se abrió una mientras esperaba) que se queda
        // conectando (hasta que la prueba suelta la conexión: su plazo, de 120 s, no vence antes): solo anota la sesión que mira.
        [Fact]
        public async Task Desconexion_UnSshSetCwdQueConectaOtraSesion_NoLaRetiene()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(60), TimeoutConexion = TimeSpan.FromSeconds(120) };
            using SemaphoreSlim conexion = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoConexion = conexion };
            await using GestorSesiones gestor = Gestor(opciones, fabrica);
            HerramientasSsh h = new(gestor, opciones);
            _ = Abrir(gestor, "ana@uno");
            Task<CallToolResult> fijar = FiltroPrueba.PorElFiltro(async () => Respuesta((await h.FijarDirectorioAsync("ana@dos", "/tmp")).Directorio ?? string.Empty));
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.ConexionesRetenidas == 1, EsperasPrueba.LimiteShell);

            // Act
            Task<DestinoSsh[]> desconexion = gestor.DesconectarAsync("ana@uno");
            bool isATiempo = await CumpleAsync(() => desconexion.IsCompleted);
            bool isFijarEnCurso = !fijar.IsCompleted;
            _ = conexion.Release();
            _ = await Record.ExceptionAsync(() => fijar.WaitAsync(EsperasPrueba.LimiteShell));

            // Assert
            using AssertionScope condiciones = new();
            _ = isFijarEnCurso.Should().BeTrue("el ssh_set_cwd seguía conectando");
            _ = isATiempo.Should().BeTrue("ssh_disconnect de la otra sesión no espera al ssh_set_cwd");
        }
    }
}

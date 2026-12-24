using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Transporte;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Sesion
{
    // El alcance del corte de ssh_disconnect: alcanza exactamente lo que ese ssh_disconnect cerraría si la sesión estuviera
    // abierta (el criterio de Seleccionar). Con usuario@servidor[:puerto], todo lo de ese destino, sea de las claves que sea
    // (un alias con su propio IdentityFile es otra sesión); con un alias, lo de ese alias con su usuario y su puerto, o lo que
    // comparte su sesión. Antes el corte iba solo por la clave de la sesión (destino y claves): lo que entró antes por un alias
    // con su IdentityFile no veía el corte de ssh_disconnect(usuario@servidor), y se ataba, fijaba estado o se conectaba
    // después de él. Por el filtro de llegadas (stdio), con el orden de llegada fijado y la ventana forzada sin esperas por
    // tiempo, en cada sitio que ata o crea una sesión.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Los gestores se liberan en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class CorteAlcanceDesconexionTests : IAsyncLifetime
    {
        private readonly OpcionesNativeSsh _opciones = new() { UsuarioPorDefecto = "ana", MaxConexionesPorVentana = 64 };
        private readonly List<GestorSesiones> _gestores = [];

        // kN: alias a ana@uno:22 con su propia clave (una sesión por alias); sN: alias a ana@uno:22 sin IdentityFile propio
        // (comparte la sesión de ana@uno); pN: alias a ana@uno:2222 con su clave. Lo demás, tal cual.
        private sealed class ResolutorDePrueba : IResolutorDestino
        {
            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) => destino.Servidor switch
            {
                ['k', >= '0' and <= '9', ..] alias => DestinoSsh.Resuelto("ana", "uno", 22, [$"/claves/{alias}"], alias),
                ['s', >= '0' and <= '9', ..] alias => DestinoSsh.Resuelto("ana", "uno", 22, null, alias),
                ['p', >= '0' and <= '9', ..] alias => DestinoSsh.Resuelto("ana", "uno", 2222, [$"/claves/{alias}"], alias),
                _ => destino
            };

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => servidor is ['k' or 's' or 'p', >= '0' and <= '9', ..] ? "uno" : null;
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            foreach (GestorSesiones gestor in _gestores)
                await gestor.DisposeAsync();
        }

        private GestorSesiones NuevoGestor()
        {
            GestorSesiones gestor = new(new FabricaFalsa(comando => new RespuestaFalsa($"eco:{comando}\n", 0)), new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorDePrueba());
            _gestores.Add(gestor);
            return gestor;
        }

        private static string Argumentos(string destino) => $"{{\"destino\":\"{destino}\"}}";

        private static void Llegan(LlegadasPeticiones llegadas, params (int Id, string Herramienta, string Destino)[] llamadas)
        {
            foreach ((int id, string herramienta, string destino) in llamadas)
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(id, herramienta, Argumentos(destino))));
        }

        private static Task<CallToolResult> Llamar(LlegadasPeticiones llegadas, int id, string herramienta, string destino, Func<Task> cuerpo) =>
            llegadas.Filtro(async (_, _) =>
            {
                await cuerpo().ConfigureAwait(false);
                return new CallToolResult();
            })(LlegadasPeticionesTests.Contexto(new RequestId(id), herramienta, Argumentos(destino)), CancellationToken.None).AsTask();

        // [1] por 'delante' llega antes que [2] ssh_disconnect('corte') y se queda retenido antes de atarse (en 'sitio'); [2]
        // corta con el gestor vacío; después [1] sigue. Devuelve el error de [1] (null si se ató) y si quedó alguna sesión.
        // sitio: «atar» (Entrar y, tras la espera, Atar: ssh_exec, ssh_set_cwd…), «atarsiexiste» (AtarSiExiste: ssh_set_cwd con
        // "" en solo lectura), «lectura» (Atar con el texto al empezar: ssh_read_file, ssh_search…) o «reset»
        // (ReiniciarShellConLimpieza con sinPerfil, que crea la sesión si no la hay).
        private static async Task<(Exception? Error, SesionShell[] Sesiones)> DelanteYCorteAsync(GestorSesiones gestor, string delante, string corte, string sitio)
        {
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string herramienta = sitio switch { "lectura" => "ssh_read_file", "reset" => "ssh_reset_shell", _ => "ssh_exec" };
            Llegan(llegadas, (1, herramienta, delante), (2, "ssh_disconnect", corte));
            TaskCompletionSource entro = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? error = null;
            Task<CallToolResult> deDelante = Llamar(llegadas, 1, herramienta, delante, async () =>
            {
                DestinoDeLlamada? entrada = sitio is "atar" or "atarsiexiste" ? gestor.Entrar(delante) : null;
                long instante = InstantesLlamadas.DeEstaLlamada();
                _ = entro.TrySetResult();
                await soltar.Task.ConfigureAwait(false);
                error = Record.Exception(() =>
                {
                    _ = sitio switch
                    {
                        "atar" => gestor.Atar(entrada!),
                        "atarsiexiste" => gestor.AtarSiExiste(entrada!),
                        "lectura" => gestor.Atar(delante),
                        _ => (object?)gestor.ReiniciarShellConLimpieza(gestor.ParsearDestino(delante), isSinPerfil: true, isVaciarCola: false, instante)
                    };
                });
            });
            await entro.Task.WaitAsync(EsperasPrueba.LimiteShell);
            _ = await Llamar(llegadas, 2, "ssh_disconnect", corte, () => gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino(corte))).WaitAsync(EsperasPrueba.LimiteShell);
            _ = soltar.TrySetResult();
            _ = await deDelante.WaitAsync(EsperasPrueba.LimiteShell);
            return (error, gestor.ListarSesiones());
        }

        // ¿ssh_disconnect('corte') cierra la sesión que abre 'delante'? Lo que hoy elige para cerrar.
        private async Task<bool> CerrariaAsync(string delante, string corte)
        {
            GestorSesiones gestor = NuevoGestor();
            SesionShell abierta = gestor.ObtenerSesion(delante);
            _ = await gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino(corte)).WaitAsync(EsperasPrueba.LimiteShell);
            return !gestor.ListarSesiones().Contains(abierta);
        }

        // El corte alcanza a lo de delante exactamente cuando ese ssh_disconnect cerraría su sesión abierta, en los cuatro sitios.
        [Theory]
        [InlineData("k1", "ana@uno", true)]
        [InlineData("s1", "ana@uno", true)]
        [InlineData("k1", "k1", true)]
        [InlineData("k1", "k2", false)]
        [InlineData("s1", "s2", true)]
        [InlineData("ana@uno", "k1", false)]
        [InlineData("ana@uno", "s1", true)]
        [InlineData("k1", "ana@uno:2222", false)]
        [InlineData("p1", "ana@uno", false)]
        [InlineData("p1", "ana@uno:2222", true)]
        [InlineData("k1", "bob@uno", false)]
        public async Task ElCorteAlcanzaLoQueSsh_disconnectCerraria(string delante, string corte, bool isAlcanzada)
        {
            // Arrange
            bool isCerraria = await CerrariaAsync(delante, corte);
            Dictionary<string, (Exception? Error, SesionShell[] Sesiones)> porSitio = [];

            // Act
            // ssh_reset_shell con el mismo texto que el ssh_disconnect no entra: por stdio, ssh_disconnect lo espera.
            foreach (string sitio in (string[])["atar", "atarsiexiste", "lectura", "reset"])
                if (sitio != "reset" || delante != corte)
                    porSitio[sitio] = await DelanteYCorteAsync(NuevoGestor(), delante, corte, sitio);

            // Assert
            using AssertionScope condiciones = new();
            _ = isCerraria.Should().Be(isAlcanzada, $"ssh_disconnect({corte}) {(isAlcanzada ? "cierra" : "no cierra")} la sesión abierta por {delante}");
            foreach ((string sitio, (Exception? error, SesionShell[] sesiones)) in porSitio)
                if (isAlcanzada)
                {
                    _ = error.Should().BeOfType<NativeSshException>($"{sitio}: lo de delante ({delante}) no se ata tras el corte de ssh_disconnect({corte}), que cerraría su sesión");
                    _ = error?.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
                    _ = error?.Message.Should().Contain(sitio == "reset" ? "cortó ese destino antes de que este ssh_reset_shell tomara ninguna sesión" : "cortó ese destino antes de que esta llamada se conectara", sitio);
                    _ = sesiones.Should().BeEmpty($"{sitio}: lo de delante no crea ninguna sesión tras el corte");
                }
                else
                {
                    _ = error.Should().BeNull($"{sitio}: ssh_disconnect({corte}) no cerraría la sesión de {delante}, así que su corte no la alcanza");
                }
        }

        // Dos ssh_disconnect del mismo servidor con distinto alcance, los dos después de lo de delante: el que lo alcanza cuenta
        // aunque después llegue otro que no lo alcanzaría (cada alcance guarda su propio corte).
        [Theory]
        [InlineData("ana@uno", "k2")]
        [InlineData("k2", "ana@uno")]
        public async Task DosCortesDelMismoServidor_ElQueAlcanzaCuentaAunqueLlegueOtroDespues(string primero, string segundo)
        {
            // Arrange
            GestorSesiones gestor = NuevoGestor();
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Llegan(llegadas, (1, "ssh_exec", "k1"), (2, "ssh_disconnect", primero), (3, "ssh_disconnect", segundo));
            TaskCompletionSource entro = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? error = null;
            Task<CallToolResult> delante = Llamar(llegadas, 1, "ssh_exec", "k1", async () =>
            {
                DestinoDeLlamada entrada = gestor.Entrar("k1");
                _ = entro.TrySetResult();
                await soltar.Task.ConfigureAwait(false);
                error = Record.Exception(() => gestor.Atar(entrada));
            });
            await entro.Task.WaitAsync(EsperasPrueba.LimiteShell);

            // Act
            _ = await Llamar(llegadas, 2, "ssh_disconnect", primero, () => gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino(primero))).WaitAsync(EsperasPrueba.LimiteShell);
            _ = await Llamar(llegadas, 3, "ssh_disconnect", segundo, () => gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino(segundo))).WaitAsync(EsperasPrueba.LimiteShell);
            _ = soltar.TrySetResult();
            _ = await delante.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = error.Should().BeOfType<NativeSshException>("ssh_disconnect(ana@uno) alcanza a lo de delante por k1, llegue antes o después que el de k2").Which.Message.Should().Contain("cortó ese destino antes de que esta llamada se conectara");
        }

        // Dos ssh_disconnect del mismo destino que cortan en orden inverso al de su llegada (el segundo termina antes): cuenta el
        // último que llegó, así que lo que llegó entre los dos sigue cortado aunque el primero corte después.
        [Fact]
        public async Task DosCortesDelMismoDestinoEnOrdenInverso_LoQueLlegoEntreLosDosSigueCortado()
        {
            // Arrange
            GestorSesiones gestor = NuevoGestor();
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Llegan(llegadas, (1, "ssh_disconnect", "ana@uno"), (2, "ssh_read_file", "ana@uno"), (3, "ssh_disconnect", "ana@uno"));

            // Act: el segundo ssh_disconnect corta antes que el primero; la lectura, que llegó entre los dos, se ata después.
            _ = await Llamar(llegadas, 3, "ssh_disconnect", "ana@uno", () => gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino("ana@uno"))).WaitAsync(EsperasPrueba.LimiteShell);
            _ = await Llamar(llegadas, 1, "ssh_disconnect", "ana@uno", () => gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino("ana@uno"))).WaitAsync(EsperasPrueba.LimiteShell);
            Exception? error = null;
            _ = await Llamar(llegadas, 2, "ssh_read_file", "ana@uno", () =>
            {
                error = Record.Exception(() => gestor.Atar("ana@uno"));
                return Task.CompletedTask;
            }).WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = error.Should().BeOfType<NativeSshException>("la lectura llegó antes que el segundo ssh_disconnect, que ya cortó").Which.Message.Should().Contain("cortó ese destino antes de que esta llamada se conectara");
            _ = gestor.ListarSesiones().Should().BeEmpty();
        }

        // m1 y j1 llevan a ana@uno:22 con la misma clave (la misma sesión); con 'isCambiada', m1 pasa a otra clave (la configuración
        // de ssh cambió con la sesión viva).
        private sealed class ResolutorQueCambia : IResolutorDestino
        {
            public bool IsCambiada { get; set; }

            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) => destino.Servidor switch
            {
                "m1" => DestinoSsh.Resuelto("ana", "uno", 22, [IsCambiada ? "/claves/m-nueva" : "/claves/m"], "m1"),
                "j1" => DestinoSsh.Resuelto("ana", "uno", 22, ["/claves/m"], "j1"),
                _ => destino
            };

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => servidor is "m1" or "j1" ? "uno" : null;
        }

        // La sesión que ssh_disconnect cierra por el alias que recuerda, aunque ese alias lleve ya a otra clave (la configuración
        // cambió): lo que aún no se había atado y se ataría a esa sesión (una lectura por otro alias de la misma clave) tampoco se
        // ata después del corte, aunque su destino no sea el que se pidió. Es el corte de cada sesión cerrada, por su clave.
        [Fact]
        public async Task SesionCerradaPorElAliasQueRecuerda_LoQueSeAtariaAElla_NoSeAtaTrasElCorte()
        {
            // Arrange
            ResolutorQueCambia resolutor = new();
            GestorSesiones gestor = new(new FabricaFalsa(comando => new RespuestaFalsa($"eco:{comando}\n", 0)), new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, resolutor);
            _gestores.Add(gestor);
            SesionShell abierta = gestor.ObtenerSesion("m1");
            resolutor.IsCambiada = true;
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Llegan(llegadas, (1, "ssh_read_file", "j1"), (2, "ssh_disconnect", "m1"));
            TaskCompletionSource entro = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? error = null;
            Task<CallToolResult> delante = Llamar(llegadas, 1, "ssh_read_file", "j1", async () =>
            {
                _ = entro.TrySetResult();
                await soltar.Task.ConfigureAwait(false);
                error = Record.Exception(() => gestor.Atar("j1"));
            });
            await entro.Task.WaitAsync(EsperasPrueba.LimiteShell);

            // Act
            _ = await Llamar(llegadas, 2, "ssh_disconnect", "m1", () => gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino("m1"))).WaitAsync(EsperasPrueba.LimiteShell);
            _ = soltar.TrySetResult();
            _ = await delante.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = gestor.ListarSesiones().Should().NotContain(abierta, "precondición: ssh_disconnect(m1) cerró la sesión que recordaba m1");
            _ = error.Should().BeOfType<NativeSshException>("la lectura se ataría a la sesión cerrada (su clave), y llegó antes del corte").Which.Message.Should().Contain("cortó ese destino antes de que esta llamada se conectara");
            _ = gestor.ListarSesiones().Should().BeEmpty();
        }

        // Dos ssh_disconnect del mismo alias que cierran, en orden inverso al de su llegada, cada uno una sesión de la misma clave
        // (la cierran por el alias que recuerda, con la configuración ya cambiada): cuenta el último que llegó, también en el corte
        // de cada sesión cerrada, así que lo que llegó entre los dos y se ataría a esa clave (una lectura por otro alias, que el
        // corte del destino pedido no alcanza) sigue cortado aunque el primero cierre después. Sin el máximo, el primero, al
        // cerrar más tarde, dejaba en ese corte su instante, anterior a la lectura, y la lectura se ataba.
        [Fact]
        public async Task DosCortesDeSesionesDeLaMismaClaveEnOrdenInverso_LoQueLlegoEntreLosDosSigueCortado()
        {
            // Arrange: la primera sesión, abierta por m1 con su clave de entonces; la configuración cambia.
            ResolutorQueCambia resolutor = new();
            GestorSesiones gestor = new(new FabricaFalsa(comando => new RespuestaFalsa($"eco:{comando}\n", 0)), new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, resolutor);
            _gestores.Add(gestor);
            SesionShell primera = gestor.ObtenerSesion("m1");
            resolutor.IsCambiada = true;
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Llegan(llegadas, (1, "ssh_disconnect", "m1"), (2, "ssh_read_file", "j1"), (3, "ssh_disconnect", "m1"));

            // Act: el tercero cierra la primera; se vuelve a abrir una de esa clave por m1 (otra vez con su clave de entonces) y el
            // primero, que llegó antes que la lectura, la cierra después; la lectura, que llegó entre los dos, se ata al final.
            _ = await Llamar(llegadas, 3, "ssh_disconnect", "m1", () => gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino("m1"))).WaitAsync(EsperasPrueba.LimiteShell);
            resolutor.IsCambiada = false;
            SesionShell segunda = gestor.ObtenerSesion("m1");
            resolutor.IsCambiada = true;
            _ = await Llamar(llegadas, 1, "ssh_disconnect", "m1", () => gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino("m1"))).WaitAsync(EsperasPrueba.LimiteShell);
            Exception? error = null;
            _ = await Llamar(llegadas, 2, "ssh_read_file", "j1", () =>
            {
                error = Record.Exception(() => gestor.Atar("j1"));
                return Task.CompletedTask;
            }).WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = segunda.Should().NotBeSameAs(primera, "precondición: la segunda es otra sesión de la misma clave");
            _ = primera.IsCerrada.Should().BeTrue("precondición: el ssh_disconnect que llegó tercero cerró la primera");
            _ = segunda.IsCerrada.Should().BeTrue("precondición: el que llegó primero cerró la segunda, después");
            _ = error.Should().BeOfType<NativeSshException>("la lectura llegó antes que el ssh_disconnect que cerró primero una sesión de su clave").Which.Message.Should().Contain("cortó ese destino antes de que esta llamada se conectara");
            _ = gestor.ListarSesiones().Should().BeEmpty();
        }

        // ssh_reset_shell por el alias que llegó antes que ssh_disconnect(usuario@servidor) y se aplica después, cuando lo de
        // detrás (que no lo espera: por HTTP, o con otro texto de destino) ya abrió su sesión: no reinicia el shell de lo de
        // detrás (sin sinPerfil tampoco).
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ResetDeDelante_ConLaSesionDeLoDeDetras_NoLaReinicia(bool isSinPerfil)
        {
            // Arrange
            GestorSesiones gestor = NuevoGestor();
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Llegan(llegadas, (1, "ssh_reset_shell", "k1"), (2, "ssh_disconnect", "ana@uno"));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? error = null;
            ResultadoReinicio? reinicio = null;
            Task<CallToolResult> delante = Llamar(llegadas, 1, "ssh_reset_shell", "k1", async () =>
            {
                long instante = InstantesLlamadas.DeEstaLlamada();
                await soltar.Task.ConfigureAwait(false);
                error = Record.Exception(() => reinicio = gestor.ReiniciarShellConLimpieza(gestor.ParsearDestino("k1"), isSinPerfil, isVaciarCola: false, instante));
            });
            _ = await Llamar(llegadas, 2, "ssh_disconnect", "ana@uno", () => gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino("ana@uno"))).WaitAsync(EsperasPrueba.LimiteShell);
            // Lo de detrás, sin pasar por el filtro (por HTTP, o con otro texto que el del reset): entra después del corte.
            SesionShell deDetras = gestor.Atar(gestor.Entrar("k1")).Sesion;

            // Act
            _ = soltar.TrySetResult();
            _ = await delante.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>("el reset llegó antes del ssh_disconnect que cortó su destino: no se aplica a la sesión que abrió lo de detrás");
            _ = error?.Message.Should().Be("No se ha hecho: un ssh_disconnect de ana@uno:22 lanzado después de este ssh_reset_shell cortó ese destino antes de que este ssh_reset_shell tomara ninguna sesión, y lo lanzado antes de un ssh_disconnect no crea ni reinicia ninguna sesión después de él, así que no se ha cambiado nada. Repite la llamada si aún la quieres: se aplicará a la sesión que haya entonces.");
            _ = reinicio.Should().BeNull();
            _ = deDetras.IsSinPerfil.Should().BeFalse("el shell de lo de detrás no pasa a sin perfil por un reset que llegó antes del corte");
            _ = gestor.ListarSesiones().Should().Equal([deDetras]);
        }
        // Por las herramientas, el caso del modelo: [1] ssh_set_cwd por el alias con su IdentityFile llega antes que [2]
        // ssh_disconnect(ana@uno) y se retiene tras esperar a los ssh_set_cwd anteriores, antes de atarse; [2] corta con el
        // gestor vacío y responde. En el turno siguiente, con esa respuesta leída, [3] ssh_exec por el alias. Antes [1] fijaba
        // su directorio en una conexión abierta después del corte y [3] corría en ella, en ese directorio.
        [Fact]
        public async Task SetCwdPorElAlias_DisconnectDelServidor_ElTurnoSiguienteNoCorreEnSuDirectorio()
        {
            // Arrange
            FabricaFalsa fabrica = new(GuionDirectorio);
            GestorSesiones gestor = new(fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorDePrueba());
            _gestores.Add(gestor);
            HerramientasSsh herramientas = new(gestor, _opciones);
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            const string ArgumentosCwd = "{\"destino\":\"k1\",\"ruta\":\"/var/www/proyecto\"}";
            const string ArgumentosExec = "{\"destino\":\"k1\",\"comando\":\"echo turno_siguiente\"}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", ArgumentosCwd)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(2, "ssh_disconnect", Argumentos("ana@uno"))));
            TaskCompletionSource entro = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            herramientas.TrasEsperarAnterioresSetCwdPrueba = ruta =>
            {
                _ = entro.TrySetResult();
                _ = soltar.Task.Wait(EsperasPrueba.LimiteShell);
            };
            Exception? errorCwd = null;
            // En su propia tarea: el gancho retiene el hilo que llega a él, y sin espera previa que ceda sería el de la prueba.
            Task<CallToolResult> cwd = Task.Run(() => llegadas.Filtro(async (contexto, token) =>
            {
                errorCwd = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync("k1", "/var/www/proyecto", token)).ConfigureAwait(false);
                return new CallToolResult();
            })(LlegadasPeticionesTests.Contexto(new RequestId(1), "ssh_set_cwd", ArgumentosCwd), CancellationToken.None).AsTask());
            await entro.Task.WaitAsync(EsperasPrueba.LimiteShell);
            _ = await llegadas.Filtro(async (contexto, token) =>
            {
                _ = await herramientas.DesconectarAsync("ana@uno", token).ConfigureAwait(false);
                return new CallToolResult();
            })(LlegadasPeticionesTests.Contexto(new RequestId(2), "ssh_disconnect", Argumentos("ana@uno")), CancellationToken.None).AsTask().WaitAsync(EsperasPrueba.LimiteShell);
            _ = soltar.TrySetResult();
            _ = await cwd.WaitAsync(EsperasPrueba.LimiteShell);
            herramientas.TrasEsperarAnterioresSetCwdPrueba = null;

            // Act: el turno siguiente.
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(3, "ssh_exec", ArgumentosExec)));
            _ = await llegadas.Filtro(async (contexto, token) => await herramientas.EjecutarAsync("k1", "echo turno_siguiente", cancellationToken: token).ConfigureAwait(false))(LlegadasPeticionesTests.Contexto(new RequestId(3), "ssh_exec", ArgumentosExec), CancellationToken.None).AsTask().WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = errorCwd.Should().BeOfType<NativeSshException>("el ssh_set_cwd del alias llegó antes que ssh_disconnect(ana@uno), que cerraría su sesión, y no se había atado");
            _ = errorCwd?.Message.Should().Contain("cortó ese destino antes de que esta llamada se conectara");
            string ultimo = fabrica.Ultima?.ComandosConDirectorio.LastOrDefault() ?? string.Empty;
            _ = ultimo.Should().NotStartWith("[en /var/www/proyecto]", "lo del turno siguiente va a una conexión nueva, en $HOME, no al directorio que fijó lo de delante tras el corte");
            _ = fabrica.Conexiones.Should().Be(1, "solo conecta lo del turno siguiente");
        }

        // Con otro texto de destino no hay orden de llegada entre ssh_disconnect y lo demás (límite escrito): lo que dependía de
        // un ssh_set_cwd por el alias que el corte de ssh_disconnect(ana@uno) no dejó fijar (un ssh_exec, una ruta relativa de
        // ssh_set_cwd o ssh_info) falla sin enviar nada, y su error da la causa que pasó (la sesión de ese ssh_set_cwd dejó de ser
        // la del destino), no que empezaría en el directorio de trabajo anterior, que no había. Antes daba esa razón falsa.
        [Theory]
        [InlineData("ssh_exec")]
        [InlineData("ssh_set_cwd")]
        [InlineData("ssh_info")]
        public async Task SetCwdPorElAliasCortado_LoQueDependiaDeElEnElMismoTurno_DiceLaCausaQuePaso(string detras)
        {
            // Arrange
            FabricaFalsa fabrica = new(GuionDirectorio);
            GestorSesiones gestor = new(fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorDePrueba());
            _gestores.Add(gestor);
            HerramientasSsh herramientas = new(gestor, _opciones);
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            const string ArgumentosCwd = "{\"destino\":\"k1\",\"ruta\":\"/var/www/proyecto\"}";
            string argumentosDetras = detras switch
            {
                "ssh_exec" => "{\"destino\":\"k1\",\"comando\":\"echo detras\"}",
                "ssh_info" => "{\"destino\":\"k1\"}",
                _ => "{\"destino\":\"k1\",\"ruta\":\"sub\"}"
            };
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", ArgumentosCwd)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(2, "ssh_disconnect", Argumentos("ana@uno"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(3, detras, argumentosDetras)));
            TaskCompletionSource entro = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            herramientas.TrasEsperarAnterioresSetCwdPrueba = ruta =>
            {
                _ = entro.TrySetResult();
                _ = soltar.Task.Wait(EsperasPrueba.LimiteShell);
            };
            Exception? errorCwd = null;
            Task<CallToolResult> cwd = Task.Run(() => llegadas.Filtro(async (contexto, token) =>
            {
                errorCwd = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync("k1", "/var/www/proyecto", token)).ConfigureAwait(false);
                return new CallToolResult();
            })(LlegadasPeticionesTests.Contexto(new RequestId(1), "ssh_set_cwd", ArgumentosCwd), CancellationToken.None).AsTask());
            await entro.Task.WaitAsync(EsperasPrueba.LimiteShell);
            _ = await llegadas.Filtro(async (contexto, token) =>
            {
                _ = await herramientas.DesconectarAsync("ana@uno", token).ConfigureAwait(false);
                return new CallToolResult();
            })(LlegadasPeticionesTests.Contexto(new RequestId(2), "ssh_disconnect", Argumentos("ana@uno")), CancellationToken.None).AsTask().WaitAsync(EsperasPrueba.LimiteShell);
            Exception? errorExec = null;
            Task<CallToolResult> exec = Task.Run(() => llegadas.Filtro(async (contexto, token) =>
            {
                errorExec = await Record.ExceptionAsync(() => detras switch
                {
                    "ssh_exec" => herramientas.EjecutarAsync("k1", "echo detras", cancellationToken: token),
                    "ssh_info" => herramientas.InformarHerramientaAsync("k1", cancellationToken: token),
                    _ => herramientas.FijarDirectorioAsync("k1", "sub", token)
                }).ConfigureAwait(false);
                return new CallToolResult();
            })(LlegadasPeticionesTests.Contexto(new RequestId(3), detras, argumentosDetras), CancellationToken.None).AsTask());

            // Act
            _ = soltar.TrySetResult();
            _ = await cwd.WaitAsync(EsperasPrueba.LimiteShell);
            _ = await exec.WaitAsync(EsperasPrueba.LimiteShell);
            herramientas.TrasEsperarAnterioresSetCwdPrueba = null;

            // Assert
            using AssertionScope condiciones = new();
            _ = errorCwd?.Message.Should().Contain("cortó ese destino antes de que esta llamada se conectara", "precondición: el corte alcanzó al ssh_set_cwd del alias");
            _ = errorExec.Should().BeOfType<NativeSshException>();
            _ = errorExec?.Message.Should().Contain("del que dependía no se completó").And.Contain("dejó de ser la del destino").And.NotContain("directorio de trabajo anterior");
            if (detras == "ssh_info")
                _ = errorExec?.Message.Should().Contain("ssh_info no daría el directorio que pedía ni sondearía en él");
            _ = fabrica.Conexiones.Should().Be(0, "no se envió nada");
        }

        // La sesión de un ssh_set_cwd se cierra entre su comprobación final y la fijación en native_ssh (su error no lleva
        // OtraSesionException): lo que lo esperaba da igual la causa de la sesión perdida, no el directorio anterior.
        [Fact]
        public async Task SetCwdConLaSesionCerradaAlFijarla_LoQueLoEsperaba_DiceLaCausaQuePaso()
        {
            // Arrange
            FabricaFalsa fabrica = new(GuionDirectorio);
            GestorSesiones gestor = new(fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorDePrueba());
            _gestores.Add(gestor);
            HerramientasSsh herramientas = new(gestor, _opciones)
            {
                TrasComprobarSesionSetCwdPrueba = () => _ = gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino("ana@uno")).GetAwaiter().GetResult()
            };
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            const string ArgumentosCwd = "{\"destino\":\"ana@uno\",\"ruta\":\"/var/www/proyecto\"}";
            const string ArgumentosExec = "{\"destino\":\"ana@uno\",\"comando\":\"echo detras\"}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", ArgumentosCwd)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(3, "ssh_exec", ArgumentosExec)));
            Exception? errorCwd = null;
            Task<CallToolResult> cwd = Task.Run(() => llegadas.Filtro(async (contexto, token) =>
            {
                errorCwd = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync("ana@uno", "/var/www/proyecto", token)).ConfigureAwait(false);
                return new CallToolResult();
            })(LlegadasPeticionesTests.Contexto(new RequestId(1), "ssh_set_cwd", ArgumentosCwd), CancellationToken.None).AsTask());
            Exception? errorExec = null;
            Task<CallToolResult> exec = Task.Run(() => llegadas.Filtro(async (contexto, token) =>
            {
                errorExec = await Record.ExceptionAsync(() => herramientas.EjecutarAsync("ana@uno", "echo detras", cancellationToken: token)).ConfigureAwait(false);
                return new CallToolResult();
            })(LlegadasPeticionesTests.Contexto(new RequestId(3), "ssh_exec", ArgumentosExec), CancellationToken.None).AsTask());

            // Act
            _ = await cwd.WaitAsync(EsperasPrueba.LimiteShell);
            _ = await exec.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = errorCwd.Should().BeOfType<NativeSshException>("precondición: el ssh_set_cwd no se fijó");
            _ = errorCwd?.InnerException.Should().BeNull("precondición: este error no lleva OtraSesionException");
            _ = errorExec.Should().BeOfType<NativeSshException>();
            _ = errorExec?.Message.Should().Contain("del que dependía no se completó").And.Contain("dejó de ser la del destino").And.NotContain("directorio de trabajo anterior");
        }

        // El alias q1, que la configuración de ssh lleva a ana@uno o, cambiada, a bob@uno (otro User, misma clave).
        private sealed class ResolutorQueCambiaDeUsuario : IResolutorDestino
        {
            public bool IsCambiada { get; set; }

            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) => destino.Servidor switch
            {
                "q1" => DestinoSsh.Resuelto(IsCambiada ? "bob" : "ana", "uno", 22, ["/claves/q"], "q1"),
                _ => destino
            };

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => servidor is "q1" ? "uno" : null;
        }

        // El alcance del corte de un alias lleva su clave de sesión (su usuario y su puerto), no solo el alias. Dos
        // ssh_disconnect(q1) con la configuración de ssh cambiada entre los dos (otro User): lo que llegó antes que el primero,
        // por q1 con el usuario de entonces, sigue cortado aunque el segundo (con bob) corte después y la configuración vuelva a
        // la de antes. Con solo el alias, el corte del segundo pisaba al del primero y no alcanzaba a lo de ana: se ataba después
        // del corte. La configuración vuelve a ana antes de que [1] siga: si no, [1] falla antes por el destino cambiado, sin
        // llegar al corte.
        [Fact]
        public async Task DosCortesDelMismoAliasConOtroUsuarioEntreMedias_LoDeDelanteSigueCortado()
        {
            // Arrange
            ResolutorQueCambiaDeUsuario resolutor = new();
            GestorSesiones gestor = new(new FabricaFalsa(comando => new RespuestaFalsa($"eco:{comando}\n", 0)), new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, resolutor);
            _gestores.Add(gestor);
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Llegan(llegadas, (1, "ssh_exec", "q1"), (2, "ssh_disconnect", "q1"), (3, "ssh_disconnect", "q1"));
            TaskCompletionSource entro = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? error = null;
            Task<CallToolResult> delante = Llamar(llegadas, 1, "ssh_exec", "q1", async () =>
            {
                DestinoDeLlamada entrada = gestor.Entrar("q1");
                _ = entro.TrySetResult();
                await soltar.Task.ConfigureAwait(false);
                error = Record.Exception(() => gestor.Atar(entrada));
            });
            await entro.Task.WaitAsync(EsperasPrueba.LimiteShell);
            _ = await Llamar(llegadas, 2, "ssh_disconnect", "q1", () => gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino("q1"))).WaitAsync(EsperasPrueba.LimiteShell);
            resolutor.IsCambiada = true;
            _ = await Llamar(llegadas, 3, "ssh_disconnect", "q1", () => gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino("q1"))).WaitAsync(EsperasPrueba.LimiteShell);
            resolutor.IsCambiada = false;

            // Act
            _ = soltar.TrySetResult();
            _ = await delante.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>("ssh_disconnect(q1) con ana alcanzaba a lo de delante (q1 con ana), aunque después corte otro con bob")
                .Which.Message.Should().Contain("cortó ese destino antes de que esta llamada se conectara");
            _ = gestor.ListarSesiones().Should().BeEmpty();
        }

        // El shell falso: la validación de ssh_set_cwd da el directorio marcado; lo demás, su eco.
        private static RespuestaFalsa GuionDirectorio(string comando)
        {
            const string Formato = "__NS_CWD_%s__ %s\\n' ";
            if (!comando.Contains("pwd -P", StringComparison.Ordinal))
                return comando == ConexionFalsa.ComandoFijacion ? new(string.Empty, 0) : new($"eco:{comando}\n", 0);

            int posicion = comando.IndexOf(Formato, StringComparison.Ordinal) + Formato.Length;
            string id = comando[posicion..(posicion + 32)];
            return new($"__NS_CWD_{id}__ {Convert.ToBase64String(Encoding.UTF8.GetBytes("/var/www/proyecto"))}\n", 0);
        }
    }
}

using System.Diagnostics.CodeAnalysis;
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
    // El corte de ssh_disconnect: lo que llegó antes que él y aún no se había atado a una sesión ya no se ata a ninguna, haya o
    // no sesión cuando el corte empieza. ssh_disconnect no espera a lo que llegó antes (es la vía para abortar), así que puede
    // terminar antes de que eso se ate: sin el corte, lo de delante abría después la conexión (o tomaba la que había abierto lo
    // de detrás) y lo que llegó detrás del ssh_disconnect corría en ella. Por el filtro de llegadas, con el orden de llegada del
    // transporte (stdio), en cada sitio que ata o crea una sesión: Atar y AtarSiExiste tras Entrar y Atar con el texto (las
    // lecturas, que se atan al empezar). Y sin llegada (HTTP), con el instante de la entrada. ssh_reset_shell no está: por
    // stdio, ssh_disconnect espera a un ssh_reset_shell de su texto que llegó antes (LlegadasPeticiones), así que nunca se aplica
    // después del corte.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class CorteDeDesconexionTests : IAsyncLifetime
    {
        private const string Destino = "ana@uno";
        private const string Clave = "ana@uno:22";
        private const string ArgumentosDestino = "{\"destino\":\"ana@uno\"}";
        private const string ArgumentosExec = "{\"destino\":\"ana@uno\",\"comando\":\"true\"}";
        private const string ArgumentosLectura = "{\"destino\":\"ana@uno\",\"ruta\":\"/etc/hostname\"}";

        private const string MensajeCorte = "No se ha hecho: un ssh_disconnect de ana@uno:22 lanzado después de esta llamada cortó ese destino antes de que esta llamada se conectara, y lo lanzado antes de un ssh_disconnect no abre ni usa ninguna conexión después de él, así que no se ha enviado nada ni se ha abierto ninguna conexión. Repite la llamada si aún la quieres: irá a una conexión nueva.";

        private readonly OpcionesNativeSsh _opciones = new() { UsuarioPorDefecto = "ana" };
        private readonly FabricaFalsa _fabrica = new(comando => new RespuestaFalsa($"eco:{comando}\n", 0));
        private readonly LlegadasPeticiones _llegadas = new(TimeProvider.System);
        private GestorSesiones _gestor = null!;

        // xUnit 2 crea y limpia con IAsyncLifetime, no con IAsyncDisposable (LimpiezaClasesPruebaTests).
        public Task InitializeAsync()
        {
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        // Las llegadas del turno, en orden, como las anota la lectura de stdin.
        private void Llegan(params (int Id, string Herramienta, string Argumentos)[] llamadas)
        {
            foreach ((int id, string herramienta, string argumentos) in llamadas)
                _llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(id, herramienta, argumentos)));
        }

        // Una llamada por el filtro de llegadas (con su instante de llegada): 'cuerpo' hace lo que haría su herramienta.
        private Task<CallToolResult> Llamar(int id, string herramienta, string argumentos, Func<Task> cuerpo) =>
            _llegadas.Filtro(async (_, _) =>
            {
                await cuerpo().ConfigureAwait(false);
                return new CallToolResult();
            })(LlegadasPeticionesTests.Contexto(new RequestId(id), herramienta, argumentos), CancellationToken.None).AsTask();

        private Task<CallToolResult> Desconectar(int id) => Llamar(id, "ssh_disconnect", ArgumentosDestino, () => _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino))).WaitAsync(EsperasPrueba.LimiteShell);

        // Lo de detrás del ssh_disconnect (un ssh_exec), que se ata como su herramienta: su sesión.
        private async Task<SesionShell> DetrasAsync(int id)
        {
            SesionShell? sesion = null;
            _ = await Llamar(id, "ssh_exec", ArgumentosExec, () =>
            {
                sesion = _gestor.Atar(_gestor.Entrar(Destino)).Sesion;
                return Task.CompletedTask;
            }).WaitAsync(EsperasPrueba.LimiteShell);
            return sesion!;
        }

        private static void ExigirCorte(Exception? error, string mensaje)
        {
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>("lo que llegó antes del ssh_disconnect y aún no se había atado no se ata después del corte");
            _ = error?.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = error?.Message.Should().Be(mensaje);
        }

        // [1] entra sin sesión y, antes de atarse, [2] ssh_disconnect corta (sin sesiones que cerrar): [1] no se ata a ninguna
        // (Atar no la crea; AtarSiExiste, la de ssh_set_cwd con "" en solo lectura, tampoco devuelve ninguna), y [3] abre la suya.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SinSesion_DisconnectEntreLaEntradaYElAtado_LoDeDelanteNoSeAta(bool isCrear)
        {
            // Arrange
            Llegan((1, "ssh_exec", ArgumentosExec), (2, "ssh_disconnect", ArgumentosDestino), (3, "ssh_exec", ArgumentosExec));
            TaskCompletionSource entro = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? error = null;
            Task<CallToolResult> delante = Llamar(1, "ssh_exec", ArgumentosExec, async () =>
            {
                DestinoDeLlamada entrada = _gestor.Entrar(Destino);
                _ = entro.TrySetResult();
                await soltar.Task.ConfigureAwait(false);
                error = Record.Exception(() =>
                {
                    _ = isCrear ? _gestor.Atar(entrada) : _gestor.AtarSiExiste(entrada);
                });
            });
            await entro.Task.WaitAsync(EsperasPrueba.LimiteShell);

            // Act
            _ = await Desconectar(2);
            _ = soltar.TrySetResult();
            _ = await delante.WaitAsync(EsperasPrueba.LimiteShell);
            SesionShell deDetras = await DetrasAsync(3);

            // Assert
            ExigirCorte(error, MensajeCorte);
            _ = _gestor.ListarSesiones().Should().Equal([deDetras], "solo queda la sesión de lo de detrás");
        }

        // Con sesión antes del turno, [1] tarda en entrar (p. ej. su ssh -G) y [2] cierra la sesión antes: [1] entra sin sesión y
        // con el recuento de cierres ya cambiado, y no abre otra después del corte.
        [Fact]
        public async Task ConSesionPrevia_LoDeDelanteEntraTrasElCorte_NoAbreOtra()
        {
            // Arrange
            SesionShell previa = _gestor.ObtenerSesion(Destino);
            Llegan((1, "ssh_exec", ArgumentosExec), (2, "ssh_disconnect", ArgumentosDestino), (3, "ssh_exec", ArgumentosExec));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? error = null;
            Task<CallToolResult> delante = Llamar(1, "ssh_exec", ArgumentosExec, async () =>
            {
                await soltar.Task.ConfigureAwait(false);
                error = Record.Exception(() =>
                {
                    _ = _gestor.Atar(_gestor.Entrar(Destino));
                });
            });

            // Act
            _ = await Desconectar(2);
            _ = soltar.TrySetResult();
            _ = await delante.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            ExigirCorte(error, MensajeCorte);
            _ = _gestor.ListarSesiones().Should().BeEmpty($"la previa ({previa.Destino.Clave}) se cerró y lo de delante no abre otra");
        }

        // [3] ya abrió la sesión de después del corte cuando [1] entra: [1] no se ata a ella (Atar ni AtarSiExiste).
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task LoDeDelanteEntraConLaSesionDeLoDeDetras_NoSeAtaAElla(bool isCrear)
        {
            // Arrange
            Llegan((1, "ssh_exec", ArgumentosExec), (2, "ssh_disconnect", ArgumentosDestino), (3, "ssh_exec", ArgumentosExec));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? error = null;
            Task<CallToolResult> delante = Llamar(1, "ssh_exec", ArgumentosExec, async () =>
            {
                await soltar.Task.ConfigureAwait(false);
                DestinoDeLlamada entrada = _gestor.Entrar(Destino);
                error = Record.Exception(() =>
                {
                    _ = isCrear ? _gestor.Atar(entrada) : _gestor.AtarSiExiste(entrada);
                });
            });

            // Act
            _ = await Desconectar(2);
            SesionShell deDetras = await DetrasAsync(3);
            _ = soltar.TrySetResult();
            _ = await delante.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            ExigirCorte(error, MensajeCorte);
            _ = _gestor.ListarSesiones().Should().Equal([deDetras]);
        }

        // Una lectura (se ata con el texto, al empezar, sin Entrar) que llegó antes del ssh_disconnect y empieza después del
        // corte: no abre la conexión que usaría lo de detrás.
        [Fact]
        public async Task Lectura_QueEmpiezaTrasElCorte_NoAbreLaSesion()
        {
            // Arrange
            Llegan((1, "ssh_read_file", ArgumentosLectura), (2, "ssh_disconnect", ArgumentosDestino), (3, "ssh_exec", ArgumentosExec));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? error = null;
            Task<CallToolResult> delante = Llamar(1, "ssh_read_file", ArgumentosLectura, async () =>
            {
                await soltar.Task.ConfigureAwait(false);
                error = Record.Exception(() =>
                {
                    _ = _gestor.Atar(Destino);
                });
            });

            // Act
            _ = await Desconectar(2);
            _ = soltar.TrySetResult();
            _ = await delante.WaitAsync(EsperasPrueba.LimiteShell);
            SesionShell deDetras = await DetrasAsync(3);

            // Assert
            ExigirCorte(error, MensajeCorte);
            _ = _gestor.ListarSesiones().Should().Equal([deDetras]);
        }

        // Lo que depende del directorio (ssh_exec, por su herramienta) y llegó detrás de un ssh_set_cwd que registró su cambio y no
        // se fijó (llegó mientras seguía en curso), y de un ssh_disconnect de su texto que cortó entre los dos: corre, en la conexión nueva (su directorio es el
        // $HOME de esta). Antes fallaba con «el comando empezaría en el directorio de trabajo anterior», que tras el corte no es
        // cierto. Sigue fallando sin el ssh_disconnect, con él antes del ssh_set_cwd, o si el ssh_set_cwd era de otro texto de la
        // misma sesión.
        [Theory]
        [InlineData("corte_detras", true)]
        [InlineData("sin_corte", false)]
        [InlineData("corte_delante", false)]
        [InlineData("cwd_otro_texto", false)]
        public async Task SetCwdRegistradoSinFijar_YUnDisconnectEnMedio_LaHerramientaDeDetrasSoloSigueTrasElCorteDeSuTexto(string caso, bool isSigue)
        {
            // Arrange
            string textoCwd = caso == "cwd_otro_texto" ? "uno" : Destino;
            string argumentosCwd = $"{{\"destino\":\"{textoCwd}\",\"ruta\":\"/srv/no_existe\"}}";
            int idCwd = caso == "corte_delante" ? 2 : 1;
            int idCorte = caso == "corte_delante" ? 1 : 2;
            List<(int Id, string Herramienta, string Argumentos)> lineas = [(idCwd, "ssh_set_cwd", argumentosCwd), (3, "ssh_exec", ArgumentosExec)];
            if (caso != "sin_corte")
                lineas.Add((idCorte, "ssh_disconnect", ArgumentosDestino));
            lineas.Sort((a, b) => a.Id.CompareTo(b.Id));
            Llegan([.. lineas]);
            HerramientasSsh h = new(_gestor, _opciones);
            if (caso == "corte_delante")
                _ = await Desconectar(idCorte);

            // El ssh_set_cwd, por su herramienta: registra su cambio y no lo fija (el shell falso no da el directorio validado).
            Exception? errorCwd = null;
            _ = await Llamar(idCwd, "ssh_set_cwd", argumentosCwd, async () => errorCwd = await Record.ExceptionAsync(() => h.FijarDirectorioAsync(textoCwd, "/srv/no_existe")).ConfigureAwait(false)).WaitAsync(EsperasPrueba.LimiteShell);
            _ = errorCwd.Should().NotBeNull("el ssh_set_cwd de delante no se fija");
            if (caso is "corte_detras" or "cwd_otro_texto")
                _ = await Desconectar(idCorte);

            // Act
            Exception? error = null;
            Task<CallToolResult> detras = Llamar(3, "ssh_exec", ArgumentosExec, async () => error = await Record.ExceptionAsync(() => h.EjecutarAsync(Destino, "true", esperarSegundos: 10)).ConfigureAwait(false));
            _ = await detras.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            if (isSigue)
                _ = error.Should().BeNull("tras el corte, el directorio de lo de detrás es el $HOME de la conexión nueva");
            else
                _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("del que dependía no se completó", caso);
        }

        // Sin llegada (HTTP, que no tiene orden de llegada): lo que entró antes de que ssh_disconnect cortara no se ata después; lo
        // que entra después del corte, sí.
        [Fact]
        public async Task SinLlegada_LoQueEntroAntesDelCorte_NoSeAta_YLoDeDespuesSi()
        {
            // Arrange
            DestinoDeLlamada antes = _gestor.Entrar(Destino);

            // Act
            _ = await _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino)).WaitAsync(EsperasPrueba.LimiteShell);
            Exception? error = Record.Exception(() =>
            {
                _ = _gestor.Atar(antes);
            });
            SesionShell despues = _gestor.Atar(_gestor.Entrar(Destino)).Sesion;

            // Assert
            ExigirCorte(error, MensajeCorte);
            _ = _gestor.ListarSesiones().Should().Equal([despues]);
            _ = Clave.Should().Be(despues.Destino.Clave);
        }
    }
}

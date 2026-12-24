using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SetCwd
{
    // ssh_set_cwd guarda el directorio en C# (lo usan los canales exec y E entra en él antes de cada comando del shell) solo
    // cuando la fijación (una petición '(( 1 ))' con el directorio como esperado) terminó con la marca de V: si no
    // llega al shell, no termina o V la rechaza, el directorio de trabajo de native_ssh no cambia y el error dice cuál sigue
    // siendo.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class HerramientasSetCwdTests : IAsyncLifetime
    {
        private const string Anterior = "/var/www/proyecto";
        private static readonly string RutaLarga = "/srv/larga/" + new string('x', 1100);
        private const string Destino = "ana@servidor:22";
        private const string Bloqueo = "bloqueo";
        // Fijación colgada cuya salida (el recuento de la cola anterior y su marca de inicio) el shell retiene hasta el Ctrl+C.
        private const string Retenido = "/srv/retenido_colgado";
        // Un secreto de otra sesión abierta: acaba en él la ruta que cita el servidor al validar un directorio.
        private const string SecretoDeOtra = "Secr3toDeOtraK9x7";
        private readonly FabricaFalsa _fabrica;
        private readonly OpcionesNativeSsh _opciones;
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;
        // Respuesta del shell a la fijación de la vuelta a $HOME (su esperado es el $HOME capturado): por defecto, el shell
        // sale (ShellPerdido).
        private RespuestaFalsa _respuestaVolverAHome = new(string.Empty, 0, ComportamientoFalsoEnum.Salir);

        public HerramientasSetCwdTests()
        {
            _fabrica = new(Guion);
            _opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, _opciones);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => _gestor.DisposeAsync().AsTask();

        private RespuestaFalsa Guion(string comando)
        {
            if (comando.Contains("pwd -P", StringComparison.Ordinal))
            {
                if (comando.Contains("/srv/validacion_colgada", StringComparison.Ordinal))
                    return new(string.Empty, 0, ComportamientoFalsoEnum.Colgado);

                if (comando.Contains("/srv/no_existe", StringComparison.Ordinal))
                    return new("Error: la ruta no existe: /srv/no_existe\n", 1);

                if (comando.Contains("/srv/enlace_ajeno", StringComparison.Ordinal))
                    return new($"Error: la ruta no existe: /srv/datos/{SecretoDeOtra}\n", 1);

                // Al validar, el shell empieza a retener su salida desde el envío siguiente (la fijación) hasta el Ctrl+C.
                if (comando.Contains(Retenido, StringComparison.Ordinal))
                {
                    _fabrica.Ultima!.CanalActual!.RetenerSalidaDesdeElSiguienteEnvioHastaCtrlC();
                    return MarcarDirectorio(comando, Retenido);
                }

                // Mientras el shell valida, otro comando que no termina entra en la cola: el export queda detrás.
                if (comando.Contains("/srv/en_cola", StringComparison.Ordinal))
                {
                    _ = _gestor.Ejecutar("servidor", Bloqueo, TimeSpan.FromMinutes(5));
                    return MarcarDirectorio(comando, "/srv/en_cola");
                }

                string directorio = comando.Contains("/srv/se_cae_tras_validar", StringComparison.Ordinal) ? "/srv/se_cae_tras_validar"
                    : comando.Contains("/srv/perdido", StringComparison.Ordinal) ? "/srv/perdido"
                    : comando.Contains("/srv/colgado", StringComparison.Ordinal) ? "/srv/colgado"
                    : comando.Contains("/srv/fuera", StringComparison.Ordinal) ? "/srv/fuera"
                    : comando.Contains("/srv/sin_paso", StringComparison.Ordinal) ? "/srv/sin_paso"
                    : comando.Contains("/srv/borrado", StringComparison.Ordinal) ? "/srv/borrado"
                    : comando.Contains("/srv/larga", StringComparison.Ordinal) ? RutaLarga
                    : Anterior;
                // Tras validar, el shell sale y ni se puede volver a abrir ni a conectar: la fijación no llega a enviarse.
                if (directorio == "/srv/se_cae_tras_validar")
                {
                    _fabrica.Ultima!.CaerAlAbrirShell();
                    _fabrica.ErrorAlConectar = new InvalidOperationException("sin red");
                    return MarcarDirectorio(comando, directorio) with { Comportamiento = ComportamientoFalsoEnum.ResponderYSalir };
                }

                return MarcarDirectorio(comando, directorio);
            }

            // La fijación es siempre '(( 1 ))': solo su directorio esperado dice cuál es. Las que V rechaza (el shell no queda
            // en el directorio, 993; no se puede atravesar, 994; ya no existe, 995) no ejecutan nada.
            return comando == ConexionFalsa.ComandoFijacion
                ? CanalFalso.DirectorioEnCurso switch
                {
                    "/srv/perdido" => new(string.Empty, 0, ComportamientoFalsoEnum.Salir),
                    "/srv/colgado" => new(string.Empty, 0, ComportamientoFalsoEnum.Colgado),
                    Retenido => new(string.Empty, 0, ComportamientoFalsoEnum.Colgado),
                    "/srv/fuera" => new(string.Empty, 0, CodigoInicio: MarcadorFin.CodigoFueraDelDirectorio),
                    "/srv/sin_paso" => new(string.Empty, 0, CodigoInicio: MarcadorFin.CodigoDirectorioSinPaso),
                    "/srv/borrado" => new(string.Empty, 0, CodigoInicio: MarcadorFin.CodigoDirectorioInexistente),
                    HomeCapturado => _respuestaVolverAHome,
                    _ => new(string.Empty, 0)
                }
                : comando == Bloqueo ? new(string.Empty, 0, ComportamientoFalsoEnum.Colgado) : new(string.Empty, 0);
        }

        // Como el script real: la ruta resuelta en base64 tras el marcador con el id de la petición.
        private static RespuestaFalsa MarcarDirectorio(string comando, string directorio)
        {
            const string Formato = "__NS_CWD_%s__ %s\\n' ";
            int posicion = comando.IndexOf(Formato, StringComparison.Ordinal) + Formato.Length;
            string id = comando[posicion..(posicion + 32)];
            return new($"__NS_CWD_{id}__ {Convert.ToBase64String(Encoding.UTF8.GetBytes(directorio))}\n", 0);
        }

        // El $HOME que captura el shell falso: el esperado de la vuelta a $HOME.
        private const string HomeCapturado = "/home/ana";

        private string? DirectorioDeLaSesion() => _gestor.ListarSesiones().Single().DirectorioTrabajo;

        // La fijación de ssh_set_cwd en 'directorio' (null: la vuelta a $HOME, sin directorio en su instantánea).
        private static bool IsFijacion(Peticion peticion, string? directorio) =>
            peticion.Comando == ConexionFalsa.ComandoFijacion && peticion.DirectorioAlEncolar == directorio;

        // Espera a que el shell esté ejecutando la fijación en 'directorio' (como mucho 10 s).
        private async Task EsperarFijacionEjecutandoAsync(string? directorio)
        {
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Estado == EstadoPeticionEnum.Ejecutando && IsFijacion(p, directorio)), TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"El shell no llegó a ejecutar la fijación en '{directorio ?? "$HOME"}'.");
            }
        }

        // La conexión cae entre la validación y el export: el export no llega al shell, así que nada cambió.
        [Fact]
        public async Task ConexionQueCaeEntreLaValidacionYElExport_NoCambiaElDirectorio()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.FijarDirectorioAsync("servidor", "/srv/se_cae_tras_validar"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith("La operación no se hizo: el comando no llegó a ejecutarse")
                .And.Contain($"El directorio de trabajo sigue siendo {Anterior}.").And.NotContain("puede haber pasado");
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
        }

        // El shell se pierde con la fijación ya enviada: no se sabe si llegó a ejecutarla, pero C# no cambió y el primer comando
        // del shell nuevo corre en el anterior (su envío lo lleva como esperado; el shell nuevo no recibe nada al
        // abrirse). El error no dice que no se envió.
        [Fact]
        public async Task ShellPerdidoConLaFijacionEnviada_NoCambiaElDirectorioYElShellNuevoCorreEnElAnterior()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.FijarDirectorioAsync("servidor", "/srv/perdido"))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = await _herramientas.EjecutarAsync("servidor", "hola").ComoComando();

            // Assert
            _ = error.Message.Should().Contain("estado: ShellPerdido").And.NotContain("no llegó a ejecutarse")
                .And.Contain($"El directorio de trabajo sigue siendo {Anterior}.")
                .And.NotContain("puede haber pasado");
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
            _ = _fabrica.Ultima!.ShellsAbiertos.Should().Be(2);
            _ = _fabrica.Ultima.CanalActual!.Capturas.Should().ContainSingle().Which.Should().NotContain("__NS_CWD");
            _ = _fabrica.Ultima.ComandosConDirectorio.Last().Should().Be($"[en {Anterior}]\nhola");
        }

        // Volver a $HOME con el shell perdido a mitad: el directorio sigue siendo el anterior.
        [Fact]
        public async Task VolverAHomeConElShellPerdido_NoOlvidaElDirectorio()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.FijarDirectorioAsync("servidor", ""))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("estado: ShellPerdido").And.Contain($"El directorio de trabajo sigue siendo {Anterior}");
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
        }

        // La fijación no termina (el token la cancela) con el shell vivo: C# no cambia y el error dice, con certeza, que el
        // directorio sigue siendo el anterior: en el shell no queda nada de la fijación, porque E entra en el directorio de
        // native_ssh antes de cada comando. Antes, con __NS_CWD en el shell, decía que el shell de ssh_exec podía haber
        // pasado ya al nuevo. Se cancela en cuanto la fijación está en el shell (no a los 500 ms: bajo carga, el bucle del shell
        // aún no la había sacado de la cola y la prueba veía otra cosa, una fijación que no llegó a enviarse).
        [Fact]
        public async Task FijacionCanceladaConElShellVivo_NoCambiaElDirectorioYDiceQueSigueSiendoElAnterior()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            using CancellationTokenSource cancelacion = new();
            Task<ResultadoDirectorioTrabajo> fijacion = _herramientas.FijarDirectorioAsync("servidor", "/srv/colgado", cancelacion.Token);
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.Ultima!.Fijaciones("/srv/colgado") == 1);

            // Act
            await cancelacion.CancelAsync();
            OperationCanceledException error = (await FluentActions.Awaiting(() => fijacion)
                .Should().ThrowAsync<OperationCanceledException>()).Which;

            // Assert
            _ = error.Message.Should().EndWith($"El directorio de trabajo sigue siendo {Anterior}.").And.NotContain("puede haber pasado");
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
            _ = _fabrica.Ultima!.Fijaciones("/srv/colgado").Should().Be(1, "la fijación llegó al shell antes de cancelarse");
        }

        // La validación no termina (el token la cancela): va en un subshell, así que nada cambió, y el error lo dice.
        [Fact]
        public async Task ValidacionCancelada_DiceQueElDirectorioNoCambio()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            using CancellationTokenSource cancelacion = new(TimeSpan.FromMilliseconds(500));

            // Act
            OperationCanceledException error = (await FluentActions.Awaiting(() => _herramientas.FijarDirectorioAsync("servidor", "/srv/validacion_colgada", cancelacion.Token))
                .Should().ThrowAsync<OperationCanceledException>()).Which;

            // Assert
            _ = error.Message.Should().EndWith($"El directorio de trabajo sigue siendo {Anterior}.");
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
        }

        // V rechaza la fijación (el shell no quedó en el directorio, 993; no se puede atravesar, 994; ya no existe, 995): no se
        // ejecutó nada, C# no cambia y el error es el propio de ssh_set_cwd: no se ha cambiado, la causa, lo que sigue y que los
        // comandos siguientes se ejecutan en él (antes era el de un comando: «El comando NO se ejecutó» y «nada que dependa del
        // directorio de trabajo se ejecutará en este shell», falso aquí). Con el 993, además, ssh_reset_shell.
        [Theory]
        [InlineData("/srv/fuera")]
        [InlineData("/srv/sin_paso")]
        [InlineData("/srv/borrado")]
        public async Task FijacionQueVRechaza_NoCambiaElDirectorioYDiceLaCausa(string directorio)
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            string causa = directorio switch
            {
                "/srv/fuera" => "el shell no quedó en /srv/fuera aunque existe y se puede atravesar. No se sabe por qué; p. ej. un comando anterior desactivó o sustituyó 'cd' ('enable -n cd', con un 'cd' externo como el /usr/bin/cd de la familia Red Hat).",
                "/srv/sin_paso" => "/srv/sin_paso existe, pero el shell no puede entrar en él (no es un directorio, o falta el permiso de paso): cambió después de validarlo.",
                _ => "/srv/borrado ya no existe en el servidor, o no se puede llegar hasta él (falta el permiso de paso en un directorio de encima): cambió después de validarlo.",
            };
            string remedio = directorio == "/srv/fuera" ? " Para cambiarlo, usa ssh_reset_shell (abre un shell nuevo y cierra el anterior con lo que dejó) y repite ssh_set_cwd." : string.Empty;

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.FijarDirectorioAsync("servidor", directorio))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"No se ha cambiado el directorio de trabajo: {causa} El directorio de trabajo sigue siendo {Anterior}. Los comandos siguientes se ejecutan en él.{remedio}");
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
            _ = _fabrica.Ultima!.Fijaciones(directorio).Should().Be(1);
        }

        // Un directorio resuelto que supera el máximo que la sesión puede reexportar se rechaza antes del export: ni el
        // shell ni C# cambian.
        [Fact]
        public async Task DirectorioDemasiadoLargo_SeRechazaSinExportarlo()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.FijarDirectorioAsync("servidor", "/srv/larga"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"La ruta del directorio de trabajo supera 1024 bytes. El directorio de trabajo sigue siendo {Anterior}.");
            _ = _fabrica.Ultima!.Fijaciones(RutaLarga).Should().Be(0, "no se envía la fijación");
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
        }

        // ssh_disconnect a mitad de la fijación (que no termina): la sesión ya no existe y la próxima conexión empieza en $HOME.
        // El error lo dice; no afirma que el directorio siga siendo el anterior ni propone ssh_reset_shell.
        [Fact]
        public async Task DisconnectDuranteLaFijacion_DiceQueLaSesionSeCerroYLaProximaEmpiezaEnHome()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            Task<ResultadoDirectorioTrabajo> fijar = _herramientas.FijarDirectorioAsync("servidor", "/srv/colgado");
            await EsperarFijacionEjecutandoAsync("/srv/colgado");

            // Act
            _ = await _herramientas.DesconectarAsync("servidor");
            NativeSshException error = (await FluentActions.Awaiting(() => fijar).Should().ThrowAsync<NativeSshException>()).Which;
            bool hasSesionTrasElError = _gestor.ListarSesiones().Length > 0;
            _ = await _herramientas.EjecutarAsync("servidor", "hola").ComoComando();

            // Assert
            _ = error.Message.Should().EndWith($"La sesión con {Destino} se cerró mientras tanto (ssh_disconnect) y con ella se olvidó el directorio de trabajo: la próxima herramienta abrirá una conexión nueva en $HOME (~).")
                .And.NotContain("sigue siendo").And.NotContain("ssh_reset_shell");
            _ = hasSesionTrasElError.Should().BeFalse();
            _ = DirectorioDeLaSesion().Should().BeNull();
        }

        // Lo mismo al volver a $HOME.
        [Fact]
        public async Task DisconnectAlVolverAHome_DiceQueLaSesionSeCerroYLaProximaEmpiezaEnHome()
        {
            // Arrange
            _respuestaVolverAHome = new(string.Empty, 0, ComportamientoFalsoEnum.Colgado);
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            Task<ResultadoDirectorioTrabajo> fijar = _herramientas.FijarDirectorioAsync("servidor", "");
            await EsperarFijacionEjecutandoAsync(null);

            // Act
            _ = await _herramientas.DesconectarAsync("servidor");
            NativeSshException error = (await FluentActions.Awaiting(() => fijar).Should().ThrowAsync<NativeSshException>()).Which;
            _ = await _herramientas.EjecutarAsync("servidor", "hola").ComoComando();

            // Assert
            _ = error.Message.Should().EndWith($"La sesión con {Destino} se cerró mientras tanto (ssh_disconnect) y con ella se olvidó el directorio de trabajo: la próxima herramienta abrirá una conexión nueva en $HOME (~).")
                .And.NotContain("sigue siendo").And.NotContain("ssh_reset_shell");
            _ = DirectorioDeLaSesion().Should().BeNull();
        }

        // Volver a $HOME falla en el shell (V dice que el shell no quedó en el $HOME capturado, p. ej. con 'cd' desactivado):
        // C# no olvida el directorio y el error dice cuál sigue siendo. Antes la causa era
        // __NS_CWD de solo lectura, que ya no existe.
        [Fact]
        public async Task VolverAHomeQueFalla_NoOlvidaElDirectorio()
        {
            // Arrange
            _respuestaVolverAHome = new(string.Empty, 0, CodigoInicio: MarcadorFin.CodigoFueraDelDirectorio);
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.FijarDirectorioAsync("servidor", ""))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith($"No se ha cambiado el directorio de trabajo: el shell no quedó en $HOME («{HomeCapturado}»)")
                .And.EndWith($"El directorio de trabajo sigue siendo {Anterior}. Los comandos siguientes se ejecutan en él. Para cambiarlo, usa ssh_reset_shell (abre un shell nuevo y cierra el anterior con lo que dejó) y repite ssh_set_cwd.");
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
            _ = _fabrica.Ultima!.Fijaciones(HomeCapturado).Should().Be(1, "la vuelta es la fijación en el $HOME capturado");
        }

        // La validación falla (la ruta no existe): el error dice también qué directorio sigue.
        [Fact]
        public async Task ValidacionQueFalla_DiceQueElDirectorioSigueSiendoElAnterior()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.FijarDirectorioAsync("servidor", "/srv/no_existe"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"Error: la ruta no existe: /srv/no_existe. El directorio de trabajo sigue siendo {Anterior}.");
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
        }

        // La ruta que cita el servidor acaba en un secreto de otra sesión abierta: en su lugar sale la marca, que cierra la cita
        // (ConPunto no le pega un punto), y la frase siguiente sigue entera. Por la frontera de las respuestas, como lo ve el
        // modelo.
        [Fact]
        public async Task ValidacionQueFalla_RutaQueAcabaEnUnSecretoDeOtraSesion_AcabaEnLaMarcaSinPunto()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            _ = _gestor.ObtenerSesion("ana@otro").Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoDeOtra)).Should().NotBeNull();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => FiltroPrueba.PorElFiltro(async () =>
                {
                    _ = await _herramientas.FijarDirectorioAsync("servidor", "/srv/enlace_ajeno");
                    return new CallToolResult();
                }))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"Error: la ruta no existe: /srv/datos/{FiltroPrueba.Marca} El directorio de trabajo sigue siendo {Anterior}. {FiltroPrueba.AvisoMarca}");
            _ = _gestor.ObtenerSesion("servidor").DirectorioTrabajo.Should().Be(Anterior);
        }

        // El export vence en la cola, detrás de otro comando: no llegó a enviarse al shell, así que nada cambió y el error lo
        // dice con certeza, sin «puede haber pasado».
        [Fact]
        public async Task ExportQueVenceEnLaCola_DiceQueNoSeEnvioYQueSigueEnElAnterior()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            HerramientasSsh herramientas = new(_gestor, _opciones) { TimeoutForzado = TimeSpan.FromSeconds(1) };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync("servidor", "/srv/en_cola"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("(estado: TiempoAgotado)")
                .And.EndWith($"El comando no llegó a enviarse al shell: el directorio de trabajo sigue siendo {Anterior}.")
                .And.NotContain("puede haber pasado");
            _ = _fabrica.Ultima!.Fijaciones("/srv/en_cola").Should().Be(0, "la fijación no llegó al shell");
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
        }

        // Lo mismo si el token cancela el export mientras espera en la cola.
        [Fact]
        public async Task ExportCanceladoEnLaCola_DiceQueNoSeEnvioYQueSigueEnElAnterior()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            using CancellationTokenSource cancelacion = new(TimeSpan.FromMilliseconds(500));

            // Act
            OperationCanceledException error = (await FluentActions.Awaiting(() => _herramientas.FijarDirectorioAsync("servidor", "/srv/en_cola", cancelacion.Token))
                .Should().ThrowAsync<OperationCanceledException>()).Which;

            // Assert
            _ = error.Message.Should().EndWith($"El comando no llegó a enviarse al shell: el directorio de trabajo sigue siendo {Anterior}.")
                .And.NotContain("puede haber pasado");
            _ = _fabrica.Ultima!.Fijaciones("/srv/en_cola").Should().Be(0, "la fijación no llegó al shell");
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
        }

        // Otra llamada cambia el directorio de trabajo mientras la fijación de esta no termina (el token la cancela): el error
        // dice cuál es ahora, no que sigue el anterior. Ya no dice que el shell de ssh_exec puede estar en el de esta llamada:
        // E entra en el de native_ssh antes de cada comando.
        [Fact]
        public async Task OtraLlamadaCambiaElDirectorioMientrasLaFijacionNoTermina_DiceCualEsAhora()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            using CancellationTokenSource cancelacion = new();
            Task<ResultadoDirectorioTrabajo> fijar = _herramientas.FijarDirectorioAsync("servidor", "/srv/colgado", cancelacion.Token);
            await EsperarFijacionEjecutandoAsync("/srv/colgado");
            _gestor.ObtenerSesion("servidor").FijarDirectorio("/srv/otro");

            // Act
            await cancelacion.CancelAsync();
            OperationCanceledException error = (await FluentActions.Awaiting(() => fijar).Should().ThrowAsync<OperationCanceledException>()).Which;

            // Assert
            _ = error.Message.Should().EndWith("Mientras tanto otra llamada cambió el directorio de trabajo: ahora es /srv/otro.")
                .And.NotContain("sigue siendo").And.NotContain("puede haber pasado");
            _ = DirectorioDeLaSesion().Should().Be("/srv/otro");
        }

        // Qué dice la consecuencia según lo que pasó con la sesión y el directorio entre medias.
        [Fact]
        public async Task ConsecuenciaCwd_SesionCerradaYOtraAbierta_DiceElDirectorioDeLaNueva()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            SesionShell primera = _gestor.ListarSesiones().Single();
            _ = await _herramientas.DesconectarAsync("servidor");
            _gestor.ObtenerSesion("servidor").FijarDirectorio(null);

            // Act
            string consecuencia = _herramientas.ConsecuenciaCwd(Destino, primera, Anterior);

            // Assert
            _ = consecuencia.Should().Be($"La sesión con {Destino} se cerró mientras tanto (ssh_disconnect) y ya se abrió otra: el directorio de trabajo es $HOME (~), el de esa sesión nueva.");
        }

        [Fact]
        public async Task ConsecuenciaCwd_SinCambiosYSinPeticion_DiceQueSigueElAnterior()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            SesionShell sesion = _gestor.ListarSesiones().Single();

            // Act
            string mismaSesion = _herramientas.ConsecuenciaCwd(Destino, sesion, Anterior);
            string sinSesionAlEmpezar = _herramientas.ConsecuenciaCwd(Destino, null, Anterior);
            string otraLlamada = _herramientas.ConsecuenciaCwd(Destino, sesion, "/srv/antes");

            // Assert
            _ = mismaSesion.Should().Be($"El directorio de trabajo sigue siendo {Anterior}.");
            _ = sinSesionAlEmpezar.Should().Be(mismaSesion);
            _ = otraLlamada.Should().Be($"Mientras tanto otra llamada cambió el directorio de trabajo: ahora es {Anterior}.");
        }

        // ssh_cancel de la fijación ya en ejecución (no en la cola): no dice «no llegó a enviarse» (sí llegó),
        // y la consecuencia es cierta: el directorio sigue siendo el anterior (en el shell no queda nada de ella). Antes,
        // con __NS_CWD en el shell, era la incierta («puede haber pasado ya»).
        [Fact]
        public async Task FijacionCanceladaConSshCancelEnEjecucion_DiceQueSigueSiendoElAnteriorSinNegarQueSeEnvio()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            Task<ResultadoDirectorioTrabajo> fijar = _herramientas.FijarDirectorioAsync("servidor", "/srv/colgado");
            await EsperarFijacionEjecutandoAsync("/srv/colgado");
            Peticion export = _gestor.ListarPeticiones().Single(p => IsFijacion(p, "/srv/colgado"));

            // Act
            _ = await _herramientas.CancelarAsync(export.IdTexto);
            NativeSshException error = (await FluentActions.Awaiting(() => fijar).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("(estado: Cancelado;")
                .And.EndWith($"El directorio de trabajo sigue siendo {Anterior}.")
                .And.NotContain("no llegó a enviarse").And.NotContain("puede haber pasado");
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
        }

        // La misma cancelación cuando el shell aún no ha dado nada del envío de la fijación: el recuento de lo tecleado que
        // descartó la cola del envío anterior (__NSN_<id anterior>_<n>__) y la marca de inicio de la fijación (__NSS_<id>__)
        // llegan después del Ctrl+C. Son del protocolo: no pasan a la salida de la petición ni al error como «Salida del
        // script», que antes los traía porque la recuperación ya no esperaba ese recuento ni quitaba esa marca.
        [Fact]
        public async Task FijacionCanceladaAntesDeQueLleguenSusMarcas_LaSalidaNoLlevaLineasDelProtocolo()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            Task<ResultadoDirectorioTrabajo> fijar = _herramientas.FijarDirectorioAsync("servidor", Retenido);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => IsFijacion(p, Retenido) && p.IsComandoEnviado), TimeSpan.FromSeconds(10));
            Peticion fijacion = _gestor.ListarPeticiones().Single(p => IsFijacion(p, Retenido));
            CanalFalso canal = _fabrica.Ultima!.CanalActual!;

            // Act
            _ = await _herramientas.CancelarAsync(fijacion.IdTexto);
            NativeSshException error = (await FluentActions.Awaiting(() => fijar).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = canal.EmisionesRetenidas.Should().BeGreaterThan(0, "el recuento y la marca de inicio tienen que llegar tras el Ctrl+C");
            _ = error.Message.Should().Contain("(estado: Cancelado;")
                .And.EndWith($"El directorio de trabajo sigue siendo {Anterior}.")
                .And.NotContain("__NS").And.NotContain("Salida del script");
            _ = EsperasPrueba.TextoSalida(fijacion).Should().BeEmpty();
            _ = DirectorioDeLaSesion().Should().Be(Anterior);
        }

        // Petición de la fijación hecha a mano, ya terminada: 'isEnviado' dice si el comando llegó a escribirse en el shell.
        private static Peticion PeticionExport(EstadoPeticionEnum estado, string? aviso, bool isEnviado, bool isEmpezada = true)
        {
            _ = DestinoSsh.TryParse(Destino, "ana", out DestinoSsh destino);
            Peticion peticion = new(destino, ConexionFalsa.ComandoFijacion, TimeSpan.FromSeconds(10), 1024, TimeProvider.System);
            if (isEmpezada)
                _ = peticion.TryMarcarEjecutando();
            if (isEnviado)
                peticion.MarcarComandoEnviado();
            _ = peticion.TryFinalizar(estado, -1, aviso);
            return peticion;
        }

        // Con las señales de Sesion/ (Peticion.IsComandoEnviado, integración de las líneas A y E): un export que terminó
        // sin llegar al shell no pudo cambiar su directorio, aunque ya hubiera empezado (se estaba abriendo el shell) o el
        // error fuera interno; antes la consecuencia era la incierta («puede haber pasado ya»).
        [Theory]
        [InlineData(EstadoPeticionEnum.Cancelado)]
        [InlineData(EstadoPeticionEnum.TiempoAgotado)]
        public async Task ConsecuenciaCwd_InterrumpidoSinEnviarTrasEmpezar_DiceConCertezaQueNoSeEnvio(EstadoPeticionEnum estado)
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            SesionShell sesion = _gestor.ListarSesiones().Single();
            Peticion export = PeticionExport(estado, "Se canceló mientras se abría el shell: el comando no llegó a enviarse.", isEnviado: false);

            // Act
            string consecuencia = _herramientas.ConsecuenciaCwd(Destino, sesion, Anterior, export);

            // Assert
            _ = consecuencia.Should().Be($"El comando no llegó a enviarse al shell: el directorio de trabajo sigue siendo {Anterior}.");
        }

        // Sin empezar (en la cola, o esperando su turno para entrar en ella) dice lo mismo que con la orden ya tomada: que no
        // llegó a enviarse al shell, cierto en todos los casos (antes, «seguía en la cola», también de la que nunca entró en ella,
        // y después «(no llegó a entrar en el shell)», que repetía «no llegó a» sin decirle al modelo nada distinto).
        [Fact]
        public async Task ConsecuenciaCwd_CanceladoSinEmpezarSinEnviar_DiceQueNoLlegoAEnviarseAlShell()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            SesionShell sesion = _gestor.ListarSesiones().Single();
            Peticion export = PeticionExport(EstadoPeticionEnum.Cancelado, "Cancelada antes de empezar.", isEnviado: false, isEmpezada: false);

            // Act
            string consecuencia = _herramientas.ConsecuenciaCwd(Destino, sesion, Anterior, export);

            // Assert
            _ = consecuencia.Should().Be($"El comando no llegó a enviarse al shell: el directorio de trabajo sigue siendo {Anterior}.");
        }

        // Error interno antes de enviar el comando: nada llegó al shell (antes, el literal «Error interno:» lo hacía incierto).
        [Fact]
        public async Task ConsecuenciaCwd_ErrorInternoSinEnviar_DiceQueSigueElAnterior()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            SesionShell sesion = _gestor.ListarSesiones().Single();
            Peticion export = PeticionExport(EstadoPeticionEnum.Error, "Error interno: fallo inesperado", isEnviado: false);

            // Act
            string consecuencia = _herramientas.ConsecuenciaCwd(Destino, sesion, Anterior, export);

            // Assert
            _ = consecuencia.Should().Be($"El directorio de trabajo sigue siendo {Anterior}.");
        }

        // Con el comando ya enviado, interrumpido o con un error interno, el directorio sigue siendo el anterior: la fijación no
        // deja nada en el shell (E entra en el de native_ssh antes de cada comando). Antes, con el export de __NS_CWD, el
        // shell podía haber pasado ya al nuevo y el texto lo decía.
        [Theory]
        [InlineData(EstadoPeticionEnum.Cancelado, "Cancelado por ssh_cancel.")]
        [InlineData(EstadoPeticionEnum.TiempoAgotado, "Tiempo agotado.")]
        [InlineData(EstadoPeticionEnum.Error, "Error interno: fallo inesperado")]
        [InlineData(EstadoPeticionEnum.Error, "Fallo sin prefijo")]
        public async Task ConsecuenciaCwd_InterrumpidoTrasEnviar_DiceQueSigueElAnterior(EstadoPeticionEnum estado, string aviso)
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", Anterior);
            SesionShell sesion = _gestor.ListarSesiones().Single();
            Peticion export = PeticionExport(estado, aviso, isEnviado: true);

            // Act
            string consecuencia = _herramientas.ConsecuenciaCwd(Destino, sesion, Anterior, export);

            // Assert
            _ = consecuencia.Should().Be($"El directorio de trabajo sigue siendo {Anterior}.");
        }

        // El único punto que decide si el comando llegó al shell para los errores de las herramientas que van por él: una
        // petición en Error sin el comando enviado (también con un error interno); con él enviado, no.
        [Theory]
        [InlineData(EstadoPeticionEnum.Error, "Error interno: fallo inesperado", false, true)]
        [InlineData(EstadoPeticionEnum.Error, "El shell de ana@servidor:22 se cerró durante la inicialización.", false, true)]
        [InlineData(EstadoPeticionEnum.Error, "Fallo sin prefijo", true, false)]
        [InlineData(EstadoPeticionEnum.Error, "Error interno: fallo inesperado", true, false)]
        [InlineData(EstadoPeticionEnum.Cancelado, "Cancelada antes de empezar.", false, false)]
        [InlineData(EstadoPeticionEnum.ShellPerdido, "No se pudo enviar el comando.", false, false)]
        public void IsNoEnviadaAlShell_SoloErrorSinElComandoEnviado(EstadoPeticionEnum estado, string aviso, bool isEnviado, bool isEsperado)
        {
            // Arrange
            Peticion peticion = PeticionExport(estado, aviso, isEnviado);

            // Act
            bool isNoEnviada = HerramientasSsh.IsNoEnviadaAlShell(peticion);

            // Assert
            _ = isNoEnviada.Should().Be(isEsperado);
        }

        // Interrumpida y terminada sin el comando enviado: no se ejecutó nada, con certeza (escrituras y ssh_set_cwd lo
        // afirman). ShellPerdido sin la señal no cuenta, porque la escritura del comando pudo quedarse a medias;
        // tampoco una petición aún en ejecución (la sesión puede enviarlo todavía), ni una con
        // el comando enviado.
        [Theory]
        [InlineData(EstadoPeticionEnum.Cancelado, false, true, true)]
        [InlineData(EstadoPeticionEnum.TiempoAgotado, false, true, true)]
        [InlineData(EstadoPeticionEnum.Cancelado, false, false, true)]
        [InlineData(EstadoPeticionEnum.ShellPerdido, false, true, false)]
        [InlineData(EstadoPeticionEnum.Error, false, true, false)]
        [InlineData(EstadoPeticionEnum.Cancelado, true, true, false)]
        [InlineData(EstadoPeticionEnum.TiempoAgotado, true, true, false)]
        public void IsInterrumpidaSinEnviar_SoloCanceladaOVencidaYTerminadaSinElComandoEnviado(EstadoPeticionEnum estado, bool isEnviado, bool isEmpezada, bool isEsperado)
        {
            // Arrange
            Peticion peticion = PeticionExport(estado, "aviso", isEnviado, isEmpezada);

            // Act
            bool isInterrumpida = HerramientasSsh.IsInterrumpidaSinEnviar(peticion);

            // Assert
            _ = isInterrumpida.Should().Be(isEsperado);
        }

        [Fact]
        public void IsInterrumpidaSinEnviar_EnEjecucionConLaCancelacionPedida_NoCuenta()
        {
            // Arrange
            _ = DestinoSsh.TryParse(Destino, "ana", out DestinoSsh destino);
            Peticion peticion = new(destino, ConexionFalsa.ComandoFijacion, TimeSpan.FromSeconds(10), 1024, TimeProvider.System);
            _ = peticion.TryMarcarEjecutando();
            _ = peticion.SolicitarCancelacion();

            // Act
            bool isInterrumpida = HerramientasSsh.IsInterrumpidaSinEnviar(peticion);

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Ejecutando);
            _ = isInterrumpida.Should().BeFalse();
        }

        // ssh_disconnect entre la comprobación de que la sesión de la llamada sigue siendo la del destino y la fijación: el
        // directorio quedaría en una sesión ya cerrada, así que la respuesta no dice que se fijó.
        [Fact]
        public async Task SesionCerradaEntreLaComprobacionYLaFijacion_NoDiceQueSeFijo()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "true").ComoComando();
            HerramientasSsh conCierre = new(_gestor, _opciones) { TrasComprobarSesionSetCwdPrueba = () => _ = Task.Run(() => _herramientas.DesconectarAsync("servidor")).GetAwaiter().GetResult() };

            // Act
            Exception? error = await Record.ExceptionAsync(() => conCierre.FijarDirectorioAsync("servidor", Anterior));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha fijado el directorio de trabajo.");
        }
    }
}

using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;
using NativeSsh.Transporte;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // El tapado de los secretos de ssh_input acaba en ssh_disconnect: lo que el servidor devolvió antes sigue tapado (se tapó
    // al escribirse o al componerse) y, después, ssh_output, ssh_cancel y ssh_status de las peticiones de esa sesión dan su
    // bloque de control y su resultado (antes, cada bloque entero salía como la marca durante los 30 min que se conservan).
    // Las respuestas pasan por el filtro de las llamadas (FiltroTapado), como en el binario. Además, con un secreto en la
    // sesión: un fallo interno al procesar la salida del shell no se da por la caída del canal; un secreto de 4 bytes justos
    // se tapa en otra orden; la vista previa de guardarSalida con una línea cortada por el tope de 1 MiB no deja un trozo; y
    // la salida de las peticiones internas de una sesión no queda en memoria tras ssh_disconnect.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class SecretoTrasDesconectarTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Marca = "[native_ssh: secreto oculto]";

        private readonly SshdPropio _sshd = new(string.Empty);
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
            _sshd.Dispose();
        }

        private HerramientasSsh Herramientas(ILoggerFactory? logs = null)
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, logs ?? NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        // Todos los registros de las sesiones van al mismo LoggerPrueba.
        private sealed class LogsEnUno(LoggerPrueba registro) : ILoggerFactory
        {
            public ILogger CreateLogger(string categoryName) => registro;

            public void AddProvider(ILoggerProvider provider)
            {
            }

            public void Dispose()
            {
            }
        }

        // Como la llama el SDK: dentro del filtro de las llamadas, que tapa con las sesiones que la llamada toca.
        private static async Task<CallToolResult> PorElFiltro(Func<Task<CallToolResult>> llamada) =>
            await FiltroTapado.Filtro(async (_, _) => await llamada())(null!, CancellationToken.None);

        private async Task GuardarEnPwAsync(HerramientasSsh herramientas, string destino, string secreto)
        {
            ResultadoComando lectura = await herramientas.EjecutarAsync(destino, "read -r PW; echo \"leida:${#PW}\"", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, lectura.Id);
            ResultadoComando entrada = await herramientas.EnviarEntradaAsync(lectura.Id, secreto, esperarSegundos: 10, secreto: true).ComoComando();
            _ = entrada.Estado.Should().Be(EstadoPeticionEnum.Completado, entrada.Salida);
        }

        private static CallToolResult ComoJson<T>(T valor) =>
            new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(valor, ContextoJsonNativeSsh.OpcionesHerramientas) }] };

        private static string TextoDe(CallToolResult resultado) =>
            string.Join("\n", resultado.Content.OfType<TextContentBlock>().Select(b => b.Text));

        [Fact]
        public async Task TrasDesconectar_SshOutputYSshCancel_DanSuControlYSuSalida()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarEnPwAsync(herramientas, destino, "Desconexion-8b1f");
            ResultadoComando comando = await herramientas.EjecutarAsync(destino, "echo visible-tras", esperarSegundos: 10).ComoComando();
            _ = (await herramientas.DesconectarAsync(destino).WaitAsync(EsperasPrueba.LimiteShell)).IsHecho.Should().BeTrue();

            // Act
            CallToolResult leida = await PorElFiltro(() => herramientas.LeerSalidaAsync(comando.Id, 0));
            CallToolResult cancelada = await PorElFiltro(() => herramientas.CancelarAsync(comando.Id));
            salida.WriteLine($"ssh_output: {string.Join(" | ", leida.Content.OfType<TextContentBlock>().Select(b => b.Text))}");

            // Assert: Decodificar exige los dos bloques, el primero el JSON de control.
            ResultadoComando salidaLeida = ResultadoDosBloques.Decodificar(leida);
            ResultadoComando salidaCancelada = ResultadoDosBloques.Decodificar(cancelada);
            _ = salidaLeida.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = salidaLeida.Salida.Should().Be("visible-tras\n");
            _ = salidaCancelada.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = salidaCancelada.Salida.Should().Be("visible-tras\n");
        }

        // ssh_status tras ssh_disconnect: su JSON entero, con las peticiones de la sesión cerrada.
        [Fact]
        public async Task TrasDesconectar_SshStatus_DaSuJson()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarEnPwAsync(herramientas, destino, "Estado-2a9c");
            ResultadoComando comando = await herramientas.EjecutarAsync(destino, "echo para-estado", esperarSegundos: 10).ComoComando();
            _ = (await herramientas.DesconectarAsync(destino).WaitAsync(EsperasPrueba.LimiteShell)).IsHecho.Should().BeTrue();

            // Act
            CallToolResult estado = await PorElFiltro(() => Task.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(herramientas.Estado(), ContextoJsonNativeSsh.OpcionesHerramientas) }] }));

            // Assert
            string texto = estado.Content.OfType<TextContentBlock>().Single().Text;
            _ = texto.Should().StartWith("{").And.Contain(comando.Id);
        }

        // El aviso final de una petición que cita lo que dio el servidor (aquí, un directorio con el secreto, como los de
        // SesionShell.COLA) se tapa al guardarlo: la respuesta lleva el aviso de la marca y, tras ssh_disconnect, sigue tapado
        // (y con el aviso: lo enseña igual).
        [Fact]
        public async Task AvisoFinalConElSecreto_SeTapaAlGuardarlo_YSigueTapadoTrasDesconectar()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            const string Secreto = "AvisoFinal-Kd7Lq2Wm";
            await GuardarEnPwAsync(herramientas, destino, Secreto);
            ResultadoComando comando = await herramientas.EjecutarAsync(destino, "sleep 30", esperarSegundos: 0).ComoComando();
            _ = _gestor!.BuscarPeticion(comando.Id).TryFinalizar(EstadoPeticionEnum.Error, -1, $"El directorio de trabajo /srv/{Secreto} ya no existe.");

            // Act
            ResultadoComando antes = ResultadoDosBloques.Decodificar(await PorElFiltro(() => herramientas.LeerSalidaAsync(comando.Id, 0)));
            _ = (await herramientas.DesconectarAsync(destino).WaitAsync(EsperasPrueba.LimiteShell)).IsHecho.Should().BeTrue();
            ResultadoComando despues = ResultadoDosBloques.Decodificar(await PorElFiltro(() => herramientas.LeerSalidaAsync(comando.Id, 0)));
            salida.WriteLine($"antes: {antes.Aviso}| después: {despues.Aviso}");

            // Assert
            _ = antes.Aviso.Should().Contain($"/srv/{Marca} ya no existe");
            _ = despues.Aviso.Should().Contain($"/srv/{Marca} ya no existe").And.NotContain(Secreto);
            _ = FiltroPrueba.Veces(antes.Aviso ?? string.Empty, FiltroPrueba.AvisoMarca).Should().Be(1);
            _ = FiltroPrueba.Veces(despues.Aviso ?? string.Empty, FiltroPrueba.AvisoMarca).Should().Be(1);
        }

        // Lo que el servidor devolvió antes de ssh_disconnect sigue tapado después: la salida de un comando (se tapó al
        // escribirse) y la vista previa de guardarSalida (al componerse), con el secreto que compone el propio servidor.
        [Fact]
        public async Task TrasDesconectar_LoQueElServidorDevolvioAntes_SigueTapado()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            const string Secreto = "AntesDelCierre-6d3e";
            await GuardarEnPwAsync(herramientas, destino, Secreto);
            string imprimir = $"printf 'linea-%s%s\\n' '{Secreto[..7]}' '{Secreto[7..]}'";
            ResultadoComando comando = await herramientas.EjecutarAsync(destino, imprimir, esperarSegundos: 10).ComoComando();
            ResultadoComando guardado = await herramientas.EjecutarAsync(destino, imprimir, esperarSegundos: 10, guardarSalida: true).ComoComando();
            _ = guardado.Salida.Should().Contain(Marca, "la vista previa se tapó antes del cierre");
            _ = (await herramientas.DesconectarAsync(destino).WaitAsync(EsperasPrueba.LimiteShell)).IsHecho.Should().BeTrue();

            // Act
            ResultadoComando salidaComando = ResultadoDosBloques.Decodificar(await PorElFiltro(() => herramientas.LeerSalidaAsync(comando.Id, 0)));
            ResultadoComando salidaGuardado = ResultadoDosBloques.Decodificar(await PorElFiltro(() => herramientas.LeerSalidaAsync(guardado.Id, 0)));
            salida.WriteLine($"comando: {salidaComando.Salida}| guardado: {salidaGuardado.Salida}");

            // Assert
            _ = salidaComando.Salida.Should().Be($"linea-{Marca}\n");
            _ = salidaGuardado.Salida.Should().Contain($"linea-{Marca}").And.NotContain(Secreto);
        }

        // Un fallo interno al procesar la salida del shell (aquí, forzado en la consulta de los secretos de la sesión) no se da
        // por un 'exit' ni por un cierre desde el servidor: la respuesta dice que fue de native_ssh, y se registra como error.
        [Fact]
        public async Task FalloInternoAlProcesarLaSalida_NoSeDaPorLaCaidaDelCanal()
        {
            // Arrange
            using LoggerPrueba registro = new();
            HerramientasSsh herramientas = Herramientas(new LogsEnUno(registro));
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarEnPwAsync(herramientas, destino, "BombaInterna-2c7d");
            SesionShell sesion = _gestor!.ListarSesiones().Single();
            sesion.Secretos.ConsultaPrueba = GanchoSecretos.UnaDeCualquiera("maxbytes", () => throw new InvalidOperationException("fallo interno de prueba"));

            // Act
            ResultadoComando resultado = await herramientas.EjecutarAsync(destino, "echo hola-bomba", esperarSegundos: 20).ComoComando();
            salida.WriteLine($"estado: {resultado.Estado}; aviso: {resultado.Aviso}");

            // Assert
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.ShellPerdido);
            _ = resultado.Aviso.Should().NotContain("exit o cierre desde el servidor").And.Contain("fallo interno");
            _ = registro.Entradas.Where(e => e.Evento == 121).Should().ContainSingle()
                .Which.Should().Match<EntradaLog>(e => e.Nivel == LogLevel.Error && e.Mensaje.Contains(destino, StringComparison.Ordinal));
        }

        // El mínimo de los secretos de la sesión es de 4 bytes justos: uno de 4 se tapa también en la salida de otra orden
        // (uno de 3 no: SecretoEnLaSesionTests).
        [Fact]
        public async Task SecretoDeCuatroBytes_SeTapaEnOtraOrden()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarEnPwAsync(herramientas, destino, "q7Zx");

            // Act
            ResultadoComando otra = await herramientas.EjecutarAsync(destino, "printf '%s%s\\n' 'q7' 'Zx'", esperarSegundos: 10).ComoComando();

            // Assert
            _ = otra.Salida.Should().Be(Marca + "\n");
        }

        // guardarSalida con una barra de progreso ('\r') que cruza el tope de 1 MiB con que el servidor lee la vista previa, y el
        // secreto justo en el corte: la vista previa no deja su principio a la vista.
        [Fact]
        public async Task VistaPreviaCortadaPorElTopeDeLectura_NoDejaUnTrozoDelSecreto()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            const string Secreto = "Secreto32Bytes_0123456789abcdef!";
            await GuardarEnPwAsync(herramientas, destino, Secreto);
            // 1048546 bytes de barra y, a partir de ahí, '\r' y el secreto: el tope de 1048576 lo corta a los 29 bytes.
            string comando = $"head -c 1048546 /dev/zero | tr '\\0' '#'; printf '\\r%s%s\\n' '{Secreto[..10]}' '{Secreto[10..]}'";

            // Act
            ResultadoComando guardado = await herramientas.EjecutarAsync(destino, comando, esperarSegundos: 30, guardarSalida: true).ComoComando();
            salida.WriteLine($"vista: {guardado.Salida}| aviso: {guardado.Aviso}");

            // Assert
            _ = guardado.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = guardado.Salida.Should().NotContain("Secreto32");
        }

        // Una subida cortada por ssh_disconnect publica su final mientras ssh_disconnect la espera, y ese final cita lo que dio
        // el servidor (su temporal, en un directorio cuyo nombre lleva el secreto) y la ruta que dio el modelo para reanudarla.
        // Los secretos de la sesión se liberan después de esa espera: el final se compone con ellos (sale tapado) y la ruta del
        // modelo, que no lo lleva, sale tal cual. Para fijar el orden, el final se retiene al empezar a resolver el temporal
        // hasta que ssh_disconnect empieza a esperar las transferencias que cortó.
        [Fact]
        public async Task SubidaCortadaPorDesconectar_SuFinalSeComponeConLosSecretosDeLaSesion()
        {
            // Arrange
            const string Secreto = "CorteSubida-7Hq2Lx";
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cortesubida_{Guid.NewGuid():N}")).FullName;
            string bandeja = Path.Combine(directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string carpeta in (string[])[bandeja, Path.Combine(bandeja, "send")])
                File.SetUnixFileMode(Directory.CreateDirectory(carpeta).FullName, SoloDueno);
            string parciales = Directory.CreateDirectory(Path.Combine(directorio, $"parciales_{Secreto}")).FullName;
            string rutaDelModelo = Path.Combine(directorio, "destino.bin");
            await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "datos.bin"), [1, 2, 3, 4]);
            TaskCompletionSource esperando = new(TaskCreationOptions.RunContinuationsAsynchronously);
            bool? isLiberadosAlComponer = null;
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with
            {
                RutaBandeja = bandeja,
                PrefijoParciales = Path.Combine(parciales, "ns"),
                TamanoTrozoTransferencia = 65536,
                AntesDeEsperarTransferenciasCortadasPrueba = () =>
                {
                    _ = esperando.TrySetResult();
                    return Task.CompletedTask;
                }
            };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones) { PausaEntreTrozos = TimeSpan.FromMinutes(5) };
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarEnPwAsync(herramientas, destino, Secreto);
            SesionShell sesion = _gestor.ListarSesiones().Single();
            HerramientasSsh.AlResolverParcialRemotoPrueba.Value = async _ =>
            {
                await esperando.Task.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                isLiberadosAlComponer = sesion.Secretos.IsLiberado;
            };
            try
            {
                ResultadoComando subida = await PorElFiltro(() => herramientas.SubirArchivoAsync(destino, "datos.bin", rutaDelModelo, esperarSegundos: 0)).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(subida.Id).Transferencia is { Fase: "subiendo" }, EsperasPrueba.LimiteShell);

                // Act
                _ = (await herramientas.DesconectarAsync(destino).WaitAsync(EsperasPrueba.LimiteShell)).IsHecho.Should().BeTrue();
                string leida = string.Join("\n", (await PorElFiltro(() => herramientas.LeerSalidaAsync(subida.Id, 0))).Content.OfType<TextContentBlock>().Select(b => b.Text));
                string estado = JsonSerializer.Serialize(herramientas.Estado(), ContextoJsonNativeSsh.OpcionesHerramientas);
                string resultado = herramientas.Estado().Transferencias!.Single(t => t.Id == subida.Id).Resultado ?? string.Empty;
                salida.WriteLine($"ssh_output: {leida}\nssh_status: {estado}");

                // Assert: cada condición por su cuenta (el informe de la prueba dice cuáles fallan).
                using FluentAssertions.Execution.AssertionScope condiciones = new();
                _ = isLiberadosAlComponer.Should().BeFalse("el final se compone antes de liberar los secretos");
                _ = leida.Should().NotContain(Secreto).And.Contain($"'{rutaDelModelo}'");
                _ = estado.Should().NotContain(Secreto);
                _ = resultado.Should().Contain($"'{rutaDelModelo}'", "la ruta para reanudar, que dio el modelo, sale tal cual");
            }
            finally
            {
                HerramientasSsh.AlResolverParcialRemotoPrueba.Value = null;
                await _gestor.DisposeAsync();
                Directory.Delete(directorio, recursive: true);
            }
        }

        // ssh_disconnect a mitad de ssh_output (forzado en la primera búsqueda de los secretos de la sesión al leer la página):
        // la página no se compone con lo que leyó del búfer antes de que la sesión se cerrara. Si se componía igual, el string de
        // la herramienta llevaba el secreto (que el comando escribió con un color en medio) en claro, aunque la frontera, que ya
        // no podía buscar, tapara después la respuesta entera.
        [Fact]
        public async Task SesionLiberadaAMitadDeLeer_LaPaginaNoLlevaElSecreto()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            const string Secreto = "MitadLectura-5Kq9Zw";
            await GuardarEnPwAsync(herramientas, destino, Secreto);
            ResultadoComando comando = await herramientas.EjecutarAsync(destino, "printf 'x=%s\\033[31m%s\\n' \"${PW:0:7}\" \"${PW:7}\"", esperarSegundos: 10).ComoComando();
            SesionShell sesion = _gestor!.ListarSesiones().Single();
            sesion.Secretos.ConsultaPrueba = GanchoSecretos.Una("buscar", sesion.Secretos.Liberar);

            // Act: la herramienta, sin la frontera (lo que compuso ella).
            CallToolResult leida = await herramientas.LeerSalidaAsync(comando.Id, 0);
            string texto = string.Join("\n", leida.Content.OfType<TextContentBlock>().Select(b => b.Text));
            salida.WriteLine(texto);

            // Assert
            _ = sesion.Secretos.IsLiberado.Should().BeTrue("la sesión se cerró a mitad de la lectura");
            _ = texto.Should().NotContain(Secreto[..7]).And.NotContain(Secreto[7..]);
        }

        // Una subida cortada por ssh_disconnect que no publica su final en el tope de su espera (se retiene a propósito hasta que
        // ssh_disconnect responde): su final llega con los secretos de la sesión ya liberados. Lo que cita del servidor (su
        // temporal, en un directorio cuyo nombre lleva el secreto) ya no se puede tapar y no sale; la ruta que dio el modelo,
        // que no lo lleva, sí, en ssh_output y en el resultado de ssh_status, con cómo terminó (falló: el cierre la cortó) y
        // que repetirla con esa ruta la reanuda.
        [Fact]
        public async Task SubidaQuePublicaSuFinalTrasElTope_NoDaElSecretoYSiLaRutaDelModelo()
        {
            // Arrange
            const string Secreto = "Rezagada-4Tw8Kp";
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_rezagada_{Guid.NewGuid():N}")).FullName;
            string bandeja = Path.Combine(directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string carpeta in (string[])[bandeja, Path.Combine(bandeja, "send")])
                File.SetUnixFileMode(Directory.CreateDirectory(carpeta).FullName, SoloDueno);
            string parciales = Directory.CreateDirectory(Path.Combine(directorio, $"parciales_{Secreto}")).FullName;
            string rutaDelModelo = Path.Combine(directorio, "destino.bin");
            await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "datos.bin"), [1, 2, 3, 4]);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with
            {
                RutaBandeja = bandeja,
                PrefijoParciales = Path.Combine(parciales, "ns"),
                TamanoTrozoTransferencia = 65536,
                EsperaTrasCtrlC = TimeSpan.FromMilliseconds(100)
            };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones)
            {
                PausaEntreTrozos = TimeSpan.FromMinutes(5),
                AntesDeFinalizarCortePrueba = async _ => await soltar.Task.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false)
            };
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarEnPwAsync(herramientas, destino, Secreto);
            try
            {
                ResultadoComando subida = await PorElFiltro(() => herramientas.SubirArchivoAsync(destino, "datos.bin", rutaDelModelo, esperarSegundos: 0)).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(subida.Id).Transferencia is { Fase: "subiendo" }, EsperasPrueba.LimiteShell);

                // Act: la cortada sigue retenida hasta después de la respuesta de ssh_disconnect.
                ResultadoAccion respuesta = await herramientas.DesconectarAsync(destino).WaitAsync(EsperasPrueba.LimiteShell);
                bool isFinalAlResponder = _gestor.BuscarPeticion(subida.Id).IsFinalizada;
                _ = soltar.TrySetResult();
                await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(subida.Id).IsFinalizada, EsperasPrueba.LimiteShell);
                string leida = string.Join("\n", (await PorElFiltro(() => herramientas.LeerSalidaAsync(subida.Id, 0))).Content.OfType<TextContentBlock>().Select(b => b.Text));
                string estado = JsonSerializer.Serialize(herramientas.Estado(), ContextoJsonNativeSsh.OpcionesHerramientas);
                string resultado = herramientas.Estado().Transferencias!.Single(t => t.Id == subida.Id).Resultado ?? string.Empty;
                salida.WriteLine($"ssh_disconnect: {respuesta.Mensaje}\nssh_output: {leida}\nssh_status: {estado}");

                // Assert: cada condición por su cuenta (el informe de la prueba dice cuáles fallan).
                using FluentAssertions.Execution.AssertionScope condiciones = new();
                _ = isFinalAlResponder.Should().BeFalse("la prueba la retiene más allá del tope");
                _ = leida.Should().NotContain(Secreto).And.Contain(rutaDelModelo);
                _ = estado.Should().NotContain(Secreto);
                _ = resultado.Should().Contain(rutaDelModelo, "la ruta que dio el modelo sale tal cual");
                _ = leida.Should().Contain("La subida falló después de que ssh_disconnect cerrara su sesión", "cómo terminó lo clasifica native_ssh, sin nada del servidor")
                    .And.Contain($"Repite la llamada con la ruta '{rutaDelModelo}' para reanudar", "la cortada conserva lo transferido");
            }
            finally
            {
                _ = soltar.TrySetResult();
                await _gestor.DisposeAsync();
                Directory.Delete(directorio, recursive: true);
            }
        }

        // Al cerrarse native_ssh (el gestor de sesiones se dispone) con una subida en marcha: como en ssh_disconnect, la subida
        // compone su final con los secretos de la sesión aún activos, y se liberan después. Para fijar el orden, el final se
        // retiene al empezar a resolver el temporal hasta que el cierre empieza a esperar las transferencias que cortó o, si no
        // las espera, hasta que la sesión libera sus secretos.
        [Fact]
        public async Task CierreDelProceso_ConUnaSubidaEnMarcha_SuFinalSeComponeConLosSecretos()
        {
            // Arrange
            const string Secreto = "CierreProceso-9Rv3Qm";
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cierreproceso_{Guid.NewGuid():N}")).FullName;
            string bandeja = Path.Combine(directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string carpeta in (string[])[bandeja, Path.Combine(bandeja, "send")])
                File.SetUnixFileMode(Directory.CreateDirectory(carpeta).FullName, SoloDueno);
            await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "datos.bin"), [1, 2, 3, 4]);
            TaskCompletionSource esperando = new(TaskCreationOptions.RunContinuationsAsynchronously);
            bool? isLiberadosAlComponer = null;
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with
            {
                RutaBandeja = bandeja,
                PrefijoParciales = Path.Combine(directorio, "ns"),
                TamanoTrozoTransferencia = 65536,
                AntesDeEsperarTransferenciasCortadasPrueba = () =>
                {
                    _ = esperando.TrySetResult();
                    return Task.CompletedTask;
                }
            };
            GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _gestor = gestor;
            HerramientasSsh herramientas = new(gestor, opciones) { PausaEntreTrozos = TimeSpan.FromMinutes(5) };
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarEnPwAsync(herramientas, destino, Secreto);
            SesionShell sesion = gestor.ListarSesiones().Single();
            HerramientasSsh.AlResolverParcialRemotoPrueba.Value = async _ =>
            {
                await EsperasPrueba.EsperarHastaAsync(() => esperando.Task.IsCompleted || sesion.Secretos.IsLiberado, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                isLiberadosAlComponer = sesion.Secretos.IsLiberado;
            };
            try
            {
                ResultadoComando subida = await PorElFiltro(() => herramientas.SubirArchivoAsync(destino, "datos.bin", Path.Combine(directorio, "destino.bin"), esperarSegundos: 0)).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(subida.Id).Transferencia is { Fase: "subiendo" }, EsperasPrueba.LimiteShell);
                Peticion peticion = gestor.BuscarPeticion(subida.Id);

                // Act
                await gestor.DisposeAsync();
                await peticion.Finalizacion.WaitAsync(EsperasPrueba.LimiteShell);

                // Assert
                _ = isLiberadosAlComponer.Should().BeFalse("el final se compone antes de liberar los secretos, también al cerrarse native_ssh");
                _ = sesion.Secretos.IsLiberado.Should().BeTrue("al terminar el cierre, los secretos están a cero");
            }
            finally
            {
                HerramientasSsh.AlResolverParcialRemotoPrueba.Value = null;
                Directory.Delete(directorio, recursive: true);
            }
        }

        // Lo que guardó la sesión antes de que el modelo enviara el secreto: la vista previa de guardarSalida de un comando que
        // escribió el dato, y el resultado y el origen de una bajada de un archivo en un directorio que lo lleva en su nombre.
        // Con la sesión abierta lo tapa la respuesta; tras ssh_disconnect sale igual, tapado.
        [Fact]
        public async Task TextosGuardadosAntesDelSecreto_TrasDesconectar_SalenIgualQueConLaSesionAbierta()
        {
            // Arrange
            const string Secreto = "PrevioGuardado-6Lc2Wq";
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_previoguardado_{Guid.NewGuid():N}")).FullName;
            string bandeja = Path.Combine(directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string carpeta in (string[])[bandeja, Path.Combine(bandeja, "recv")])
                File.SetUnixFileMode(Directory.CreateDirectory(carpeta).FullName, SoloDueno);
            string remoto = Path.Combine(Directory.CreateDirectory(Path.Combine(directorio, $"dir_{Secreto}")).FullName, "datos.bin");
            await File.WriteAllBytesAsync(remoto, [1, 2, 3, 4]);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { RutaBandeja = bandeja };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            try
            {
                ResultadoComando guardado = await herramientas.EjecutarAsync(destino, $"printf 'dato=%s\\n' '{Secreto}'", esperarSegundos: 10, guardarSalida: true).ComoComando();
                ResultadoComando bajada = await herramientas.BajarArchivoAsync(destino, remoto, "datos.bin", esperarSegundos: 30).ComoComando();
                _ = guardado.Salida.Should().Contain(Secreto, "precondición: la vista previa se compuso antes del secreto");
                _ = bajada.Estado.Should().Be(EstadoPeticionEnum.Completado, bajada.Salida);
                await GuardarEnPwAsync(herramientas, destino, Secreto);
                ResultadoComando guardadoAbierta = ResultadoDosBloques.Decodificar(await PorElFiltro(() => herramientas.LeerSalidaAsync(guardado.Id, 0)));
                string estadoAbierta = TextoDe(await PorElFiltro(() => Task.FromResult(ComoJson(herramientas.Estado()))));

                // Act
                _ = (await herramientas.DesconectarAsync(destino).WaitAsync(EsperasPrueba.LimiteShell)).IsHecho.Should().BeTrue();
                ResultadoComando guardadoCerrada = ResultadoDosBloques.Decodificar(await PorElFiltro(() => herramientas.LeerSalidaAsync(guardado.Id, 0)));
                string bajadaCerrada = TextoDe(await PorElFiltro(() => herramientas.LeerSalidaAsync(bajada.Id, 0)));
                string estadoCerrada = TextoDe(await PorElFiltro(() => Task.FromResult(ComoJson(herramientas.Estado()))));
                salida.WriteLine($"vista abierta: {guardadoAbierta.Salida}\nvista cerrada: {guardadoCerrada.Salida}\nbajada cerrada: {bajadaCerrada}\nestado cerrada: {estadoCerrada}");

                // Assert: cada respuesta por su cuenta (el informe de la prueba dice cuáles fallan).
                using FluentAssertions.Execution.AssertionScope respuestas = new();
                _ = guardadoAbierta.Salida.Should().Contain($"dato={Marca}");
                _ = guardadoCerrada.Salida.Should().Be(guardadoAbierta.Salida, "la vista previa sale igual que con la sesión abierta");
                _ = bajadaCerrada.Should().NotContain(Secreto);
                _ = estadoCerrada.Should().NotContain(Secreto).And.Contain($"dir_{Marca}");
            }
            finally
            {
                Directory.Delete(directorio, recursive: true);
            }
        }

        // ssh_disconnect entero (el cierre del gestor, con lo que guarda la sesión tapado antes de liberar los secretos) a mitad
        // de una lectura de ssh_output, en su primera búsqueda de los secretos: la página que da es la misma que con la sesión
        // abierta, y no lleva el secreto (que el comando escribió con un color en medio).
        [Fact]
        public async Task DesconectarAMitadDeLeer_LaPaginaEsLaDeLaSesionAbierta()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            const string Secreto = "MitadCierre-3Pz8Hd";
            await GuardarEnPwAsync(herramientas, destino, Secreto);
            ResultadoComando comando = await herramientas.EjecutarAsync(destino, "printf 'x=%s\\033[31m%s\\n' \"${PW:0:6}\" \"${PW:6}\"", esperarSegundos: 10).ComoComando();
            ResultadoComando abierta = await herramientas.LeerSalidaAsync(comando.Id, 0).ComoComando();
            SesionShell sesion = _gestor!.ListarSesiones().Single();
            sesion.Secretos.ConsultaPrueba = GanchoSecretos.Una("buscar", () => _ = herramientas.DesconectarAsync(destino).WaitAsync(EsperasPrueba.LimiteShell).GetAwaiter().GetResult());

            // Act: la herramienta, sin la frontera (lo que compuso ella).
            CallToolResult leida = await herramientas.LeerSalidaAsync(comando.Id, 0);
            ResultadoComando cerrada = ResultadoDosBloques.Decodificar(leida);
            salida.WriteLine($"abierta: {abierta.Salida}| a mitad: {cerrada.Salida}");

            // Assert
            _ = sesion.Secretos.IsLiberado.Should().BeTrue("la sesión se cerró a mitad de la lectura");
            _ = abierta.Salida.Should().Be($"x={Marca}\n");
            _ = cerrada.Salida.Should().Be(abierta.Salida);
        }

        // La salida de una petición interna (aquí, la escritura de ssh_write_file) no se tapa al escribirse (native_ssh la
        // interpreta) y ssh_output no la da: tras ssh_disconnect se suelta (a cero), no se queda hasta que el registro la olvide.
        [Fact]
        public async Task TrasDesconectar_LaSalidaDeLasPeticionesInternasSeSuelta()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarEnPwAsync(herramientas, destino, "Interna-4e5f");
            _ = await herramientas.EscribirArchivoAsync(destino, $"{_sshd.Sshd.HomePruebas}/interna_{Guid.NewGuid():N}.txt", "hola\n");
            Peticion[] internas = [.. _gestor!.ListarPeticiones().Where(p => p.Herramienta is not null && p.Transferencia is null)];
            _ = internas.Should().NotBeEmpty();
            _ = internas.Should().Contain(p => p.Salida.Longitud > 0, "la escritura dejó su salida");

            // Act
            _ = (await herramientas.DesconectarAsync(destino).WaitAsync(EsperasPrueba.LimiteShell)).IsHecho.Should().BeTrue();

            // Assert: liberada, una salida no da nada al leerla.
            foreach (Peticion interna in internas)
                _ = interna.Salida.Leer(0, new byte[64]).Copiados.Should().Be(0, interna.Descripcion);
        }
        // El comando de un ssh_exec con guardarSalida que lleva un texto que después se envía con secreto=true: ssh_search (sobre un
        // '<id>.out' que siga en el servidor: aquí, una copia que hizo el modelo) y ssh_status lo citan igual, tapado, con la sesión
        // abierta y tras ssh_disconnect. Antes, tras ssh_disconnect, ssh_status lo daba sellado y ssh_search en claro: lo que
        // recuerda ssh_search (ComandosGuardados) no se sellaba al cerrar la sesión.
        [Fact]
        public async Task ComandoGuardado_TrasDesconectar_SshSearchYSshStatusLoTapanIgual()
        {
            // Arrange
            const string Token = "TokenEnGuardada-44c7";
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            string copia = Directory.CreateDirectory(Path.Combine(_sshd.Sshd.HomePruebas, $"c2_{Guid.NewGuid():N}")).FullName;
            ResultadoComando guardado = await herramientas.EjecutarAsync(destino, $"echo linea_guardada; : {Token}", esperarSegundos: 10, guardarSalida: true).ComoComando();
            _ = guardado.Archivo.Should().NotBeNull();
            ResultadoComando copiado = await herramientas.EjecutarAsync(destino, $"cp -- '{guardado.Archivo}' '{copia}/{guardado.Id}.out'", esperarSegundos: 10).ComoComando();
            _ = copiado.Estado.Should().Be(EstadoPeticionEnum.Completado, copiado.Salida);
            await GuardarEnPwAsync(herramientas, destino, Token);
            string anotada = $"{guardado.Id}.out: \"echo linea_guardada; : {Marca}\"";

            // Act
            string buscadaAbierta = TextoDe(await PorElFiltro(async () => ComoTexto(await herramientas.BuscarAsync(destino, "linea_guardada", copia))));
            string estadoAbierta = TextoDe(await PorElFiltro(() => Task.FromResult(ComoJson(herramientas.Estado(destino)))));
            _ = (await herramientas.DesconectarAsync(destino).WaitAsync(EsperasPrueba.LimiteShell)).IsHecho.Should().BeTrue();
            string estadoCerrada = TextoDe(await PorElFiltro(() => Task.FromResult(ComoJson(herramientas.Estado(destino)))));
            string buscadaCerrada = TextoDe(await PorElFiltro(async () => ComoTexto(await herramientas.BuscarAsync(destino, "linea_guardada", copia))));
            salida.WriteLine($"ssh_search tras ssh_disconnect: {buscadaCerrada}");

            // Assert
            using FluentAssertions.Execution.AssertionScope condiciones = new();
            foreach ((string que, string texto) in new[] { ("ssh_search abierta", buscadaAbierta), ("ssh_status abierta", estadoAbierta), ("ssh_status cerrada", estadoCerrada), ("ssh_search cerrada", buscadaCerrada) })
                _ = texto.Should().NotContain(Token, que);
            _ = buscadaAbierta.Should().Contain(anotada);
            _ = buscadaCerrada.Should().Contain(anotada, "ssh_search cita el comando como ssh_status: tapado");
            _ = estadoCerrada.Should().Contain($"echo linea_guardada; : {Marca}");
        }

        // Lo que parte el secreto en las pruebas de abajo: un color (CSI), un título (OSC, terminado en BEL), un BEL y un ESC suelto.
        private static string Partidor(string nombre) => nombre switch
        {
            "csi" => "\u001b[0m",
            "osc" => "\u001b]0;t\u0007",
            "bel" => "\u0007",
            "esc" => "\u001b",
            _ => throw new ArgumentOutOfRangeException(nameof(nombre), nombre, null)
        };

        // El comando que ssh_search cita de '<id>.out' (la cadena JSON de su anotación, ya decodificada), o null si no lo cita.
        private static string? ComandoCitadoPorBusqueda(string texto, string id)
        {
            string prefijo = $"{id}.out: ";
            foreach (string linea in texto.Split('\n'))
            {
                if (!linea.StartsWith(prefijo, StringComparison.Ordinal))
                    continue;

                // La última línea de la anotación cierra el corchete detrás de la cadena.
                string cadena = linea[prefijo.Length..].TrimEnd(']');
                using JsonDocument json = JsonDocument.Parse(cadena);
                return json.RootElement.GetString();
            }

            return null;
        }

        // El comando que ssh_status da de la petición 'id' (el campo 'comando' de su entrada en 'peticiones'), o null. El JSON es
        // la primera línea (el primer bloque: detrás puede ir el aviso de la marca).
        private static string? ComandoCitadoPorEstado(string texto, string id)
        {
            using JsonDocument json = JsonDocument.Parse(texto.Split('\n')[0]);
            foreach (JsonElement peticion in json.RootElement.GetProperty("peticiones").EnumerateArray())
                if (peticion.GetProperty("id").GetString() == id)
                    return peticion.GetProperty("comando").GetString();

            return null;
        }

        // El comando de un ssh_exec con guardarSalida lleva el texto que después se envía con secreto=true, partido por una secuencia
        // de escape o un control. ssh_search lo cita en una cadena JSON, que escapa el control («\u001B»): la respuesta, que se tapa
        // sobre ese JSON, ya no reconoce el secreto partido. Lo cita igual que ssh_status (el mismo texto, tapado), con la sesión
        // abierta y tras ssh_disconnect.
        [Theory]
        [InlineData("csi")]
        [InlineData("osc")]
        [InlineData("bel")]
        [InlineData("esc")]
        public async Task ComandoGuardadoPartidoPorUnControl_SshSearchLoCitaComoSshStatus(string partidor)
        {
            // Arrange
            const string Token = "TokenEnGuardada-44c7";
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            string copia = Directory.CreateDirectory(Path.Combine(_sshd.Sshd.HomePruebas, $"c2p_{Guid.NewGuid():N}")).FullName;
            ResultadoComando guardado = await herramientas.EjecutarAsync(destino, $"echo linea_guardada; : 'TokenEn{Partidor(partidor)}Guardada-44c7'", esperarSegundos: 10, guardarSalida: true).ComoComando();
            _ = guardado.Archivo.Should().NotBeNull();
            ResultadoComando copiado = await herramientas.EjecutarAsync(destino, $"cp -- '{guardado.Archivo}' '{copia}/{guardado.Id}.out'", esperarSegundos: 10).ComoComando();
            _ = copiado.Estado.Should().Be(EstadoPeticionEnum.Completado, copiado.Salida);
            await GuardarEnPwAsync(herramientas, destino, Token);

            // Act
            string buscadaAbierta = TextoDe(await PorElFiltro(async () => ComoTexto(await herramientas.BuscarAsync(destino, "linea_guardada", copia))));
            string estadoAbierta = TextoDe(await PorElFiltro(() => Task.FromResult(ComoJson(herramientas.Estado(destino)))));
            _ = (await herramientas.DesconectarAsync(destino).WaitAsync(EsperasPrueba.LimiteShell)).IsHecho.Should().BeTrue();
            string estadoCerrada = TextoDe(await PorElFiltro(() => Task.FromResult(ComoJson(herramientas.Estado(destino)))));
            string buscadaCerrada = TextoDe(await PorElFiltro(async () => ComoTexto(await herramientas.BuscarAsync(destino, "linea_guardada", copia))));
            salida.WriteLine($"ssh_search abierta: {buscadaAbierta}\nssh_search cerrada: {buscadaCerrada}");

            // Assert: cada condición por su cuenta (el informe de la prueba dice cuáles fallan).
            using FluentAssertions.Execution.AssertionScope condiciones = new();
            foreach ((string que, string texto) in new[] { ("ssh_search abierta", buscadaAbierta), ("ssh_status abierta", estadoAbierta), ("ssh_status cerrada", estadoCerrada), ("ssh_search cerrada", buscadaCerrada) })
                _ = texto.Should().NotContain("TokenEn", que).And.NotContain("Guardada-44c7", que);
            foreach ((string que, string busqueda, string estado) in new[] { ("abierta", buscadaAbierta, estadoAbierta), ("cerrada", buscadaCerrada, estadoCerrada) })
            {
                string? deEstado = ComandoCitadoPorEstado(estado, guardado.Id);
                _ = deEstado.Should().Contain(Marca, $"ssh_status {que}");
                _ = ComandoCitadoPorBusqueda(busqueda, guardado.Id).Should().Be(deEstado, $"ssh_search {que} cita el comando como ssh_status");
            }
        }

        // El aviso final de una petición con un texto del servidor que lleva el secreto partido por una secuencia de escape o un
        // control: va en el JSON del control, que escapa el control, y la respuesta ya no lo reconocería. Se tapa al guardarlo
        // viéndolo a través.
        [Theory]
        [InlineData("csi")]
        [InlineData("osc")]
        [InlineData("bel")]
        [InlineData("esc")]
        public async Task AvisoFinalConElSecretoPartidoPorUnControl_SeTapaAlGuardarlo(string partidor)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            const string Secreto = "AvisoPartido-Rt5Wq9";
            await GuardarEnPwAsync(herramientas, destino, Secreto);
            ResultadoComando comando = await herramientas.EjecutarAsync(destino, "sleep 30", esperarSegundos: 0).ComoComando();
            _ = _gestor!.BuscarPeticion(comando.Id).TryFinalizar(EstadoPeticionEnum.Error, -1, $"El directorio de trabajo /srv/AvisoPa{Partidor(partidor)}rtido-Rt5Wq9 ya no existe.");

            // Act
            string control = (await PorElFiltro(() => herramientas.LeerSalidaAsync(comando.Id, 0))).Content.OfType<TextContentBlock>().First().Text;
            ResultadoComando leido = ResultadoDosBloques.Decodificar(await PorElFiltro(() => herramientas.LeerSalidaAsync(comando.Id, 0)));
            salida.WriteLine($"control: {control}");

            // Assert
            using FluentAssertions.Execution.AssertionScope condiciones = new();
            _ = control.Should().NotContain("AvisoPa").And.NotContain("rtido-Rt5Wq9");
            _ = leido.Aviso.Should().Contain($"/srv/{Marca} ya no existe");
        }

        // ssh_set_cwd a un directorio cuyo nombre lleva el secreto partido por un separador que el directorio de trabajo admite
        // (un tabulador, un salto de línea): el campo 'directorio' de la respuesta es el que resolvió el servidor, y su JSON escapa
        // el separador («\t», «\n»), así que la respuesta ya no lo reconocería. Sale tapado, como en el mensaje. También con el
        // destino en solo lectura (activado con ssh_set_readonly después del secreto), que valida por un canal exec y no por el shell.
        [Theory]
        [InlineData("\t", false)]
        [InlineData("\n", false)]
        [InlineData("\t", true)]
        [InlineData("\n", true)]
        public async Task DirectorioDeTrabajoConElSecretoPartidoPorUnSeparador_SaleTapadoEnSuCampo(string separador, bool isSoloLectura)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            const string Secreto = "CwdPartido-8Kq2";
            string directorio = Directory.CreateDirectory(Path.Combine(_sshd.Sshd.HomePruebas, $"cwd_{Guid.NewGuid():N}_CwdPart{separador}ido-8Kq2")).FullName;
            await GuardarEnPwAsync(herramientas, destino, Secreto);
            if (isSoloLectura)
                _ = (await herramientas.ActivarSoloLectura("*")).IsHecho.Should().BeTrue();

            // Act
            CallToolResult resultado = await PorElFiltro(async () => ComoJson(await herramientas.FijarDirectorioAsync(destino, directorio)));
            string respuesta = TextoDe(resultado);
            salida.WriteLine(respuesta);

            // Assert: el JSON es el primer bloque (detrás puede ir el aviso de la marca).
            using JsonDocument json = JsonDocument.Parse(resultado.Content.OfType<TextContentBlock>().First().Text);
            using FluentAssertions.Execution.AssertionScope condiciones = new();
            _ = respuesta.Should().NotContain("CwdPart").And.NotContain("ido-8Kq2");
            _ = json.RootElement.GetProperty("directorio").GetString().Should().EndWith($"_{Marca}");
        }

        // ssh_write_file (también anexando) y ssh_replace_file_content con una ruta relativa, en un directorio de trabajo cuyo nombre lleva el secreto
        // partido por un tabulador: el campo 'ruta' de la respuesta es la absoluta (el directorio que resolvió el servidor y la
        // relativa), y su JSON escapa el tabulador. Sale tapado, como en el mensaje.
        [Fact]
        public async Task EscrituraRelativaEnUnDirectorioConElSecretoPartido_SuRutaSaleTapada()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            const string Secreto = "CwdPartido-8Kq2";
            string directorio = Directory.CreateDirectory(Path.Combine(_sshd.Sshd.HomePruebas, $"esc_{Guid.NewGuid():N}_CwdPart\tido-8Kq2")).FullName;
            await GuardarEnPwAsync(herramientas, destino, Secreto);
            _ = await herramientas.FijarDirectorioAsync(destino, directorio);

            // Act
            CallToolResult escrita = await PorElFiltro(async () => ComoJson(await herramientas.EscribirArchivoAsync(destino, "a.txt", "hola\n")));
            CallToolResult anexada = await PorElFiltro(async () => ComoJson(await herramientas.EscribirArchivoAsync(destino, "a.txt", "mas\n", append: true)));
            CallToolResult reemplazada = await PorElFiltro(async () => ComoJson(await herramientas.ReemplazarContenidoArchivoAsync(destino, "a.txt", "hola", "adios")));
            salida.WriteLine($"{TextoDe(escrita)}\n{TextoDe(anexada)}\n{TextoDe(reemplazada)}");

            // Assert: el JSON es el primer bloque (detrás puede ir el aviso de la marca).
            using FluentAssertions.Execution.AssertionScope condiciones = new();
            foreach ((string que, CallToolResult resultado) in new[] { ("ssh_write_file", escrita), ("ssh_write_file con append", anexada), ("ssh_replace_file_content", reemplazada) })
            {
                _ = TextoDe(resultado).Should().NotContain("CwdPart", que).And.NotContain("ido-8Kq2", que);
                using JsonDocument json = JsonDocument.Parse(resultado.Content.OfType<TextContentBlock>().First().Text);
                _ = json.RootElement.GetProperty("ruta").GetString().Should().EndWith($"_{Marca}/a.txt", que);
            }
        }

        private static CallToolResult ComoTexto(string texto) => new() { Content = [new TextContentBlock { Text = texto }] };
    }
}

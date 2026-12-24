using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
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
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Conexion
{
    // Servidor congelado (SIGSTOP a los sshd-session de la conexión de la prueba) más tiempo que TimeoutConexion (el plazo del
    // handshake, que cumple native_ssh; tras conectar, SSH.NET no tiene plazo propio: ConexionSshNet). Cada prueba arranca su propio sshd con MaxSessions 5 (el shell y los 4 canales
    // exec, sin margen: cualquier canal que quede abierto en el servidor se nota) y LogLevel DEBUG (para contar sesiones).
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd se libera en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ServidorCongeladoTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Configuracion = "LogLevel DEBUG\nMaxSessions 5";

        // Tope de cualquier espera con el servidor congelado: si el código no respetara su límite local, la prueba falla
        // en lugar de colgarse con los procesos detenidos (el kill -CONT del finally siempre llega).
        private static readonly TimeSpan EsperaMaximaCongelado = TimeSpan.FromSeconds(30);

        private readonly SshdPropio _sshd = new(Configuracion);

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _sshd.Dispose();
            return Task.CompletedTask;
        }

        private OpcionesNativeSsh Opciones(TimeSpan timeoutConexion) => _sshd.Sshd.Opciones() with { TimeoutConexion = timeoutConexion };

        private GestorSesiones Gestor(OpcionesNativeSsh opciones) => new(
            _sshd.Sshd.Fabrica(opciones),
            new LimitadorConexiones(opciones, TimeProvider.System),
            new RegistroPeticiones(opciones, TimeProvider.System),
            opciones,
            TimeProvider.System,
            NullLoggerFactory.Instance);

        private static async Task<string> MensajeDeFalloAsync(Task tarea)
        {
            try
            {
                await tarea;
                return "sin error";
            }
            catch (NativeSshException ex)
            {
                return ex.Message;
            }
        }

        // Cómo terminó una operación, con cualquier error: un canal exec atascado al cerrarse la conexión falla con el error
        // que le toque, y lo que importa aquí es que termine.
        private static async Task<string> DesenlaceAsync(Task tarea)
        {
            try
            {
                await tarea;
                return "sin error";
            }
            catch (Exception ex)
            {
                return $"{ex.GetType().Name}: {ex.Message}";
            }
        }

        private static async Task EsperarHastaAsync(Stopwatch reloj, TimeSpan instante)
        {
            while (reloj.Elapsed < instante)
                await Task.Delay(100);
        }

        [Fact]
        public async Task CongeladoMasQueElTimeoutDeSshNet_LasAperturasDeLosCanalesExecEsperanYNoQuedanHuerfanos()
        {
            // Arrange: SSH.NET abandonaría una apertura sin respuesta a los 6 s.
            OpcionesNativeSsh opciones = Opciones(TimeSpan.FromSeconds(6));
            await using GestorSesiones gestor = Gestor(opciones);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            _ = await herramientas.EjecutarAsync(destino, "true").ComoComando();
            SesionShell sesion = gestor.ListarSesiones().Single();
            string[] propios = _sshd.Sshd.ProcesosDeConexion();
            int aceptadas = _sshd.Sshd.ConexionesAceptadas();
            string[] errores;
            int activosCongelado;

            // Act: cuatro lecturas con plazo de 1 s (límite local de 4 s) y el servidor congelado 9 s.
            try
            {
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', propios)}");
                Stopwatch reloj = Stopwatch.StartNew();
                errores = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => MensajeDeFalloAsync(gestor.EjecutarExecAsync(destino, "echo l", TimeSpan.FromSeconds(1), CancellationToken.None)))).WaitAsync(EsperaMaximaCongelado);
                await EsperarHastaAsync(reloj, TimeSpan.FromSeconds(9));
                activosCongelado = sesion.CanalesExecActivos;
            }
            finally
            {
                _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', propios)}");
            }

            await EsperasPrueba.EsperarHastaAsync(() => sesion.CanalesExecActivos == 0, TimeSpan.FromSeconds(15));
            await Task.Delay(300);
            int abiertas = _sshd.SesionesAbiertas();
            string[] rafaga = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => MensajeDeFalloAsync(gestor.EjecutarExecAsync(destino, "echo r", TimeSpan.FromSeconds(10), CancellationToken.None))));

            // Assert: las aperturas siguen en curso (con su cupo) hasta que el servidor responde; después se cierran y en el
            // servidor solo queda el shell.
            _ = errores.Should().AllSatisfy(e => e.Should().Contain("no terminó en 1 s").And.Contain("sin que el servidor confirmara la apertura").And.NotContain("como mucho al vencer su plazo"));
            _ = activosCongelado.Should().Be(SesionShell.MaxCanalesExecSimultaneos);
            _ = abiertas.Should().Be(1);
            _ = rafaga.Should().AllBe("sin error");
            _ = _sshd.Sshd.ContarLineasLog("no more sessions").Should().Be(0);
            _ = _sshd.Sshd.ConexionesAceptadas().Should().Be(aceptadas);
        }

        // Con el servidor sin leer, una escritura grande al shell no termina y el bucle se queda dentro de ella (con
        // ssh_write_file y con ssh_exec). ssh_input no se cuelga, ssh_cancel
        // avisa de la escritura atascada y ssh_disconnect vuelve en pocos segundos (antes del parche de SSH.NET no volvía
        // nunca); después se reconecta con una conexión nueva. La carga sale de los límites del sistema
        // (CargaSinLectura.QueBloquea). Con el sshd local la frena la ventana del canal (2 MiB) antes que el envío TCP, que
        // el núcleo ajusta, así que la escritura espera ventana en Channel.SendData; con el tamaño fijo que SSH.NET daba
        // antes a los búferes del socket la frenaba el envío TCP (unos 200 KiB), dentro de Socket.Send y con el candado de
        // escritura de la sesión tomado. Ese otro camino lo cubre CongeladoConElEnvioDelSocketLleno_… (y, en
        // externo/SSH.NET, SessionTest_Connected_DisposeWhileSendIsBlocked).
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CongeladoConUnaEscrituraAlShellBloqueada_DisconnectVuelveYLaSiguienteReconecta(bool isEscrituraArchivo)
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones(TimeSpan.FromSeconds(15)) with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) };
            await using GestorSesiones gestor = Gestor(opciones);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            _ = await herramientas.EjecutarAsync(destino, "true").ComoComando();
            SesionShell sesion = gestor.ListarSesiones().Single();
            string[] propios = _sshd.Sshd.ProcesosDeConexion();
            int aceptadas = _sshd.Sshd.ConexionesAceptadas();
            string relleno = new('a', CargaSinLectura.QueBloquea(sesion));
            Task operacion;
            string id;
            string entrada;
            CallToolResult cancelado;
            bool isDesconectado;
            TimeSpan duracionDesconexion;

            // Act
            try
            {
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', propios)}");
                operacion = isEscrituraArchivo
                    ? herramientas.EscribirArchivoAsync(destino, Path.Combine(_sshd.Directorio, "destino.txt"), relleno, overwrite: true)
                    : herramientas.EjecutarAsync(destino, $": {relleno}; echo grande", timeoutSegundos: 60, esperarSegundos: 0).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => sesion.SegundosEnEscritura >= SesionShell.UmbralAvisoEscrituraBloqueada.TotalSeconds, TimeSpan.FromSeconds(15));
                id = sesion.PeticionActual!.IdTexto;
                entrada = await MensajeDeFalloAsync(herramientas.EnviarEntradaAsync(id, "x", esperarSegundos: 0).ComoComando().WaitAsync(EsperaMaximaCongelado));
                cancelado = await herramientas.CancelarAsync(id).WaitAsync(EsperaMaximaCongelado);
                Stopwatch reloj = Stopwatch.StartNew();
                Task<ResultadoAccion> desconexion = herramientas.DesconectarAsync(destino);
                isDesconectado = await Task.WhenAny(desconexion, Task.Delay(EsperaMaximaCongelado)) == desconexion;
                duracionDesconexion = reloj.Elapsed;
            }
            finally
            {
                _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', propios)}");
            }

            string fallo = await MensajeDeFalloAsync(operacion.WaitAsync(EsperaMaximaCongelado));
            Peticion peticion = gestor.BuscarPeticion(id);
            ResultadoComando siguiente = await herramientas.EjecutarAsync(destino, "echo siguiente", esperarSegundos: 20).ComoComando();

            // Assert
            _ = entrada.Should().Contain("no se envió").And.Contain("ssh_disconnect");
            // La escritura de ssh_write_file es una petición interna: ssh_cancel la cancela y da su aviso, sin su salida.
            if (isEscrituraArchivo)
                _ = string.Concat(cancelado.Content.OfType<TextContentBlock>().Select(b => b.Text)).Should().Contain("interna de ssh_write_file").And.Contain("estado: Ejecutando")
                    .And.Contain("ssh_cancel no puede interrumpir").And.Contain("ssh_disconnect");
            else
            {
                ResultadoComando comando = ResultadoDosBloques.Decodificar(cancelado);
                _ = comando.Estado.Should().Be(EstadoPeticionEnum.Ejecutando);
                _ = comando.Aviso.Should().Contain("ssh_cancel no puede interrumpir").And.Contain("ssh_disconnect");
            }

            _ = isDesconectado.Should().BeTrue();
            _ = duracionDesconexion.Should().BeLessThan(TimeSpan.FromSeconds(8));
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            // La escritura se cortó a medias al desconectar (Cancelado sin la señal de comando enviado): no se puede afirmar que
            // el archivo no se modificara (CB2c, como con ShellPerdido en CT1).
            if (isEscrituraArchivo)
                _ = fallo.Should().Contain(id).And.NotContain("no se ha modificado").And.NotContain("No se llegó a ejecutar");
            _ = siguiente.Salida.Should().Be("siguiente\n");
            _ = _sshd.Sshd.ConexionesAceptadas().Should().Be(aceptadas + 1);
        }

        // Lo mismo con el envío del socket bloqueado, el caso del parche de externo/SSH.NET «Do not block Session.Dispose on a
        // send that the server does not accept»: con el servidor congelado se llenan a la vez, lo más rápido posible, el shell
        // y varios canales exec (los que da CargaSinLectura.CanalesExecQueLlenanElCamino), hasta pasar lo que cabe en TCP. Un
        // envío se queda dentro de Socket.Send con el candado de escritura de la sesión de SSH.NET tomado (la premisa se observa:
        // varias muestras seguidas con las colas del socket quietas, la escritura sin terminar y ventana en algún canal,
        // EsperarEnvioBloqueadoAsync). La escritura al
        // shell no termina: espera ese candado o, si el shell gastó antes su ventana, ventana. Qué canal es el del envío
        // atascado depende del reparto del candado entre los hilos; la prueba lo escribe en su salida. ssh_input no se cuelga,
        // ssh_cancel avisa de la escritura atascada y ssh_disconnect vuelve en pocos segundos: Session.Dispose no espera más de
        // 1 s ese candado y cierra el socket, lo que saca a ese envío; después se reconecta.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CongeladoConElEnvioDelSocketLleno_DisconnectVuelveYLaSiguienteReconecta(bool isEscrituraArchivo)
        {
            // Arrange: los canales exec se abren con el servidor vivo y su entrada retenida; sus datos salen con él congelado, a
            // la vez que la escritura al shell.
            OpcionesNativeSsh opciones = Opciones(TimeSpan.FromSeconds(15)) with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) };
            await using GestorSesiones gestor = Gestor(opciones);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            _ = await herramientas.EjecutarAsync(destino, "true").ComoComando();
            SesionShell sesion = gestor.ListarSesiones().Single();
            string[] propios = _sshd.Sshd.ProcesosDeConexion();
            int aceptadas = _sshd.Sshd.ConexionesAceptadas();
            int carga = CargaSinLectura.QueBloquea(sesion);
            int canales = CargaSinLectura.CanalesExecQueLlenanElCamino(sesion);
            if (canales > SesionShell.MaxCanalesExecSimultaneos)
                throw new InvalidOperationException($"Con los límites de esta máquina harían falta {canales} canales exec para pasar de lo que cabe en TCP, y la sesión admite {SesionShell.MaxCanalesExecSimultaneos}.");
            EntradaRetenida[] entradas = [.. Enumerable.Range(0, canales).Select(_ => new EntradaRetenida(carga, EsperaMaximaCongelado))];
            Task<string>[] execs = [.. entradas.Select(e => DesenlaceAsync(sesion.EjecutarExecConFlujoAsync("cat > /dev/null", e, null, _ => { }, TimeSpan.FromSeconds(120), null, CancellationToken.None)))];
            await EsperasPrueba.EsperarHastaAsync(() => entradas.All(e => e.IsEsperando), TimeSpan.FromSeconds(15));
            string relleno = new('a', carga);
            Task operacion;
            string id;
            string medida;
            string entrada;
            TimeSpan duracionEntrada;
            CallToolResult cancelado;
            bool isDesconectado;
            TimeSpan duracionDesconexion;

            // Act
            try
            {
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', propios)}");
                operacion = isEscrituraArchivo
                    ? herramientas.EscribirArchivoAsync(destino, Path.Combine(_sshd.Directorio, "destino.txt"), relleno, overwrite: true)
                    : herramientas.EjecutarAsync(destino, $": {relleno}; echo grande", timeoutSegundos: 60, esperarSegundos: 0).ComoComando();
                foreach (EntradaRetenida e in entradas)
                    e.Soltar();
                medida = await CargaSinLectura.EsperarEnvioBloqueadoAsync(sesion, TimeSpan.FromSeconds(15));
                id = sesion.PeticionActual!.IdTexto;
                Stopwatch reloj = Stopwatch.StartNew();
                entrada = await MensajeDeFalloAsync(herramientas.EnviarEntradaAsync(id, "x", esperarSegundos: 0).ComoComando().WaitAsync(EsperaMaximaCongelado));
                duracionEntrada = reloj.Elapsed;
                cancelado = await herramientas.CancelarAsync(id).WaitAsync(EsperaMaximaCongelado);
                reloj.Restart();
                Task<ResultadoAccion> desconexion = herramientas.DesconectarAsync(destino);
                isDesconectado = await Task.WhenAny(desconexion, Task.Delay(EsperaMaximaCongelado)) == desconexion;
                duracionDesconexion = reloj.Elapsed;
            }
            finally
            {
                // Si algo falló antes de soltarlas, las entradas no dejan sus lecturas esperando.
                foreach (EntradaRetenida e in entradas)
                    e.Soltar();
                _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', propios)}");
            }

            string fallo = await MensajeDeFalloAsync(operacion.WaitAsync(EsperaMaximaCongelado));
            Task<string[]> todos = Task.WhenAll(execs);
            bool isExecsTerminados = await Task.WhenAny(todos, Task.Delay(EsperaMaximaCongelado)) == todos;
            string[] desenlaces = isExecsTerminados ? await todos : ["sin terminar"];
            Peticion peticion = gestor.BuscarPeticion(id);
            ResultadoComando siguiente = await herramientas.EjecutarAsync(destino, "echo siguiente", esperarSegundos: 20).ComoComando();
            salida.WriteLine($"canales exec: {canales}; carga por canal: {carga}; {medida}");
            foreach (string desenlace in desenlaces)
                salida.WriteLine($"canal exec: {desenlace}");

            // Assert: lo mismo que en la escritura grande con el servidor sin leer, de arriba.
            _ = entrada.Should().Contain("no se envió").And.Contain("ssh_disconnect");
            _ = duracionEntrada.Should().BeLessThan(TimeSpan.FromSeconds(5));
            if (isEscrituraArchivo)
                _ = string.Concat(cancelado.Content.OfType<TextContentBlock>().Select(b => b.Text)).Should().Contain("interna de ssh_write_file").And.Contain("estado: Ejecutando")
                    .And.Contain("ssh_cancel no puede interrumpir").And.Contain("ssh_disconnect");
            else
            {
                ResultadoComando comando = ResultadoDosBloques.Decodificar(cancelado);
                _ = comando.Estado.Should().Be(EstadoPeticionEnum.Ejecutando);
                _ = comando.Aviso.Should().Contain("ssh_cancel no puede interrumpir").And.Contain("ssh_disconnect");
            }

            _ = isDesconectado.Should().BeTrue();
            _ = duracionDesconexion.Should().BeLessThan(TimeSpan.FromSeconds(8));
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            if (isEscrituraArchivo)
                _ = fallo.Should().Contain(id).And.NotContain("no se ha modificado").And.NotContain("No se llegó a ejecutar");
            _ = isExecsTerminados.Should().BeTrue("los canales exec atascados terminan al cerrarse la conexión");
            _ = siguiente.Salida.Should().Be("siguiente\n");
            _ = _sshd.Sshd.ConexionesAceptadas().Should().Be(aceptadas + 1);
        }

        // Entrada de un canal exec que no da nada hasta que se suelta y después da 'total' bytes tan deprisa como se lean: el
        // canal se abre y su comando arranca con el servidor vivo, y los datos salen después, todos a la vez.
        private sealed class EntradaRetenida(int total, TimeSpan tope) : Stream
        {
            private readonly object _candado = new();
            private bool _isSoltada;
            private int _restantes = total;
            private volatile bool _isEsperando;

            // Ya se está leyendo: el canal está abierto y el servidor aceptó el comando.
            public bool IsEsperando => _isEsperando;

            public void Soltar()
            {
                lock (_candado)
                {
                    _isSoltada = true;
                    Monitor.PulseAll(_candado);
                }
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                lock (_candado)
                {
                    _isEsperando = true;
                    if (!_isSoltada && !Monitor.Wait(_candado, tope))
                        throw new TimeoutException($"La entrada retenida no se soltó en {tope.TotalSeconds:0} s.");
                }

                int leidos = Math.Min(count, _restantes);
                buffer.AsSpan(offset, leidos).Fill((byte)'a');
                _restantes -= leidos;
                return leidos;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        // Con el servidor congelado, una escritura al shell que el sistema acepta entera (lo más común desde que el núcleo
        // ajusta los búferes del socket) termina, y el fallo se ve después: el shell no confirma que empezó el comando.
        // ssh_input lo dice al momento sin enviar nada; ssh_cancel envía Ctrl+C, cierra el canal al no responder y vuelve
        // acotado diciéndolo; ssh_disconnect vuelve y la siguiente llamada reconecta.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CongeladoConUnaEscrituraAlShellAceptadaPorElSistema_InputAvisaCancelVuelveYLaSiguienteReconecta(bool isEscrituraArchivo)
        {
            // Arrange: ssh_write_file envía el contenido en base64 dentro de su script, así que lleva la mitad de la carga.
            OpcionesNativeSsh opciones = Opciones(TimeSpan.FromSeconds(15)) with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) };
            await using GestorSesiones gestor = Gestor(opciones);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            _ = await herramientas.EjecutarAsync(destino, "true").ComoComando();
            SesionShell sesion = gestor.ListarSesiones().Single();
            string[] propios = _sshd.Sshd.ProcesosDeConexion();
            int aceptadas = _sshd.Sshd.ConexionesAceptadas();
            int carga = CargaSinLectura.QueEntra(sesion);
            string relleno = new('a', isEscrituraArchivo ? carga / 2 : carga);
            Task operacion;
            string id;
            string entrada;
            TimeSpan duracionEntrada;
            CallToolResult cancelado;
            TimeSpan duracionCancelacion;
            bool isDesconectado;
            TimeSpan duracionDesconexion;

            // Act
            try
            {
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', propios)}");
                operacion = isEscrituraArchivo
                    ? herramientas.EscribirArchivoAsync(destino, Path.Combine(_sshd.Directorio, "destino.txt"), relleno, overwrite: true)
                    : herramientas.EjecutarAsync(destino, $": {relleno}; echo grande", timeoutSegundos: 60, esperarSegundos: 0).ComoComando();
                await CargaSinLectura.EsperarEscrituraAceptadaAsync(sesion, () => sesion.PeticionActual is { IsComandoEnviado: true }, TimeSpan.FromSeconds(15));
                id = sesion.PeticionActual!.IdTexto;
                Stopwatch reloj = Stopwatch.StartNew();
                entrada = await MensajeDeFalloAsync(herramientas.EnviarEntradaAsync(id, "x", esperarSegundos: 0).ComoComando().WaitAsync(EsperaMaximaCongelado));
                duracionEntrada = reloj.Elapsed;
                reloj.Restart();
                cancelado = await herramientas.CancelarAsync(id).WaitAsync(EsperaMaximaCongelado);
                duracionCancelacion = reloj.Elapsed;
                // La respuesta de ssh_cancel es la de ese momento: el final de la cancelación (sin el servidor, que sigue
                // congelado) se espera antes de ssh_disconnect, que si no la cerraría él («La sesión se cerró…»).
                await gestor.BuscarPeticion(id).Finalizacion.WaitAsync(EsperaMaximaCongelado);
                reloj.Restart();
                Task<ResultadoAccion> desconexion = herramientas.DesconectarAsync(destino);
                isDesconectado = await Task.WhenAny(desconexion, Task.Delay(EsperaMaximaCongelado)) == desconexion;
                duracionDesconexion = reloj.Elapsed;
            }
            finally
            {
                _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', propios)}");
            }

            string fallo = await MensajeDeFalloAsync(operacion.WaitAsync(EsperaMaximaCongelado));
            Peticion peticion = gestor.BuscarPeticion(id);
            await peticion.Finalizacion.WaitAsync(EsperaMaximaCongelado);
            ResultadoComando siguiente = await herramientas.EjecutarAsync(destino, "echo siguiente", esperarSegundos: 20).ComoComando();

            // Assert: la entrada se rechaza en local (no espera al servidor); la cancelación tarda la espera tras Ctrl+C y la del
            // cierre del canal (1 s cada una), y su aviso es el del canal cerrado sin confirmar, no el de la escritura atascada.
            // ssh_cancel espera unos segundos y responde con el estado de ese momento (Cancelado cuando termina): con el grupo de
            // hilos ocupado la recuperación puede pasar de esa espera y la respuesta dar Ejecutando. Lo prometido, que termine
            // cancelada y con ese aviso, se mira en la petición; la respuesta, si ya dice Cancelado, dice lo mismo.
            _ = entrada.Should().Contain("No se envió la entrada").And.Contain("aún no ha confirmado que lo empezó");
            _ = duracionEntrada.Should().BeLessThan(TimeSpan.FromSeconds(3));
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = peticion.Aviso.Should().Contain("se envió Ctrl+C al proceso").And.Contain("se cerró el canal del shell, pero el servidor no confirmó el cierre").And.Contain("ssh_disconnect")
                .And.NotContain("ssh_cancel no puede interrumpir");
            if (isEscrituraArchivo)
            {
                string respuesta = string.Concat(cancelado.Content.OfType<TextContentBlock>().Select(b => b.Text));
                _ = respuesta.Should().Contain("interna de ssh_write_file").And.Match(r => r.Contains("estado: Cancelado", StringComparison.Ordinal) || r.Contains("estado: Ejecutando", StringComparison.Ordinal));
                if (respuesta.Contains("estado: Cancelado", StringComparison.Ordinal))
                    _ = respuesta.Should().Contain("se envió Ctrl+C al proceso").And.Contain("se cerró el canal del shell, pero el servidor no confirmó el cierre");
            }
            else
            {
                ResultadoComando comando = ResultadoDosBloques.Decodificar(cancelado);
                _ = comando.Estado.Should().BeOneOf(EstadoPeticionEnum.Cancelado, EstadoPeticionEnum.Ejecutando);
                if (comando.Estado == EstadoPeticionEnum.Cancelado)
                    _ = comando.Aviso.Should().Contain("se envió Ctrl+C al proceso").And.Contain("se cerró el canal del shell, pero el servidor no confirmó el cierre").And.Contain("ssh_disconnect");
            }

            _ = duracionCancelacion.Should().BeLessThan(TimeSpan.FromSeconds(6));
            _ = isDesconectado.Should().BeTrue();
            _ = duracionDesconexion.Should().BeLessThan(TimeSpan.FromSeconds(8));
            // El script llegó entero al shell congelado: no se sabe qué hizo, así que no se afirma que el archivo no cambiara.
            if (isEscrituraArchivo)
                _ = fallo.Should().Contain(id).And.NotContain("no se ha modificado").And.NotContain("No se llegó a ejecutar");
            _ = siguiente.Salida.Should().Be("siguiente\n");
            _ = _sshd.Sshd.ConexionesAceptadas().Should().Be(aceptadas + 1);
        }

        [Fact]
        public async Task CongeladoAlReabrirElShell_ElComandoVenceASuTiempoYElSiguienteFuncionaSinShellHuerfano()
        {
            // Arrange: SSH.NET abandonaría la apertura del shell a los 3 s; el siguiente comando debe abrir uno nuevo.
            OpcionesNativeSsh opciones = Opciones(TimeSpan.FromSeconds(3));
            await using GestorSesiones gestor = Gestor(opciones);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            _ = await herramientas.EjecutarAsync(destino, "true").ComoComando();
            _ = herramientas.ReiniciarShell(destino);
            string[] propios = _sshd.Sshd.ProcesosDeConexion();
            int aceptadas = _sshd.Sshd.ConexionesAceptadas();
            ResultadoComando primero;
            TimeSpan duracion;

            // Act: congelado 6 s; el comando tiene 2 s.
            try
            {
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', propios)}");
                Stopwatch reloj = Stopwatch.StartNew();
                primero = await herramientas.EjecutarAsync(destino, "echo uno", timeoutSegundos: 2, esperarSegundos: 20).ComoComando().WaitAsync(EsperaMaximaCongelado);
                duracion = reloj.Elapsed;
                await EsperarHastaAsync(reloj, TimeSpan.FromSeconds(6));
            }
            finally
            {
                _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', propios)}");
            }

            ResultadoComando segundo = await herramientas.EjecutarAsync(destino, "echo dos", esperarSegundos: 20).ComoComando();
            await Task.Delay(500);
            int abiertas = _sshd.SesionesAbiertas();

            // Assert
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = primero.Aviso.Should().Contain("no llegó a enviarse");
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(5));
            _ = segundo.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = segundo.Salida.Should().Be("dos\n");
            _ = abiertas.Should().Be(1);
            _ = _sshd.Sshd.ContarLineasLog("no more sessions").Should().Be(0);
            _ = _sshd.Sshd.ConexionesAceptadas().Should().Be(aceptadas);
        }
    }
}

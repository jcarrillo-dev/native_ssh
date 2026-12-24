using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Entrada
{
    // La escritura atascada en SSH.NET es la del propio ssh_input (servidor
    // congelado, con una entrada que no cabe en el camino sin que nadie lea, CargaSinLectura.QueBloquea; o servidor sano
    // con el terminal en modo raw y un proceso que no lee, que agota la ventana del canal). ssh_cancel cancelaba en su
    // propio hilo la continuación del bucle, que esperaba sin límite al candado de escritura retenido por esa entrada: no
    // volvía hasta un ssh_disconnect. Y la entrada, al fallar después, decía que el comando «no admite entrada». Ahora
    // ssh_cancel vuelve en unos segundos sin enviar Ctrl+C (diciendo que el proceso sigue y que ssh_disconnect lo libera) y
    // la entrada falla con su causa real.
    // Después, sin ssh_disconnect, el comando siguiente esperaba a que pasara la
    // entrada y se escribía en la entrada del proceso cancelado (o se ejecutaba en el shell anidado en el que acababa ese
    // proceso). Ahora ese shell queda abandonado y el comando siguiente abre otro sobre la misma conexión.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd se libera en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class EntradaAtascadaTests : IAsyncLifetime
    {
        // Duración propia para reconocer el proceso de la prueba entre los que cuelgan de su sshd.
        private const string Proceso = "sleep 119.25";

        private static readonly TimeSpan EsperaMaxima = TimeSpan.FromSeconds(30);

        private readonly SshdPropio _sshd = new("LogLevel DEBUG");

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _sshd.Sshd.MatarDescendientes(o => o == Proceso);
            _sshd.Dispose();
            return Task.CompletedTask;
        }

        private static string Lineas(int bytes, char caracter)
        {
            StringBuilder texto = new(bytes);
            while (texto.Length < bytes)
                _ = texto.Append(caracter, 99).Append('\n');
            return texto.ToString();
        }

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

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task EntradaPropiaAtascada_CancelVuelveSinCtrlCYLaEntradaDiceLaCausaReal(bool isCongelado)
        {
            // Arrange
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) };
            await using GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            _ = await herramientas.EjecutarAsync(destino, "export NS_ENTRADA=si", esperarSegundos: 20).ComoComando();
            SesionShell sesion = gestor.ListarSesiones().Single();
            string[] propios = _sshd.Sshd.ProcesosDeConexion();
            int aceptadas = _sshd.Sshd.ConexionesAceptadas();
            ResultadoComando comando = await herramientas.EjecutarAsync(destino, isCongelado ? $"printf '%s_%s' en marcha; {Proceso}" : $"stty raw -echo; printf '%s_%s' en marcha; {Proceso}", timeoutSegundos: 200, esperarSegundos: 0).ComoComando();
            // En marcha en el servidor (la marca la da su salida; partida en la orden para que no la dé el eco): lo que se teclee
            // después le llega al proceso, con el terminal ya en crudo.
            await EsperasPrueba.EsperarSalidaAsync(gestor, comando.Id, "en_marcha");
            string texto = new('b', isCongelado ? CargaSinLectura.QueBloquea(sesion) : 6 * 1024 * 1024);
            Task<string> entrada;
            ResultadoComando cancelado;
            TimeSpan duracionCancelacion;
            bool isDesconectado;

            // Act
            try
            {
                if (isCongelado)
                    _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', propios)}");
                entrada = Task.Run(() => MensajeDeFalloAsync(herramientas.EnviarEntradaAsync(comando.Id, texto, esperarSegundos: 0).ComoComando()));
                await EsperasPrueba.EsperarHastaAsync(() => sesion.SegundosEnEscritura >= SesionShell.UmbralAvisoEscrituraBloqueada.TotalSeconds, TimeSpan.FromSeconds(15));
                Stopwatch reloj = Stopwatch.StartNew();
                cancelado = await herramientas.CancelarAsync(comando.Id).ComoComando().WaitAsync(EsperaMaxima);
                duracionCancelacion = reloj.Elapsed;
                // Cancelada sin el servidor (sigue congelado o sin leer): ssh_cancel responde con el estado de ese momento, y
                // con el grupo de hilos ocupado puede ser aún Ejecutando. El final se espera en la petición, antes del cierre.
                await gestor.BuscarPeticion(comando.Id).Finalizacion.WaitAsync(EsperaMaxima);
                Task<ResultadoAccion> desconexion = herramientas.DesconectarAsync(destino);
                isDesconectado = await Task.WhenAny(desconexion, Task.Delay(EsperaMaxima)) == desconexion;
            }
            finally
            {
                if (isCongelado)
                    _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', propios)}");
            }

            string fallo = await entrada.WaitAsync(EsperaMaxima);
            ResultadoComando siguiente = await herramientas.EjecutarAsync(destino, "echo \"v=$NS_ENTRADA\"", esperarSegundos: 20).ComoComando();

            // Assert
            Peticion peticion = gestor.BuscarPeticion(comando.Id);
            _ = duracionCancelacion.Should().BeLessThan(TimeSpan.FromSeconds(6));
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = peticion.Aviso.Should().Contain("no se envió Ctrl+C").And.Contain("sigue en ejecución").And.Contain("ssh_disconnect");
            _ = cancelado.Estado.Should().BeOneOf(EstadoPeticionEnum.Cancelado, EstadoPeticionEnum.Ejecutando);
            if (cancelado.Estado == EstadoPeticionEnum.Cancelado)
                _ = cancelado.Aviso.Should().Contain("no se envió Ctrl+C").And.Contain("sigue en ejecución").And.Contain("ssh_disconnect");
            _ = isDesconectado.Should().BeTrue();
            _ = fallo.Should().Contain("parte de la entrada").And.Contain("ssh_disconnect").And.NotContain("no admite entrada");
            _ = siguiente.Salida.Should().Be("v=\n");
            _ = _sshd.Sshd.ConexionesAceptadas().Should().Be(aceptadas + 1);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task EntradaPropiaAtascada_TrasCancelSinCtrlC_ElSiguienteComandoVaAUnShellNuevoYNoALaEntradaDelProceso(bool isCongelado)
        {
            // Arrange: congelado, 'cat' lee en modo canónico (líneas cortas); con el terminal en modo raw, el proceso no lee
            // durante 14 s y la entrada agota la ventana del canal.
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) };
            await using GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            string archivo = Path.Combine(_sshd.Directorio, "entrada_del_proceso.txt");
            _ = await herramientas.EjecutarAsync(destino, "export NS_ENTRADA=si", esperarSegundos: 20).ComoComando();
            SesionShell sesion = gestor.ListarSesiones().Single();
            string[] propios = _sshd.Sshd.ProcesosDeConexion();
            int aceptadas = _sshd.Sshd.ConexionesAceptadas();
            ResultadoComando comando = await herramientas.EjecutarAsync(destino, isCongelado ? $"printf '%s_%s' en marcha; cat > '{archivo}'" : $"stty raw -echo; printf '%s_%s' en marcha; sleep 14; cat > '{archivo}'", timeoutSegundos: 200, esperarSegundos: 0).ComoComando();
            // En marcha en el servidor (la marca la da su salida; partida en la orden para que no la dé el eco): lo que se teclee
            // después le llega al proceso, con el terminal ya en crudo.
            await EsperasPrueba.EsperarSalidaAsync(gestor, comando.Id, "en_marcha");
            string texto = isCongelado ? Lineas(CargaSinLectura.QueBloquea(sesion), 'b') : new string('b', 3 * 1024 * 1024);
            Task<string> entrada;
            ResultadoComando cancelado;
            ResultadoComando siguiente;
            bool isEntradaPendienteConElSiguienteTerminado = true;

            // Act
            try
            {
                if (isCongelado)
                    _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', propios)}");
                entrada = Task.Run(() => MensajeDeFalloAsync(herramientas.EnviarEntradaAsync(comando.Id, texto, esperarSegundos: 0).ComoComando()));
                await EsperasPrueba.EsperarHastaAsync(() => sesion.SegundosEnEscritura >= SesionShell.UmbralAvisoEscrituraBloqueada.TotalSeconds, TimeSpan.FromSeconds(15));
                cancelado = await herramientas.CancelarAsync(comando.Id).ComoComando().WaitAsync(EsperaMaxima);
                siguiente = await herramientas.EjecutarAsync(destino, "echo \"v=$NS_ENTRADA\"", timeoutSegundos: 60, esperarSegundos: 0).ComoComando();
                if (isCongelado)
                    await Task.Delay(2000);
                else
                {
                    // Con el servidor sano, el shell nuevo no espera a que pase la entrada atascada en el viejo.
                    _ = await herramientas.LeerSalidaAsync(siguiente.Id, esperarSegundos: 8).ComoComando();
                    isEntradaPendienteConElSiguienteTerminado = !entrada.IsCompleted;
                }
            }
            finally
            {
                if (isCongelado)
                    _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', propios)}");
            }

            // Su salida entera desde el principio: sin el servidor congelado, la lectura de arriba ya la dio, y sin desdeByte se
            // seguiría desde ahí.
            ResultadoComando final = await herramientas.LeerSalidaAsync(siguiente.Id, desdeByte: 0, esperarSegundos: 60).ComoComando();
            string fallo = await entrada.WaitAsync(EsperaMaxima);

            // El shell abandonado se cierra en cuanto pasa la entrada y el servidor libera su sesión: solo queda la del nuevo.
            await EsperasPrueba.EsperarHastaAsync(() => _sshd.SesionesAbiertas() == 1, EsperaMaxima);

            // Assert: el final de la cancelación, en la petición (la respuesta de ssh_cancel es la de ese momento; si ya es la
            // del final, dice lo mismo).
            Peticion peticion = gestor.BuscarPeticion(comando.Id);
            await peticion.Finalizacion.WaitAsync(EsperaMaxima);
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = peticion.Aviso.Should().Contain("no se envió Ctrl+C").And.Contain("shell nuevo").And.Contain("ssh_disconnect");
            _ = cancelado.Estado.Should().BeOneOf(EstadoPeticionEnum.Cancelado, EstadoPeticionEnum.Ejecutando);
            if (cancelado.Estado == EstadoPeticionEnum.Cancelado)
                _ = cancelado.Aviso.Should().Contain("no se envió Ctrl+C").And.Contain("shell nuevo").And.Contain("ssh_disconnect");
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = final.Salida.Should().Be("v=\n");
            _ = final.Aviso.Should().Contain("recreado");
            _ = isEntradaPendienteConElSiguienteTerminado.Should().BeTrue();
            _ = fallo.Should().Be("sin error");
            _ = new FileInfo(archivo).Length.Should().BeLessThanOrEqualTo(Encoding.UTF8.GetByteCount(texto) + 1, "el comando siguiente no debe llegar a la entrada del proceso cancelado");
            _ = _sshd.Sshd.ConexionesAceptadas().Should().Be(aceptadas);
        }

        // Con el servidor congelado, una entrada que el sistema acepta entera (lo más común desde que el núcleo ajusta los
        // búferes del socket) termina, y ssh_cancel ya no la encuentra en la escritura: envía Ctrl+C, que nadie lee, cierra el
        // canal al no responder y lo dice. El comando siguiente va a un shell nuevo en cuanto el servidor responde, y no a la
        // entrada del proceso cancelado.
        [Fact]
        public async Task EntradaPropiaAceptadaPorElSistema_ConElServidorCongelado_CancelCierraElCanalYElSiguienteComandoVaAUnShellNuevo()
        {
            // Arrange: 'cat' lee en modo canónico (líneas cortas).
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) };
            await using GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            string archivo = Path.Combine(_sshd.Directorio, "entrada_del_proceso.txt");
            _ = await herramientas.EjecutarAsync(destino, "export NS_ENTRADA=si", esperarSegundos: 20).ComoComando();
            SesionShell sesion = gestor.ListarSesiones().Single();
            string[] propios = _sshd.Sshd.ProcesosDeConexion();
            int aceptadas = _sshd.Sshd.ConexionesAceptadas();
            ResultadoComando comando = await herramientas.EjecutarAsync(destino, $"printf '%s_%s' en marcha; cat > '{archivo}'", timeoutSegundos: 200, esperarSegundos: 0).ComoComando();
            // En marcha en el servidor (la marca la da su salida; partida en la orden para que no la dé el eco).
            await EsperasPrueba.EsperarSalidaAsync(gestor, comando.Id, "en_marcha");
            string texto = Lineas(CargaSinLectura.QueEntra(sesion), 'b');
            Task<string> entrada;
            ResultadoComando cancelado;
            TimeSpan duracionCancelacion;
            ResultadoComando siguiente;

            // Act: el comando siguiente se lanza con el servidor aún congelado (no puede abrir su shell hasta que responda).
            try
            {
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', propios)}");
                entrada = Task.Run(() => MensajeDeFalloAsync(herramientas.EnviarEntradaAsync(comando.Id, texto, esperarSegundos: 0).ComoComando()));
                await CargaSinLectura.EsperarEscrituraAceptadaAsync(sesion, () => entrada.IsCompleted, TimeSpan.FromSeconds(15));
                Stopwatch reloj = Stopwatch.StartNew();
                cancelado = await herramientas.CancelarAsync(comando.Id).ComoComando().WaitAsync(EsperaMaxima);
                duracionCancelacion = reloj.Elapsed;
                siguiente = await herramientas.EjecutarAsync(destino, "echo \"v=$NS_ENTRADA\"", timeoutSegundos: 60, esperarSegundos: 0).ComoComando();
                Peticion pendiente = gestor.BuscarPeticion(siguiente.Id);
                await EsperasPrueba.EsperarHastaAsync(() => pendiente.Estado != EstadoPeticionEnum.Encolado, EsperaMaxima);
            }
            finally
            {
                _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', propios)}");
            }

            ResultadoComando final = await herramientas.LeerSalidaAsync(siguiente.Id, esperarSegundos: 60).ComoComando();
            string fallo = await entrada.WaitAsync(EsperaMaxima);
            Peticion peticion = gestor.BuscarPeticion(comando.Id);
            await peticion.Finalizacion.WaitAsync(EsperaMaxima);
            // El canal del proceso cancelado se cerró: en cuanto el servidor lo libera, solo queda la sesión del shell nuevo.
            await EsperasPrueba.EsperarHastaAsync(() => _sshd.SesionesAbiertas() == 1, EsperaMaxima);

            // Assert: la cancelación tarda la espera tras Ctrl+C y la del cierre del canal (1 s cada una). ssh_cancel responde con
            // el estado de ese momento (Cancelado cuando termina; con el grupo de hilos ocupado, a veces aún Ejecutando): lo
            // prometido se mira en la petición, y la respuesta, si ya dice Cancelado, dice lo mismo (no el mismo texto: la
            // respuesta añade detrás la sugerencia del detector de antipatrones, aquí por el 'sleep' del comando).
            _ = fallo.Should().Be("sin error");
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = peticion.Aviso.Should().Contain("se envió Ctrl+C al proceso").And.Contain("se cerró el canal del shell").And.Contain("shell nuevo").And.Contain("ssh_disconnect")
                .And.NotContain("no se envió Ctrl+C");
            _ = cancelado.Estado.Should().BeOneOf(EstadoPeticionEnum.Cancelado, EstadoPeticionEnum.Ejecutando);
            if (cancelado.Estado == EstadoPeticionEnum.Cancelado)
                _ = cancelado.Aviso.Should().Contain("se envió Ctrl+C al proceso").And.Contain("se cerró el canal del shell").And.Contain("shell nuevo").And.Contain("ssh_disconnect").And.NotContain("no se envió Ctrl+C");
            _ = duracionCancelacion.Should().BeLessThan(TimeSpan.FromSeconds(6));
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = final.Salida.Should().Be("v=\n");
            _ = final.Aviso.Should().Contain("recreado");
            _ = new FileInfo(archivo).Length.Should().BeLessThanOrEqualTo(Encoding.UTF8.GetByteCount(texto) + 1, "el comando siguiente no debe llegar a la entrada del proceso cancelado");
            _ = _sshd.Sshd.ConexionesAceptadas().Should().Be(aceptadas);
        }

        // Con la ventana del canal agotada, SSH.NET esperaba a que el
        // servidor la ampliara y nadie despertaba esa espera al cerrarse el canal; sin ConnectionInfo.Timeout (ConexionSshNet),
        // ssh_input no volvía hasta ssh_disconnect. Corregido en externo/SSH.NET ("Stop waiting for the remote window when the
        // channel is closed"): la escritura falla en cuanto el servidor cierra el canal.
        [Fact]
        public async Task EntradaPropiaAtascada_ElServidorCierraElCanal_LaEntradaFallaAlMomentoConSuCausa()
        {
            // Arrange: terminal en modo raw y un proceso que no lee: la entrada agota la ventana del canal.
            const string ProcesoQueNoLee = "sleep 119.27";
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            await using GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            _ = await herramientas.EjecutarAsync(destino, "true", esperarSegundos: 20).ComoComando();
            SesionShell sesion = gestor.ListarSesiones().Single();
            int aceptadas = _sshd.Sshd.ConexionesAceptadas();
            ResultadoComando comando = await herramientas.EjecutarAsync(destino, $"stty raw -echo; printf '%s_%s' en marcha; {ProcesoQueNoLee}", timeoutSegundos: 200, esperarSegundos: 0).ComoComando();
            // En marcha en el servidor (la marca la da su salida; partida en la orden para que no la dé el eco): lo que se teclee
            // después le llega al proceso, con el terminal ya en crudo.
            await EsperasPrueba.EsperarSalidaAsync(gestor, comando.Id, "en_marcha");
            Task<string> entrada = Task.Run(() => MensajeDeFalloAsync(herramientas.EnviarEntradaAsync(comando.Id, new string('b', 6 * 1024 * 1024), esperarSegundos: 0).ComoComando()));
            await EsperasPrueba.EsperarHastaAsync(() => sesion.SegundosEnEscritura >= SesionShell.UmbralAvisoEscrituraBloqueada.TotalSeconds, TimeSpan.FromSeconds(15));

            // Act: mueren el proceso y el shell de la sesión, y el servidor cierra el canal.
            try
            {
                _sshd.Sshd.MatarDescendientes(o => o == ProcesoQueNoLee, "KILL", isConPadre: true);
                Stopwatch reloj = Stopwatch.StartNew();
                Task terminada = await Task.WhenAny(entrada, Task.Delay(EsperaMaxima));
                TimeSpan duracion = reloj.Elapsed;
                ResultadoComando siguiente = await herramientas.EjecutarAsync(destino, "echo siguiente", esperarSegundos: 20).ComoComando();

                // Assert
                _ = terminada.Should().BeSameAs(entrada, "ssh_input no debe esperar a ssh_disconnect");
                _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(10));
                _ = (await entrada).Should().Contain("dejó de admitir escrituras").And.Contain("parte de la entrada");
                _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
                _ = siguiente.Salida.Should().Be("siguiente\n");
                _ = _sshd.Sshd.ConexionesAceptadas().Should().Be(aceptadas);
            }
            finally
            {
                _sshd.Sshd.MatarDescendientes(o => o == ProcesoQueNoLee);
            }
        }

        // El historial del bash -i del comando: 'env -i' le quita la biblioteca del home de prueba y, sin HOME, bash tomaría el
        // home real de la cuenta (getpwuid) para su ~/.bash_history.
        private string Historial => Path.Combine(_sshd.Sshd.HomePruebas, $"ns_historial_atascada_{Guid.NewGuid():N}");

        [Fact]
        public async Task EntradaPropiaAtascada_TrasCancelSinCtrlC_ElSiguienteComandoNoSeEjecutaEnUnShellAnidado()
        {
            // Arrange: el proceso cancelado acaba en un shell interactivo (como sudo -i, su o ssh a otra máquina).
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) };
            await using GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            const string Padre = "echo PADRE=$(ps -o comm= -p $PPID)";
            ResultadoComando enLaSesion = await herramientas.EjecutarAsync(destino, Padre, esperarSegundos: 20).ComoComando();
            SesionShell sesion = gestor.ListarSesiones().Single();
            ResultadoComando comando = await herramientas.EjecutarAsync(destino, $"stty raw -echo; printf '%s_%s' en marcha; sleep 14; stty sane -echo; env -i PS1= PS2= TERM=dumb HISTFILE='{Historial}' bash --norc --noprofile -i", timeoutSegundos: 200, esperarSegundos: 0).ComoComando();
            // En marcha en el servidor (la marca la da su salida; partida en la orden para que no la dé el eco): lo que se teclee
            // después le llega al proceso, con el terminal ya en crudo.
            await EsperasPrueba.EsperarSalidaAsync(gestor, comando.Id, "en_marcha");
            Task<string> entrada = Task.Run(() => MensajeDeFalloAsync(herramientas.EnviarEntradaAsync(comando.Id, Lineas(3 * 1024 * 1024, '#'), enter: false, esperarSegundos: 0).ComoComando()));
            await EsperasPrueba.EsperarHastaAsync(() => sesion.SegundosEnEscritura >= SesionShell.UmbralAvisoEscrituraBloqueada.TotalSeconds, TimeSpan.FromSeconds(15));
            ResultadoComando cancelado = await herramientas.CancelarAsync(comando.Id).ComoComando().WaitAsync(EsperaMaxima);

            // Act
            ResultadoComando siguiente = await herramientas.EjecutarAsync(destino, Padre, timeoutSegundos: 60, esperarSegundos: 0).ComoComando();
            ResultadoComando final = await herramientas.LeerSalidaAsync(siguiente.Id, desdeByte: 0, esperarSegundos: 60).ComoComando();
            string fallo = await entrada.WaitAsync(EsperaMaxima);
            Peticion peticion = gestor.BuscarPeticion(comando.Id);
            await peticion.Finalizacion.WaitAsync(EsperaMaxima);
            await EsperasPrueba.EsperarHastaAsync(() => _sshd.SesionesAbiertas() == 1, EsperaMaxima);

            // Assert: el aviso de cómo terminó, en la petición (la respuesta de ssh_cancel puede llegar antes, aún con el de la
            // escritura atascada); si la respuesta ya es la del final, dice lo mismo.
            _ = peticion.Aviso.Should().Contain("no se envió Ctrl+C");
            if (cancelado.Estado.IsFinal())
                _ = cancelado.Aviso.Should().Contain("no se envió Ctrl+C");
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = final.Salida.Should().Be(enLaSesion.Salida, "el comando siguiente debe ejecutarse en el shell de la sesión, no en el proceso cancelado");
            _ = fallo.Should().Be("sin error");
        }
    }
}

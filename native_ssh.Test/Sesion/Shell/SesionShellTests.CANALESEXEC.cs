using FluentAssertions;
using System.Diagnostics;
using System.Linq;
using System.Text;
using NativeSsh.Comun;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion.Shell
{
    public partial class SesionShellTests
    {
        // Sin bash, por la vía exec: el 'bash -c' del comando no existe; 127, nada en stdout y el error del shell de login en stderr.
        [Fact]
        public async Task ServidorSinBash_CanalExec_ElErrorDiceQueFaltaBash()
        {
            // Arrange
            // El guion recibe el script con el 'cd' del principio.
            FabricaFalsa fabrica = new(c => c.EndsWith("\nsin-bash", StringComparison.Ordinal) ? new("ash: bash: not found", 127, IsSinPrograma: true)
                : c.EndsWith("\notro-127", StringComparison.Ordinal) ? new("ash: rg: not found", 127)
                : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("sin-bash", TimeSpan.FromSeconds(10), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;
            ResultadoCanalExec otro = await sesion.EjecutarExecAsync("otro-127", TimeSpan.FromSeconds(10), CancellationToken.None);

            // Assert
            _ = error.Message.Should().Contain("no tiene bash").And.Contain("«ash: bash: not found»").And.Contain("native_ssh lo necesita");
            _ = RespuestaSinBash.IsMensajeSinBash(error.Message).Should().BeTrue();
            _ = otro.CodigoSalida.Should().Be(127, "otro programa que falta no es falta de bash");
        }

        // El 'timeout' de coreutils traduce su mensaje (medido con coreutils 9.12 en es_ES y de): sin bash, con 127 y nada en
        // stdout, el error dice que falta bash y que respondió ese timeout, en cualquier idioma; el mismo error traducido con
        // otro programa no es falta de bash (el error es el de un shell que no llegó al programa).
        [Theory]
        [InlineData("timeout: fallo al ejecutar la orden «bash»: No existe el fichero o el directorio")]
        [InlineData("timeout: der Befehl „bash“ konnte nicht ausgeführt werden: Datei oder Verzeichnis nicht gefunden")]
        [InlineData("timeout: can't execute 'bash': No such file or directory")]
        public async Task ServidorSinBash_CanalExecConElTimeoutTraducido_ElErrorDiceQueFaltaBashYQuienRespondio(string errores)
        {
            // Arrange
            // El stderr tal cual (BytesErrores): el falso solo lleva a stderr las líneas de Salida que empiezan como las de ash.
            FabricaFalsa fabrica = new(c => c.EndsWith("\nsin-bash", StringComparison.Ordinal) ? new(string.Empty, 127, BytesErrores: Encoding.UTF8.GetBytes(errores + "\n"), IsSinPrograma: true)
                : c.EndsWith("\notro-127", StringComparison.Ordinal) ? new(string.Empty, 127, BytesErrores: Encoding.UTF8.GetBytes("timeout: fallo al ejecutar la orden «rg»: No existe el fichero o el directorio\n"), IsSinPrograma: true)
                : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("sin-bash", TimeSpan.FromSeconds(10), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;
            NativeSshException otro = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("otro-127", TimeSpan.FromSeconds(10), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("no tiene bash (el timeout con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «" + errores + "»)").And.Contain("native_ssh lo necesita");
            _ = RespuestaSinBash.IsMensajeSinBash(error.Message).Should().BeTrue();
            _ = RespuestaSinBash.IsMensajeSinBash(otro.Message).Should().BeFalse("otro programa que falta no es falta de bash: " + otro.Message);
        }

        // Un servidor que anuncia OpenSSH for Windows no recibe ningún canal exec, tenga el shell que tenga (Git Bash, el
        // bash de WSL, cmd, PowerShell): se rechaza antes de abrirlo y no se ejecuta nada.
        [Fact]
        public async Task ServidorWindows_CanalExec_SeRechazaSinAbrirlo()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { IsServidorWindows = true };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("echo hola", TimeSpan.FromSeconds(10), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("es Windows (OpenSSH for Windows)").And.Contain("tampoco con bash").And.Contain("No se ejecutó nada");
            _ = RespuestaWindows.IsMensajeWindows(error.Message).Should().BeTrue();
            _ = fabrica.Ultima!.ComandosExec.Should().BeEmpty("no se abre el canal");
            _ = sesion.CanalesExecActivos.Should().Be(0);
        }

        // El programa del canal exec vio el bash de Git Bash, MSYS2 o Cygwin (sin la versión de OpenSSH for Windows: un
        // sshd de Cygwin o MSYS2) y salió sin ejecutar nada: el error lo dice, nunca un resultado.
        [Fact]
        public async Task CanalExecConElBashDeWindows_ElErrorLoDice()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nleer", StringComparison.Ordinal) ? new("", ConstructorComandoExec.CodigoWindows, IsSinPrograma: true, BytesErrores: Encoding.UTF8.GetBytes(ConstructorComandoExec.MarcaWindows + "\n")) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("leer", TimeSpan.FromSeconds(10), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("su bash es de Git Bash, MSYS2 o Cygwin").And.Contain("No se ejecutó la orden pedida ni nada del usuario: solo el shell del servidor que la lanza (con la parte de su perfil que ese shell lea) y la comprobación de native_ssh, que hay que hacer en el bash del servidor para saberlo.").And.NotContain("No se ejecutó nada");
            _ = RespuestaWindows.IsMensajeWindows(error.Message).Should().BeTrue();
        }

        // El servidor rechaza la petición exec: falla en seguida y lo dice, con el mensaje genérico (un servidor Windows, donde la
        // causa medida era la longitud, ya no llega a pedir el canal: ServidorWindows_CanalExec_SeRechazaSinAbrirlo). El servidor
        // falso rechaza los comandos de más de 4500 caracteres: más que uno corto (más de 3500 con el programa de los canales
        // exec) y menos que el rechazado.
        [Fact]
        public async Task CanalExecConLaPeticionRechazada_FallaEnSeguidaYDiceQueNoSeEjecutoNada()
        {
            // Arrange
            const int caracteres = 32_701;
            FabricaFalsa fabrica = new(Guion) { MaxCaracteresComandoExec = 4500 };
            await using SesionShell sesion = Crear(fabrica);
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("echo " + new string('x', caracteres), TimeSpan.FromSeconds(30), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;
            ResultadoCanalExec corto = await sesion.EjecutarExecAsync("echo corto", TimeSpan.FromSeconds(10), CancellationToken.None);

            // Assert
            _ = reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
            _ = error.Message.Should().Contain("rechazó la petición exec").And.Contain(" caracteres").And.Contain("No se ejecutó nada");
            _ = error.Message.Should().NotContain("no cabe en la línea de órdenes");
            _ = RespuestaWindows.IsMensajeWindows(error.Message).Should().BeFalse();
            _ = corto.CodigoSalida.Should().Be(0);
            _ = sesion.CanalesExecActivos.Should().Be(0);
        }

        // Sin la marca de inicio y sin señales de Windows ni de un servidor sin bash: el shell de login terminó sin arrancar el
        // programa (p. ej. un 'exit' en ~/.bashrc, con código 0 y nada escrito, o tras escribir algo). Error que lo dice, nunca
        // el resultado como si fuera del script.
        [Theory]
        [InlineData(false, "", 0, "")]
        [InlineData(false, "", 0, "/ruta/falsa")]
        [InlineData(false, "aviso del perfil\n", 1, "")]
        [InlineData(false, "3>& was unexpected at this time.\r\n", 1, "")]
        public async Task CanalExecSinMarcaDeInicio_ElShellDeLoginTerminoAntes_ErrorYNoElResultado(bool isWindows, string errores, int codigo, string salida)
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nleer", StringComparison.Ordinal) ? new(salida, codigo, BytesErrores: Encoding.UTF8.GetBytes(errores), IsSinPrograma: true) : Guion(c)) { IsServidorWindows = isWindows };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("leer", TimeSpan.FromSeconds(10), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("terminó antes de ejecutar la orden de native_ssh").And.Contain("~/.bashrc").And.Contain("no hay resultado")
                .And.NotContain("/ruta/falsa");
            _ = error.Message.Contains("aviso del perfil", StringComparison.Ordinal).Should().Be(errores.StartsWith("aviso", StringComparison.Ordinal));
            _ = sesion.CanalesExecActivos.Should().Be(0);
        }

        // El error de un canal exec sin marcas no dice que ssh_exec no funciona. Con el shell de ssh_exec ya abierto (un
        // 'exit' que solo actúa sin terminal interactivo: '[ -z "$PS1" ] && exit'), dice que sigue abierto y que sirve para
        // reparar ~/.bashrc; sin él, que funciona si el 'exit' solo actúa sin terminal y, si no, hay que repararlo por otra vía.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CanalExecSinMarcas_ElErrorNoDiceQueSshExecNoFuncionaSiEstaAbierto(bool isShellAbierto)
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nleer", StringComparison.Ordinal) ? new("", 0, IsSinPrograma: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);
            if (isShellAbierto)
                _ = await EjecutarAsync(sesion, "echo hola");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("leer", TimeSpan.FromSeconds(10), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = sesion.IsShellInicializado.Should().Be(isShellAbierto);
            _ = error.Message.Should().Contain("terminó antes de ejecutar la orden de native_ssh").And.NotContain("ni el shell de ssh_exec");
            _ = isShellAbierto
                ? error.Message.Should().Contain("el shell con terminal de ssh_exec sigue abierto").And.Contain("ssh_replace_file_content").And.NotContain("otra vía")
                : error.Message.Should().Contain("solo actúa cuando no hay terminal interactivo").And.Contain("otra vía");
        }

        // Un canal exec con entrada (la vía de reserva de ssh_upload_file) que termina con 0 sin leer toda la entrada: sin la marca
        // de inicio, quien no la leyó fue el shell de login, que salió antes del programa, y el error lo dice; con la marca, el
        // error del canal, como antes (con las dos marcas, como el programa de verdad: solo la de stderr es la salida perdida).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CanalExecConEntradaSinLeer_SinMarcaDiceQueElShellSalioAntes(bool isConMarca)
        {
            // Arrange
            byte[] errores = isConMarca ? Encoding.UTF8.GetBytes(ConexionFalsa.MarcaErroresPrograma + "\n") : [];
            ResultadoCanalExec resultado = new(0, null, ReadOnlyMemory<byte>.Empty, errores, false, isConMarca);
            FabricaFalsa fabrica = new(Guion) { ErrorFlujo = new EntradaSinLeerException("El comando terminó con código 0 sin leer toda la entrada.", resultado, new IOException("Broken pipe")) };
            await using SesionShell sesion = Crear(fabrica);
            using MemoryStream entrada = new(new byte[1024]);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecConFlujoAsync("dd of=x", entrada, null, static _ => { }, TimeSpan.FromSeconds(10), null, CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Contains("terminó antes de ejecutar la orden de native_ssh", StringComparison.Ordinal).Should().Be(!isConMarca);
            _ = error.Message.Contains("sin leer toda la entrada", StringComparison.Ordinal).Should().Be(isConMarca);
            _ = sesion.CanalesExecActivos.Should().Be(0);
        }

        // Una salida por encima del tope llega sin nada (tampoco la marca): es el tope, que dice quien lee, no un shell que salió.
        [Fact]
        public async Task CanalExecSinMarcaPorElTope_DevuelveElTope()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nenorme", StringComparison.Ordinal) ? new(new string('x', 2 * 1024 * 1024)) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            ResultadoCanalExec resultado = await sesion.EjecutarExecAsync("enorme", TimeSpan.FromSeconds(10), CancellationToken.None);

            // Assert
            _ = resultado.HasExcedidoTope.Should().BeTrue();
        }

        // WS2: el programa del canal exec sale con CodigoComandoTruncado y su marca si no le llegaron todos los argumentos (el
        // servidor cortó la línea de órdenes): no se ejecutó nada y el error lo dice, sin devolver el código como del script.
        [Fact]
        public async Task CanalExec_ComandoTruncadoPorElServidor_ElErrorLoDiceYQueNoSeEjecutoNada()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\ntruncado", StringComparison.Ordinal) ? new(ConstructorComandoExec.MarcaTruncado, ConstructorComandoExec.CodigoComandoTruncado)
                : c.EndsWith("\notro-97", StringComparison.Ordinal) ? new("Error: otra cosa", ConstructorComandoExec.CodigoComandoTruncado)
                : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("truncado", TimeSpan.FromSeconds(10), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;
            ResultadoCanalExec otro = await sesion.EjecutarExecAsync("otro-97", TimeSpan.FromSeconds(10), CancellationToken.None);

            // Assert
            _ = error.Message.Should().Contain("truncó el comando").And.Contain("No se ejecutó nada").And.Contain(" caracteres");
            _ = otro.CodigoSalida.Should().Be(ConstructorComandoExec.CodigoComandoTruncado, "el código sin la marca es del script");
        }

        // La marca de inicio del programa en stderr (antes que nada del script) no llega a quien lee el resultado, ni lo que el
        // shell de login escribiera antes (el aviso de un perfil hacía fallar una búsqueda sin coincidencias).
        [Fact]
        public async Task CanalExec_QuitaLaMarcaDeInicioYLoAnteriorDeLosErrores()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\ncon-marca", StringComparison.Ordinal) ? new($"{ConexionFalsa.MarcaErroresPrograma}\nhola\nError: uno", 3)
                : c.EndsWith("\ncon-ruido", StringComparison.Ordinal) ? new($"Error: ruido del login\n{ConexionFalsa.MarcaErroresPrograma}\nError: dos", 0)
                : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            ResultadoCanalExec conMarca = await sesion.EjecutarExecAsync("con-marca", TimeSpan.FromSeconds(10), CancellationToken.None);
            ResultadoCanalExec conRuido = await sesion.EjecutarExecAsync("con-ruido", TimeSpan.FromSeconds(10), CancellationToken.None);

            // Assert
            _ = Encoding.UTF8.GetString(conMarca.Errores.Span).Should().Be("Error: uno\n");
            _ = Encoding.UTF8.GetString(conMarca.Salida.Span).Should().Be("hola");
            _ = conMarca.CodigoSalida.Should().Be(3);
            _ = Encoding.UTF8.GetString(conRuido.Errores.Span).Should().Be("Error: dos\n");
        }

        // Un perfil que cierra o redirige stderr ('exec 2>/dev/null', 'exec 2>&-', un 'tee' con '2>&1') sin terminar el shell de
        // login: solo llega la marca de stdout, y el programa sí arrancó. Antes era el error «terminó antes de ejecutar la orden»
        // aunque se hubiera ejecutado (y borrado lo que tocara).
        [Theory]
        [InlineData("hola", 0)]
        [InlineData("", 0)]
        [InlineData("", 1)]
        public async Task CanalExec_SoloConLaMarcaDeStdout_ElProgramaArranco(string salida, int codigo)
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nsin-stderr", StringComparison.Ordinal) ? new(salida, codigo, IsSinMarcaErrores: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            ResultadoCanalExec resultado = await sesion.EjecutarExecAsync("sin-stderr", TimeSpan.FromSeconds(10), CancellationToken.None);

            // Assert
            _ = (resultado.CodigoSalida, Encoding.UTF8.GetString(resultado.Salida.Span), resultado.Errores.Length).Should().Be((codigo, salida, 0));
        }

        // Sin ninguna de las dos marcas, el error lleva su causa (IsSinMarcaInicio) para quien tenga un efecto: no sabe si se hizo.
        [Fact]
        public async Task CanalExec_SinNingunaMarca_ElErrorLoIdentifica()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nnada", StringComparison.Ordinal) ? new("", 0, IsSinPrograma: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Exception? error = await Record.ExceptionAsync(() => sesion.EjecutarExecAsync("nada", TimeSpan.FromSeconds(10), CancellationToken.None));

            // Assert
            _ = error.Should().NotBeNull();
            _ = SesionShell.IsSinMarcaInicio(error!).Should().BeTrue();
        }

        [Fact]
        public async Task Exec_AlCerrarLaSesion_TerminaConErrorYNoAbreOtraConexion()
        {
            // Arrange
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("", 0, ComportamientoFalsoEnum.Colgado));
            SesionShell sesion = Crear(fabrica);
            Task<ResultadoCanalExec> enCurso = sesion.EjecutarExecAsync("sleep 100", TimeSpan.FromSeconds(30), CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => sesion.CanalesExecActivos == 1);

            // Act
            await sesion.DisposeAsync();
            NativeSshException error = (await FluentActions.Awaiting(() => enCurso).Should().ThrowAsync<NativeSshException>()).Which;
            NativeSshException tardio = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("se cerró");
            _ = tardio.Message.Should().Contain("está cerrada");
            _ = fabrica.Conexiones.Should().Be(1);
            _ = fabrica.Ultima!.IsConectada.Should().BeFalse();
        }

        [Fact]
        public async Task Exec_SiLaSesionSeCierraAlIrAUsarLaConexion_DiceQueSeCerroEnLugarDeUnErrorCrudo()
        {
            // Arrange: la lectura obtiene la conexión y, antes de usarla, ssh_disconnect cierra la sesión y la libera.
            FabricaFalsa fabrica = new(Guion);
            SesionShell sesion = Crear(fabrica);
            _ = await sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None);
            fabrica.Ultima!.AlConsultarConexion = () => sesion.DisposeAsync().AsTask().GetAwaiter().GetResult();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("se cerró").And.Contain("ssh_disconnect").And.NotContain("disposed");
            _ = sesion.CanalesExecActivos.Should().Be(0);
        }

        [Fact]
        public async Task Exec_CancelacionDelLlamante_PropagaOperationCanceledYLiberaElCupo()
        {
            // Arrange
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("", 0, ComportamientoFalsoEnum.Colgado));
            await using SesionShell sesion = Crear(fabrica);
            using CancellationTokenSource cancelacion = new(TimeSpan.FromMilliseconds(200));

            // Act & Assert: el cupo se libera cuando el canal termina de cerrarse, justo después de la cancelación.
            _ = await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("sleep 100", TimeSpan.FromSeconds(30), cancelacion.Token))
                .Should().ThrowAsync<OperationCanceledException>();
            await EsperasPrueba.EsperarHastaAsync(() => sesion.CanalesExecActivos == 0, TimeSpan.FromSeconds(2));
        }

        [Fact]
        public async Task Exec_AperturaColgada_FallaAlCancelarYNoLiberaElCupoHastaQueElCanalSeCierra()
        {
            // Arrange: la apertura de los canales exec no responde ni atiende el token (SSH.NET con el servidor congelado).
            using SemaphoreSlim apertura = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoAperturaExec = apertura };
            await using SesionShell sesion = Crear(fabrica);
            using CancellationTokenSource cancelacion = new(TimeSpan.FromMilliseconds(300));
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            Task<ResultadoCanalExec>[] colgadas = [.. Enumerable.Range(0, SesionShell.MaxCanalesExecSimultaneos).Select(_ => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(30), cancelacion.Token))];
            foreach (Task<ResultadoCanalExec> colgada in colgadas)
                _ = await FluentActions.Awaiting(() => colgada.WaitAsync(Limite)).Should().ThrowAsync<OperationCanceledException>();
            TimeSpan espera = reloj.Elapsed;
            int activosTrasCancelar = sesion.CanalesExecActivos;
            using CancellationTokenSource cancelacionQuinta = new(TimeSpan.FromMilliseconds(300));
            _ = await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(30), cancelacionQuinta.Token).WaitAsync(Limite))
                .Should().ThrowAsync<OperationCanceledException>();
            int maximoEnLaConexion = fabrica.Ultima!.MaxExecSimultaneos;
            _ = apertura.Release(SesionShell.MaxCanalesExecSimultaneos + 1);
            await EsperasPrueba.EsperarHastaAsync(() => sesion.CanalesExecActivos == 0);
            ResultadoCanalExec siguiente = await sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None).WaitAsync(Limite);

            // Assert: el quinto ni llega a la conexión mientras los cuatro abandonados siguen abriéndose.
            _ = espera.Should().BeLessThan(TimeSpan.FromSeconds(3));
            _ = activosTrasCancelar.Should().Be(SesionShell.MaxCanalesExecSimultaneos);
            _ = maximoEnLaConexion.Should().Be(SesionShell.MaxCanalesExecSimultaneos);
            _ = siguiente.CodigoSalida.Should().Be(0);
        }

        [Fact]
        public async Task Exec_QueVenceSinConfirmarseLaApertura_NoPrometeElPlazoRemoto()
        {
            // Arrange: el servidor no confirma la apertura del canal (SSH.NET con el servidor congelado o sin leer).
            using SemaphoreSlim apertura = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoAperturaExec = apertura };
            await using SesionShell sesion = Crear(fabrica);

            // Act: límite local de 1 s + 3 s.
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = apertura.Release();

            // Assert
            _ = error.Message.Should().Contain("no terminó en 1 s").And.Contain("sin que el servidor confirmara la apertura").And.Contain("no se sabe si el comando llegó a arrancar")
                .And.NotContain("como mucho al vencer su plazo");
            _ = error.IsOrdenPedidaSinResultado.Should().BeTrue("con la apertura ya pedida, la orden pudo llegar al servidor");
            _ = error.InnerException.Should().BeNull("ssh_info y ssh_logs siguen sin el $HOME medido si el error de su canal no la tiene");
        }

        [Fact]
        public async Task Exec_QueVenceEsperandoCupoRetenidoPorAperturasSinConfirmar_NoPrometeElPlazoRemoto()
        {
            // Arrange: cuatro lecturas abandonadas cuyas aperturas el servidor no confirma retienen todo el cupo.
            using SemaphoreSlim apertura = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoAperturaExec = apertura };
            await using SesionShell sesion = Crear(fabrica);
            Task<ResultadoCanalExec>[] abandonadas = [.. Enumerable.Range(0, SesionShell.MaxCanalesExecSimultaneos).Select(_ => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(1), CancellationToken.None))];
            foreach (Task<ResultadoCanalExec> abandonada in abandonadas)
                _ = await FluentActions.Awaiting(() => abandonada.WaitAsync(TimeSpan.FromSeconds(10))).Should().ThrowAsync<NativeSshException>();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = apertura.Release(SesionShell.MaxCanalesExecSimultaneos + 1);
            await EsperasPrueba.EsperarHastaAsync(() => sesion.CanalesExecActivos == 0);
            ResultadoCanalExec siguiente = await sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None).WaitAsync(Limite);

            // Assert: dice cuántas siguen sin confirmar y no promete el plazo remoto; al confirmarse, el cupo vuelve.
            _ = error.Message.Should().Contain("sin llegar a obtener canal").And.Contain($"{SesionShell.MaxCanalesExecSimultaneos} de ellos con la apertura aún sin confirmar")
                .And.Contain("ssh_disconnect").And.NotContain("como mucho hasta el plazo");
            _ = error.InnerException.Should().BeNull();
            _ = error.IsOrdenPedidaSinResultado.Should().BeFalse("sin canal, la orden no se pidió");
            _ = siguiente.CodigoSalida.Should().Be(0);
        }

        [Fact]
        public async Task Exec_QueVenceConLaAperturaConfirmada_PrometeElPlazoRemoto()
        {
            // Arrange: el canal se abre y el comando no termina.
            using SemaphoreSlim bloqueo = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoExec = bloqueo };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("no terminó en 1 s").And.Contain("como mucho al vencer su plazo").And.NotContain("confirmara");
            _ = error.IsOrdenPedidaSinResultado.Should().BeTrue("la orden se pidió");
            _ = error.InnerException.Should().BeNull("ssh_info y ssh_logs siguen sin el $HOME medido si el error de su canal no la tiene");
        }

        [Fact]
        public async Task Exec_QueVenceEsperandoLaConexion_DiceQueNoLlegoAObtenerCanal()
        {
            // Arrange: la conexión no termina de establecerse antes que el límite local de la lectura (1 s + 3 s).
            using SemaphoreSlim conexion = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoConexion = conexion };
            await using SesionShell sesion = Crear(fabrica, Opciones() with { TimeoutConexion = TimeSpan.FromSeconds(30) });
            NativeSshException error;

            try
            {
                // Act
                error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(1), CancellationToken.None))
                    .Should().ThrowAsync<NativeSshException>()).Which;
            }
            finally
            {
                _ = conexion.Release();
            }

            // Assert
            _ = error.Message.Should().Contain("no terminó en 1 s").And.Contain("sin llegar a obtener canal").And.Contain("conexión").And.NotContain("canal exec se cierra");
            _ = error.InnerException.Should().BeNull();
            _ = error.IsOrdenPedidaSinResultado.Should().BeFalse("sin canal, la orden no se pidió");
        }

        [Fact]
        public async Task Exec_ErrorDelCanal_SeConvierteEnNativeSshException()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            fabrica.ErrorAlConectar = new InvalidOperationException("sin red");
            fabrica.Ultima!.Caer();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert: falló antes de abrir el canal (al reconectar), así que la orden no se pidió.
            _ = error.Message.Should().Contain("sin red");
            _ = error.IsOrdenPedidaSinResultado.Should().BeFalse("el canal no llegó a abrirse: la orden no se pidió");
        }
    }
}

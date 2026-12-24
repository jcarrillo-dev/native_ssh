using FluentAssertions;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using NativeSsh.Comun;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    public partial class SesionShellTests
    {
        [Fact]
        public async Task LoginLentoConReadline_ElPrimerComandoSeEjecutaDeVerdad()
        {
            // Arrange: el login tarda más que el reenvío (2 s) y luego ejecuta la línea original y el reenvío.
            FabricaFalsa fabrica = new(Guion, login: LoginFalsoEnum.LentoConReadline, retrasoLogin: TimeSpan.FromMilliseconds(2300));
            await using SesionShell sesion = Crear(fabrica, Opciones(timeoutInicializacionSegundos: 6));

            // Act
            Peticion primera = await EjecutarAsync(sesion, "export NS_X=1");
            Peticion segunda = await EjecutarAsync(sesion, "dos");

            // Assert
            _ = primera.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(primera).Should().Be("eco:export NS_X=1\n");
            _ = Texto(segunda).Should().Be("eco:dos\n");
            _ = fabrica.Ultima!.Comandos.Should().Equal(["export NS_X=1", "dos"]);
            _ = fabrica.Ultima.CanalActual!.MarcadoresInicializacion.Should().Be(2);
            _ = fabrica.Ultima.CanalActual.Sincronizaciones.Should().Be(1);
        }

        [Fact]
        public async Task LoginQueComeLaInicializacion_ElReenvioYLaSincronizacionBastan()
        {
            // Arrange: el login se traga la primera escritura; solo se ejecuta el reenvío.
            FabricaFalsa fabrica = new(Guion, login: LoginFalsoEnum.ComeInicializacion, retrasoLogin: TimeSpan.FromMilliseconds(300));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion primera = await EjecutarAsync(sesion, "uno");

            // Assert
            _ = primera.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(primera).Should().Be("eco:uno\n");
            _ = fabrica.Ultima!.CanalActual!.MarcadoresInicializacion.Should().Be(1);
            _ = fabrica.Ultima.CanalActual.Sincronizaciones.Should().Be(1);
        }

        [Fact]
        public async Task SinReenvio_NoSeEnviaLineaDeSincronizacion()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion primera = await EjecutarAsync(sesion, "uno");

            // Assert
            _ = Texto(primera).Should().Be("eco:uno\n");
            _ = fabrica.Ultima!.CanalActual!.MarcadoresInicializacion.Should().Be(1);
            _ = fabrica.Ultima.CanalActual.Sincronizaciones.Should().Be(0);
        }

        [Fact]
        public async Task CapturaPath_ConRuidoQueEsBase64Antes_NoAceptaUnPathCorrupto()
        {
            // Arrange: otro proceso escribe en el terminal justo antes de la salida de la captura.
            FabricaFalsa fabrica = new(Guion) { PathLogin = "/opt/herramientas/bin:/usr/bin", RuidoAntesCapturaPath = "QUJD\n" };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            _ = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = sesion.PathLogin.Should().Be("/opt/herramientas/bin:/usr/bin");
        }

        [Fact]
        public async Task CapturaPath_ConRuidoAntesYDespues_SeLeeEntreSusMarcadores()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion)
            {
                PathLogin = "/opt/mi dir/bin:/usr/bin",
                RuidoAntesCapturaPath = "Mensaje de difusión: reinicio a las 22:00\n",
                RuidoTrasCapturaPath = "[1]+  Hecho    sleep 1\n"
            };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            _ = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = sesion.PathLogin.Should().Be("/opt/mi dir/bin:/usr/bin");
        }

        [Theory]
        [InlineData("/usr/bin:bin", "entrada relativa")]
        [InlineData("/usr/bin::/bin", "entrada vacía")]
        [InlineData("/usr/bin:", "entrada vacía")]
        [InlineData("/usr/bin:/opt/a\u0007b", "caracteres de control")]
        [InlineData("", "PATH vacío")]
        public async Task CapturaPath_PathNoValido_SeDescartaYSeRegistra(string path, string motivo)
        {
            // Arrange
            using LoggerPrueba logger = new();
            FabricaFalsa fabrica = new(Guion) { PathLogin = path };
            await using SesionShell sesion = Crear(fabrica, logger: logger);

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert: el shell funciona igual; los canales exec usarán el PATH de sshd.
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = sesion.PathLogin.Should().BeNull();
            _ = logger.Entradas.Should().ContainSingle(e => e.Evento == 31 && e.Nivel == LogLevel.Warning).Which.Mensaje.Should().Contain(motivo);
        }

        // Una entrada relativa larga del PATH del login (cabe en la captura, de hasta 16 KiB) se cita en el aviso del log tapada
        // con los secretos de la sesión y acotada como los demás textos libres del servidor (256 caracteres y «…»), sin dejar el
        // principio de un secreto que cruza el corte. Antes iba entera y sin tapar hasta el proveedor de logs.
        [Fact]
        public async Task CapturaPath_EntradaRelativaLarga_SeCitaTapadaYAcotada()
        {
            // Arrange
            const string Secreto = "Qz7Wv-3Kx-Lp9Rm";
            using LoggerPrueba logger = new();
            FabricaFalsa fabrica = new(Guion) { PathLogin = $"/usr/bin:{new string('x', 240)}{Secreto}{new string('y', 8000)}" };
            await using SesionShell sesion = Crear(fabrica, logger: logger);
            _ = sesion.Secretos.Registrar(System.Text.Encoding.UTF8.GetBytes(Secreto));

            // Act
            _ = await EjecutarAsync(sesion, "hola");

            // Assert
            string mensaje = logger.Entradas.Should().ContainSingle(e => e.Evento == 31).Which.Mensaje;
            using (new FluentAssertions.Execution.AssertionScope())
            {
                _ = mensaje.Should().Contain("entrada relativa ('xxx").And.Contain("…')");
                _ = mensaje.Length.Should().BeLessThan(600, "acotada a 256 caracteres de la entrada");
                for (int inicio = 0; inicio + 4 <= Secreto.Length; inicio++)
                    _ = mensaje.Should().NotContain(Secreto.Substring(inicio, 4), $"ningún trozo del secreto desde el carácter {inicio}");
            }
        }

        [Fact]
        public async Task CapturaPath_PathQueNoEsUtf8_SeDescartaYSeRegistra()
        {
            // Arrange
            using LoggerPrueba logger = new();
            FabricaFalsa fabrica = new(Guion) { BytesPathLogin = [.. "/usr/bin:/opt/"u8, 0xFF, .. "x"u8] };
            await using SesionShell sesion = Crear(fabrica, logger: logger);

            // Act
            _ = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = sesion.PathLogin.Should().BeNull();
            _ = logger.Entradas.Should().ContainSingle(e => e.Evento == 31).Which.Mensaje.Should().Contain("UTF-8");
        }

        [Fact]
        public async Task CadaShellNuevo_GuardaUnTestigoDistinto()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            string primero = fabrica.Ultima!.CanalActual!.IdentidadActual;

            // Act
            sesion.SolicitarReset();
            Peticion tras = await EjecutarAsync(sesion, "hola");
            string segundo = fabrica.Ultima.CanalActual!.IdentidadActual;

            // Assert
            _ = tras.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = primero.Split(' ')[2].Should().MatchRegex("^[0-9a-f]{32}$");
            _ = segundo.Split(' ')[2].Should().MatchRegex("^[0-9a-f]{32}$").And.NotBe(primero.Split(' ')[2]);
        }

        // Sin bash, el shell de login responde al 'exec bash' de la inicialización y sale; el error lo dice en
        // lugar de «se cerró durante la inicialización», y no se guarda: el comando siguiente vuelve a intentarlo.
        // Fallo intermitente de HerramientasShellSinAbrirTests: un shell de login que sale antes de la primera escritura
        // (sin bash, escribe su error y cierra al momento) daba «No se pudo escribir en el shell», sin lo que escribió; es el
        // mismo cierre en la inicialización que cuando sale tras recibirla, y el error lo dice igual.
        [Fact]
        public async Task ServidorSinBash_ElShellSaleAntesDeLaPrimeraEscritura_ElErrorDiceQueFaltaBash()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { TextoLogin = "-ash: bash: not found\r\n", IsSaleAlAbrir = true };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion primero = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = primero.Aviso.Should().Contain("no tiene bash").And.Contain("-ash: bash: not found").And.NotContain("No se pudo escribir");
            _ = primero.IsComandoEnviado.Should().BeFalse("el comando no llegó al shell");
        }

        // Si la primera escritura falla porque cayó la conexión (y con ella el canal), el error dice
        // que se perdió la conexión, no que el shell se cerró (p. ej. por un 'exit' en el perfil).
        [Fact]
        public async Task ConexionQueCaeAntesDeLaPrimeraEscritura_ElErrorDiceQueSePerdioLaConexion()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { IsCaeTrasAbrirShell = true };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion primero = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = primero.Aviso.Should().Contain("Se perdió la conexión").And.NotContain("se cerró durante la inicialización");
        }

        [Fact]
        public async Task ServidorSinBash_ElShellSeCierraEnLaInicializacion_ElErrorDiceQueFaltaBashSinCache()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { RespuestaSinBash = "-ash: exec: line 1: bash: not found" };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion primero = await EjecutarAsync(sesion, "hola");
            Peticion segundo = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = primero.Aviso.Should().Contain("no tiene bash").And.Contain("«-ash: exec: line 1: bash: not found»").And.Contain("native_ssh lo necesita")
                .And.NotContain("bash --noediting");
            _ = segundo.Aviso.Should().Be(primero.Aviso);
            _ = RespuestaSinBash.IsMensajeSinBash(primero.Aviso).Should().BeTrue();
            _ = primero.IsComandoEnviado.Should().BeFalse("el comando no llegó al shell");
            _ = fabrica.Ultima!.ShellsAbiertos.Should().Be(2);
        }

        [Fact]
        public async Task ShellQueSeCierraEnLaInicializacionPorOtraCausa_ElErrorIncluyeLoQueEscribioSinElProtocolo()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { RespuestaSinBash = "Cuenta caducada: contacta con el administrador" };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion primero = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = primero.Aviso.Should().Contain("se cerró durante la inicialización").And.Contain("Cuenta caducada: contacta con el administrador»")
                .And.NotContain("exec bash").And.NotContain("no tiene bash");
            _ = RespuestaSinBash.IsMensajeSinBash(primero.Aviso).Should().BeFalse();
            _ = primero.IsComandoEnviado.Should().BeFalse();
        }

        // El error de un shell que no se abre dice todas las herramientas que dependen de él (también ssh_set_cwd y la
        // colocación de ssh_upload_file) y cuenta ssh_download_file entre las que van por un canal aparte (antes solo
        // nombraba ssh_exec, ssh_write_file y ssh_replace_file_content).
        [Fact]
        public async Task ShellQueSeCierraEnLaInicializacion_NombraTodasLasHerramientasQueUsanElShell()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { RespuestaSinBash = "Cuenta caducada: contacta con el administrador" };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion primero = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = primero.Aviso.Should().Contain("Ese shell lo usan ssh_exec, ssh_write_file, ssh_replace_file_content, ssh_set_cwd y la colocación de ssh_upload_file")
                .And.Contain("(ssh_read_file, ssh_search, ssh_find, ssh_list_dir, ssh_stat y ssh_download_file) van por un canal aparte");
        }

        // Lo que escribe el terminal de Windows Server 2025 (OpenSSH for Windows 9.5) al abrir el shell de login, medido con
        // DefaultShell cmd y PowerShell 5.1 (bytes del principio, hasta el eco de la primera línea enviada).
        private const string TerminalCmd = "\e[?9001h\e[?1004h\e[?25l\e[2J\e[m\e[HMicrosoft Windows [Version 10.0.26100.1742]\e]0;C:\\WINDOWS\\system32\\conhost.exe\a\e[?25h\e[?25l\r\n(c) Microsoft Corporation. All rights reserved.\e[4;1Hnsws@WINSRV C:\\Users\\nsws>";
        private const string TerminalPowerShell = "\e[?9001h\e[?1004h\e[?25l\e[2J\e[m\e[HWindows PowerShell\r\nCopyright (C) Microsoft Corporation. All rights reserved.\e[4;1HInstall the latest PowerShell for new features and improvements! https://aka.ms/PSWindows\e]0;C:\\WINDOWS\\system32\\conhost.exe\a\e[?25h";

        // Con un PowerShell traducido o un indicador propio: solo el indicador con la ruta de Windows.
        private const string TerminalIndicador = "\e[?9001h\e[?1004h\e[?25l\e[2J\e[m\e[H\e]0;C:\\WINDOWS\\system32\\conhost.exe\a\e[?25hPS C:\\Users\\nsws> ";

        // Git Bash como shell de login: el mismo prefijo de ConPTY, su título y su indicador, y responde como bash.
        private const string TerminalGitBash = "\e[?9001h\e[?1004h\e[?25l\e[2J\e[m\e[H\e]0;UCRT64:/c/Users/nsws\a\e[?25h\e[32m\r\nnsws@WINSRV \e[35mUCRT64 \e[33m~\e[m\r\n$ ";

        // Un servidor que anunció OpenSSH for Windows se rechaza por esa versión ANTES de abrir el
        // canal del shell, tenga el shell que tenga (cmd, PowerShell, Git Bash, con o sin perfil, mudo o que se cierra): no corre
        // ni el perfil de login. Falla en seguida, con una sola conexión, sin proponer sinPerfil, y lo mismo la segunda vez.
        [Theory]
        [InlineData(TerminalCmd, false)]
        [InlineData(TerminalPowerShell, false)]
        [InlineData(TerminalIndicador, false)]
        [InlineData(TerminalGitBash, false)]
        [InlineData(TerminalGitBash + "\r\nC:\\Users\\nsws> ", false)]
        [InlineData("\e[?9001h\e[?1004h\e[2J", false)]
        [InlineData("\e[?9001h\e[?1004h", true)]
        public async Task ServidorWindows_SeRechazaPorSuVersionSinAbrirElShell(string terminal, bool isSinPerfil)
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { IsServidorWindows = true, RespuestaConPty = terminal };
            await using SesionShell sesion = Crear(fabrica, Opciones(timeoutInicializacionSegundos: 15));
            if (isSinPerfil)
                _ = sesion.SolicitarResetConLimpieza(isSinPerfil: true);
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            Peticion primero = await EjecutarAsync(sesion, "echo hola");
            TimeSpan duracion = reloj.Elapsed;
            Peticion segundo = await EjecutarAsync(sesion, "echo otra");

            // Assert
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = primero.IsComandoEnviado.Should().BeFalse();
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(2));
            _ = primero.Aviso.Should().Be(RespuestaWindows.DescribirServidor(sesion.Destino.Clave)).And.NotContain("perfil").And.NotContain("sinPerfil");
            _ = RespuestaWindows.IsMensajeWindows(primero.Aviso).Should().BeTrue();
            _ = segundo.Aviso.Should().Be(primero.Aviso);
            _ = fabrica.Conexiones.Should().Be(1);
            _ = fabrica.Ultima!.AperturasShell.Should().Be(0, "el canal del shell no se abre: no corre ni el perfil de login");
            _ = fabrica.Ultima.AperturasSinPerfil.Should().Be(0);
            _ = Texto(primero).Should().NotContain("eco:echo hola");
        }

        // Tercera capa contra Windows: un servidor sin la versión de OpenSSH for Windows (un sshd de Cygwin o MSYS2) cuyo bash es de Git
        // Bash, MSYS2 o Cygwin (OSTYPE o uname -s): la captura del shell lo delata antes de ningún comando y se rechaza.
        [Fact]
        public async Task BashDeWindowsSinLaVersion_LaCapturaLoDelata_SeRechazaSinEjecutarElComando()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { IsBashDeWindows = true };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "echo hola");

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = peticion.IsComandoEnviado.Should().BeFalse();
            _ = peticion.Aviso.Should().Contain("es Windows: su bash es de Git Bash, MSYS2 o Cygwin").And.Contain("No se ejecutó la orden pedida ni nada del usuario: solo el shell del servidor que la lanza (con la parte de su perfil que ese shell lea) y la comprobación de native_ssh, que hay que hacer en el bash del servidor para saberlo.").And.NotContain("No se ejecutó nada");
            _ = RespuestaWindows.IsMensajeWindows(peticion.Aviso).Should().BeTrue();
            _ = Texto(peticion).Should().NotContain("eco:echo hola");
            _ = fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("echo hola", StringComparison.Ordinal));
        }

        // Primera capa contra Windows, en el canal sftp: con la versión de OpenSSH for Windows no se abre (ni el exec ni el shell, arriba).
        [Fact]
        public async Task ServidorWindows_CanalSftp_SeRechazaSinAbrirlo()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { IsServidorWindows = true };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.UsarSftpAsync<int>(null, _ => 1, CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(RespuestaWindows.DescribirServidor(sesion.Destino.Clave));
            _ = fabrica.Ultima!.AperturasShell.Should().Be(0);
        }

        // Sin falsos positivos: un servidor que no es Windows no se toma por Windows aunque su perfil imprima lo mismo que cmd o
        // PowerShell.
        [Theory]
        [InlineData(TerminalCmd)]
        [InlineData(TerminalPowerShell)]
        public async Task ConPtyConBash_OServidorQueNoEsWindows_SeInicializaComoSiempre(string terminal)
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { IsServidorWindows = false, RespuestaConPty = terminal };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "echo hola");

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Completado, peticion.Aviso);
            _ = Texto(peticion).Should().Be("eco:echo hola\n");
        }

        // IsShellInicializado (la causa del rechazo de una entrada, HerramientasSsh.MensajeEntradaNoEnviada): falso sin shell y
        // con un shell que no terminó de inicializarse; verdadero en cuanto la inicialización termina.
        [Fact]
        public async Task IsShellInicializado_SoloTrasTerminarLaInicializacion()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            FabricaFalsa sinIdentidad = new(Guion) { IsSinIdentidad = true };
            await using SesionShell sesion = Crear(fabrica);
            await using SesionShell fallida = Crear(sinIdentidad);
            bool isAntes = sesion.IsShellInicializado;

            // Act
            Peticion hola = await EjecutarAsync(sesion, "hola");
            _ = await EjecutarAsync(fallida, "hola");

            // Assert
            _ = isAntes.Should().BeFalse();
            _ = hola.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = sesion.IsShellInicializado.Should().BeTrue();
            _ = fallida.IsShellInicializado.Should().BeFalse();
        }

        [Fact]
        public async Task InicializacionSinIdentidadDelShell_FallaConMensajePropioYCierraElCanal()
        {
            // Arrange: sin $$ ni $PPID no se podría detectar un shell anidado tras Ctrl+C.
            FabricaFalsa fabrica = new(Guion) { IsSinIdentidad = true };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion hola = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = hola.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = hola.Aviso.Should().Contain("identificador de proceso");
            _ = fabrica.Ultima!.CanalActual!.IsDispuesto.Should().BeTrue();
            _ = sesion.IsShellActivo.Should().BeFalse();
        }

        [Fact]
        public async Task InicializacionQueNoTerminaASuTiempo_LaPistaNombraLasCausasPosibles()
        {
            // Arrange: un login que tarda más que el plazo de inicialización y se come lo que recibe mientras tanto.
            FabricaFalsa fabrica = new(Guion, login: LoginFalsoEnum.ComeInicializacion, retrasoLogin: TimeSpan.FromSeconds(5));
            await using SesionShell sesion = Crear(fabrica, Opciones(timeoutInicializacionSegundos: 1));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = peticion.Aviso.Should().Contain("no completó la inicialización en 1 s").And.Contain("login").And.Contain("no respondió");
        }

        // Lo que el shell escribió mientras no terminaba de inicializarse dice por qué (un perfil que pregunta algo, un
        // menú): el error lo da, sin el eco del propio protocolo.
        [Fact]
        public async Task InicializacionQueNoTerminaASuTiempo_DiceLoUltimoQueEscribioElShell()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion, login: LoginFalsoEnum.ComeInicializacion, retrasoLogin: TimeSpan.FromSeconds(5))
            {
                TextoLogin = "Aviso legal: pulsa Intro para aceptar las condiciones\r\n> "
            };
            await using SesionShell sesion = Crear(fabrica, Opciones(timeoutInicializacionSegundos: 1));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = peticion.Aviso.Should().Contain("no completó la inicialización en 1 s").And.Contain("lo último que escribió").And.Contain("pulsa Intro para aceptar las condiciones");
            _ = peticion.Aviso.Should().NotContain("exec bash").And.NotContain("__ns_");
        }

        // zsh sin ningún archivo de arranque abre su asistente para usuarios nuevos (zsh-newuser-install), que espera una tecla
        // y se come la inicialización (medido con zsh 5.9 en Debian 13): el error lo nombra y da la salida, crear ~/.zshrc con
        // el shell sin perfil, que no pasa por el asistente.
        [Fact]
        public async Task InicializacionConElAsistenteDeZshParaUsuariosNuevos_ElErrorLoNombraYDiceComoSalir()
        {
            // Arrange: el texto que escribe zsh 5.9 (Debian 13) en el terminal, con sus secuencias de escape.
            FabricaFalsa fabrica = new(Guion, login: LoginFalsoEnum.ComeInicializacion, retrasoLogin: TimeSpan.FromSeconds(5))
            {
                TextoLogin = "\u001b[H\u001b[2J\u001b[3JThis is the Z Shell configuration function for new users,\r\nzsh-newuser-install.\r\n"
                    + "You are seeing this message because you have no zsh startup files\r\n(the files .zshenv, .zprofile, .zshrc, .zlogin in the directory\r\n"
                    + "~).  This function can help you with a few settings that should\r\nmake your use of the shell easier.\r\n\r\nYou can:\r\n\r\n"
                    + "(q)  Quit and do nothing.  The function will be run again next time.\r\n\r\n(0)  Exit, creating the file ~/.zshrc containing just a comment.\r\n"
                    + "     That will prevent this function being run again.\r\n\r\n(1)  Continue to the main menu.\r\n\r\n"
                    + "(2)  Populate your ~/.zshrc with the configuration recommended\r\n     by the system administrator and exit (you will need to edit\r\n"
                    + "     the file by hand, if so desired).\r\n\r\n--- Type one of the keys in parentheses --- "
            };
            await using SesionShell sesion = Crear(fabrica, Opciones(timeoutInicializacionSegundos: 1));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = peticion.Aviso.Should().Contain("zsh-newuser-install").And.Contain("~/.zshrc").And.Contain("sinPerfil=true").And.Contain("ssh_write_file")
                .And.Contain("ssh_exec, ssh_write_file, ssh_replace_file_content, ssh_set_cwd y la colocación de ssh_upload_file no funcionan con ese shell");
            _ = peticion.Aviso.Should().NotContain("le falta bash");
        }
    }
}

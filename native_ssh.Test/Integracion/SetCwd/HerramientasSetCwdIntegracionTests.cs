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
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.SetCwd
{
    // ssh_set_cwd contra un sshd real: lo que dice el error sobre el directorio de trabajo es lo que queda de verdad en el
    // shell, en las herramientas de lectura y en C#.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class HerramientasSetCwdIntegracionTests : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_setcwd_int_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private (HerramientasSsh Herramientas, string Destino) Crear(string configuracion = "")
        {
            _sshd = new SshdPropio(configuracion);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(
                _sshd.Sshd.Fabrica(opciones),
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            return (new HerramientasSsh(_gestor, opciones), _sshd.Sshd.Destino.Clave);
        }

        private string? DirectorioDeLaSesion(string destino) =>
            _gestor!.ListarSesiones().FirstOrDefault(s => s.Destino.Clave == destino)?.DirectorioTrabajo;

        private static async Task<string> PwdDelShellAsync(HerramientasSsh herramientas, string destino)
        {
            ResultadoComando resultado = await herramientas.EjecutarAsync(destino, "printf '%s' \"$PWD\" | command base64 -w0", 30, 30).ComoComando();
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Completado, resultado.Aviso);
            return Encoding.UTF8.GetString(Convert.FromBase64String(resultado.Salida.Trim()));
        }

        // La validación de set_cwd(Y) espera en la cola detrás de un comando y ssh_disconnect la cancela: la sesión ya no
        // existe y la siguiente herramienta abre una conexión nueva en $HOME. El error lo dice y no afirma que el
        // directorio siga siendo X.
        [Fact]
        public async Task DisconnectDuranteLaValidacion_DiceQueLaSesionSeCerroYLaProximaEmpiezaEnHome()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x")).FullName;
            string y = Directory.CreateDirectory(Path.Combine(_directorio, "y")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            _ = await herramientas.EjecutarAsync(destino, "sleep 30", 60, 0).ComoComando();
            Task<ResultadoDirectorioTrabajo> fijar = herramientas.FijarDirectorioAsync(destino, y);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarPeticiones().Any(p => p.Estado == EstadoPeticionEnum.Encolado && p.Comando.Contains("pwd -P", StringComparison.Ordinal)), TimeSpan.FromSeconds(10));

            // Act
            _ = await herramientas.DesconectarAsync(destino);
            Exception? error = await Record.ExceptionAsync(() => fijar);
            string pwd = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should()
                .EndWith($"La sesión con {destino} se cerró mientras tanto (ssh_disconnect) y con ella se olvidó el directorio de trabajo: la próxima herramienta abrirá una conexión nueva en $HOME (~).")
                .And.NotContain("sigue siendo").And.NotContain("ssh_reset_shell");
            _ = pwd.Should().Be(_sshd!.Sshd.HomePruebas);
            _ = DirectorioDeLaSesion(destino).Should().BeNull();
        }

        // Una función 'pwd', 'cd' o 'printf' del usuario no cambia el directorio que fija ssh_set_cwd: la validación usa
        // 'command cd', 'command pwd -P' y 'command printf'. Antes, con 'pwd() { echo /etc; }', respondía «fijado a /etc».
        [Theory]
        [InlineData("pwd() { echo /etc; }")]
        [InlineData("cd() { :; }")]
        [InlineData("printf() { :; }")]
        public async Task FuncionDelUsuario_NoCambiaElDirectorioFijado(string definicion)
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "funcion")).FullName;
            ResultadoComando define = await herramientas.EjecutarAsync(destino, definicion, 30, 30).ComoComando();
            _ = define.Estado.Should().Be(EstadoPeticionEnum.Completado, define.Aviso);

            // Act
            ResultadoDirectorioTrabajo fijado = await herramientas.FijarDirectorioAsync(destino, x);

            // Assert
            _ = fijado.Directorio.Should().Be(x);
            _ = DirectorioDeLaSesion(destino).Should().Be(x);
        }

        // Una función 'cd' del usuario tampoco cambia dónde empieza el comando siguiente: el cd al directorio de trabajo que
        // precede a cada comando, el de la captura, el de la recuperación y el de los scripts de escritura usan 'command cd'.
        // Antes, con 'cd() { builtin cd /; }', ssh_set_cwd decía «fijado a X» y C# guardaba X, pero el comando siguiente se
        // ejecutaba en '/'.
        [Fact]
        public async Task FuncionCdDelUsuario_ElComandoSiguienteEmpiezaEnElDirectorioFijado()
        {
            // Arrange
            // HOME de la prueba: si se pierde el directorio, la ruta relativa no escribe en el del usuario que lanza la suite.
            string home = Directory.CreateDirectory(Path.Combine(_directorio, "home")).FullName;
            (HerramientasSsh herramientas, string destino) = Crear($"SetEnv HOME={home}");
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "cd_usuario")).FullName;
            // Con ese HOME (no es el de la cuenta) no hay directorio en que empezar sin ssh_set_cwd: uno fijado para definirla.
            _ = await herramientas.FijarDirectorioAsync(destino, _directorio);
            ResultadoComando define = await herramientas.EjecutarAsync(destino, "cd() { builtin cd /; }", 30, 30).ComoComando();
            _ = define.Estado.Should().Be(EstadoPeticionEnum.Completado, define.Aviso);

            // Act
            ResultadoDirectorioTrabajo fijado = await herramientas.FijarDirectorioAsync(destino, x);
            string pwd = await PwdDelShellAsync(herramientas, destino);
            _ = await herramientas.EscribirArchivoAsync(destino, "ns_relativo.txt", "x\n", overwrite: true);

            // Assert
            _ = fijado.Directorio.Should().Be(x);
            _ = pwd.Should().Be(x);
            _ = File.Exists(Path.Combine(x, "ns_relativo.txt")).Should().BeTrue("la escritura con ruta relativa parte del directorio fijado");
        }

        // Con una función 'printf' del usuario que no imprime nada, el error de una ruta bajo un directorio que no se puede
        // atravesar sigue diciendo cuál es: sin_acceso usa 'command printf'. Antes el error perdía su texto.
        [Fact]
        public async Task FuncionPrintfDelUsuario_ElErrorDeDirectorioNoAtravesableConservaSuTexto()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string bloqueado = Directory.CreateDirectory(Path.Combine(_directorio, "bloqueado")).FullName;
            string sub = Directory.CreateDirectory(Path.Combine(bloqueado, "sub")).FullName;
            File.SetUnixFileMode(bloqueado, UnixFileMode.UserRead);
            ResultadoComando define = await herramientas.EjecutarAsync(destino, "printf() { :; }", 30, 30).ComoComando();
            _ = define.Estado.Should().Be(EstadoPeticionEnum.Completado, define.Aviso);

            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync(destino, sub));

                // Assert
                _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain($"sin permiso para acceder a la ruta: {sub}");
            }
            finally
            {
                File.SetUnixFileMode(bloqueado, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        // Órdenes que ssh_set_cwd ejecuta en el shell de la sesión (export, unset, '[', base64, tr): una función del usuario con
        // ese nombre no hace que C# y el shell difieran. Antes, con 'export() { :; }', respondía «fijado a X» y el shell seguía
        // en $HOME; con un 'tr' que imprime otra ruta, fijaba esa otra; con '[' que devuelve 1, la validación fallaba.
        [Theory]
        [InlineData("export() { :; }")]
        [InlineData("unset() { :; }")]
        [InlineData("tr() { builtin printf '%s' L3RtcA==; }")]
        [InlineData("base64() { builtin printf '%s' L3RtcA==; }")]
        [InlineData("[() { return 1; }")]
        public async Task OrdenesDelShellRedefinidas_SetCwdYElShellCoinciden(string definicion)
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "ordenes")).FullName;
            ResultadoComando define = await herramientas.EjecutarAsync(destino, definicion + "; true", 30, 30).ComoComando();
            _ = define.Estado.Should().Be(EstadoPeticionEnum.Completado, define.Aviso);

            // Act
            ResultadoDirectorioTrabajo fijado = await herramientas.FijarDirectorioAsync(destino, x);
            string pwdFijado = await PwdDelShellAsync(herramientas, destino);
            ResultadoDirectorioTrabajo enHome = await herramientas.FijarDirectorioAsync(destino, "");
            string pwdHome = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = fijado.Directorio.Should().Be(x);
            _ = pwdFijado.Should().Be(x);
            _ = enHome.Directorio.Should().BeNull();
            _ = pwdHome.Should().Be(_sshd!.Sshd.HomePruebas);
            _ = DirectorioDeLaSesion(destino).Should().BeNull();
        }

        // Una función 'eval' que no evalúa lo que recibe alcanza al '"eval"' con que el shell ejecuta lo que imprime el lector de
        // la carga (fallo cerrado, medido en la matriz): ssh_set_cwd no se ejecuta, lo dice con la causa, C# sigue sin
        // directorio y nada corre en x; ssh_reset_shell lo arregla.
        [Fact]
        public async Task FuncionEvalDelUsuario_SetCwdNoSeEjecutaYCsYShellCoinciden()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "ordenes_eval")).FullName;
            ResultadoComando define = await herramientas.EjecutarAsync(destino, "eval() { :; }; true", 30, 30).ComoComando();
            _ = define.Estado.Should().Be(EstadoPeticionEnum.Completado, define.Aviso);

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync(destino, x));
            _ = herramientas.ReiniciarShell(destino);
            string pwd = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("NO se ejecutó").And.Contain("función 'eval'");
            _ = DirectorioDeLaSesion(destino).Should().BeNull();
            _ = pwd.Should().Be(_sshd!.Sshd.HomePruebas);
        }

        // Con 'dirname' o 'readlink' del usuario, el error de una ruta bajo un directorio no atravesable sigue nombrándolo.
        [Theory]
        [InlineData("dirname() { builtin echo /; }")]
        [InlineData("readlink() { builtin echo /; }")]
        public async Task DirnameOReadlinkDelUsuario_ElErrorDeDirectorioNoAtravesableEsCorrecto(string definicion)
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string bloqueado = Directory.CreateDirectory(Path.Combine(_directorio, "bloq_dn")).FullName;
            string sub = Directory.CreateDirectory(Path.Combine(bloqueado, "sub")).FullName;
            File.SetUnixFileMode(bloqueado, UnixFileMode.UserRead);
            ResultadoComando define = await herramientas.EjecutarAsync(destino, definicion + "; true", 30, 30).ComoComando();
            _ = define.Estado.Should().Be(EstadoPeticionEnum.Completado, define.Aviso);

            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync(destino, sub));

                // Assert
                _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain($"sin permiso para acceder a la ruta: {sub} (el directorio {bloqueado} no se puede atravesar)");
            }
            finally
            {
                File.SetUnixFileMode(bloqueado, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        // Volver a $HOME con un 'pwd' que falla (el builtin desactivado y un 'pwd' del PATH que sale con 1): el reset solo vacía
        // la variable, así que responde «restablecido» y el shell, C# y el comando siguiente están en $HOME. Antes el 'pwd'
        // final daba código 1 con la variable ya vacía: ssh_set_cwd decía que seguía en X mientras el shell estaba en $HOME.
        [Fact]
        public async Task VolverAHomeConUnPwdQueFalla_RestableceYCsYShellCoinciden()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x_pwd")).FullName;
            string bin = Directory.CreateDirectory(Path.Combine(_directorio, "bin_pwd")).FullName;
            string pwdQueFalla = Path.Combine(bin, "pwd");
            File.WriteAllText(pwdQueFalla, "#!/bin/sh\nexit 1\n");
            ArchivoEjecutable.Reinstalar(pwdQueFalla, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            ResultadoComando sinPwd = await herramientas.EjecutarAsync(destino, $"enable -n pwd; PATH={bin}:$PATH; true", 30, 30).ComoComando();
            _ = sinPwd.Estado.Should().Be(EstadoPeticionEnum.Completado, sinPwd.Aviso);

            // Act
            ResultadoDirectorioTrabajo resultado = await herramientas.FijarDirectorioAsync(destino, "");
            string pwd = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = resultado.Directorio.Should().BeNull();
            _ = resultado.Mensaje.Should().StartWith("Directorio de trabajo persistente restablecido a $HOME (~).");
            _ = pwd.Should().Be(_sshd!.Sshd.HomePruebas);
            _ = DirectorioDeLaSesion(destino).Should().BeNull();
        }

        // Volver a $HOME con __NS_CWD de solo lectura: antes 'unset' fallaba, el shell seguía en X y ssh_set_cwd decía
        // que native_ssh seguía en X. __NS_CWD ya no es del protocolo (el directorio de native_ssh vive en C# y la entrada de
        // cada comando entra en él): una variable del usuario de solo lectura con ese nombre no impide nada. Se restablece, y
        // C#, el shell y el comando siguiente están en $HOME.
        [Fact]
        public async Task VolverAHomeConLaVariableDeSoloLectura_RestableceYCsYShellCoinciden()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x12")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            ResultadoComando soloLectura = await herramientas.EjecutarAsync(destino, "readonly __NS_CWD", 30, 30).ComoComando();
            _ = soloLectura.Estado.Should().Be(EstadoPeticionEnum.Completado, soloLectura.Aviso);

            // Act
            ResultadoDirectorioTrabajo resultado = await herramientas.FijarDirectorioAsync(destino, "");
            string pwd = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = resultado.Directorio.Should().BeNull();
            _ = resultado.Mensaje.Should().Be("Directorio de trabajo persistente restablecido a $HOME (~).");
            _ = pwd.Should().Be(_sshd!.Sshd.HomePruebas);
            _ = DirectorioDeLaSesion(destino).Should().BeNull();
        }

        // Volver a $HOME con un builtin desactivado ('enable -n'): ssh_set_cwd lee cómo quedó la variable. Sin 'export' el unset
        // la vacía y responde «restablecido» (antes, un 'export' detrás salía con 127 con la variable ya vacía y el shell en
        // $HOME, y ssh_set_cwd decía que seguía en X). En los dos, C# y el shell coinciden.
        // Las líneas del protocolo no usan ningún builtin del shell de la sesión que se pueda desactivar (antes, con 'unset'
        // desactivado la cola no podía limpiar sus variables y el shell se cerraba): el comando termina como siempre.
        [Theory]
        [InlineData("export")]
        [InlineData("unset")]
        public async Task VolverAHomeConUnBuiltinDesactivado_CsYShellCoinciden(string builtin)
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, $"x_{builtin}")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            ResultadoComando desactivado = await herramientas.EjecutarAsync(destino, $"enable -n {builtin}; true", 30, 30).ComoComando();
            _ = desactivado.Estado.Should().Be(EstadoPeticionEnum.Completado, desactivado.Aviso);

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync(destino, ""));
            // El envoltorio de cada comando usa 'command unset' (sin él, su error se mezclaría con la salida que se lee); volver a
            // activarlo no toca ni __NS_CWD ni el directorio del shell.
            _ = (await herramientas.EjecutarAsync(destino, $"enable {builtin}; true", 30, 30).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            string pwd = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = error.Should().BeNull();
            _ = pwd.Should().Be(_sshd!.Sshd.HomePruebas);
            _ = DirectorioDeLaSesion(destino).Should().BeNull();
        }

        // Un shell que miente con el código de salida (servidor hostil): ssh_set_cwd no se fía del código de la orden, sino de
        // lo que lee de __NS_CWD en el mismo comando. Una función 'command' que devuelve 1 tras borrar la variable: el shell
        // está en $HOME y ssh_set_cwd lo dice (antes decía que seguía en X con el shell ya en $HOME).
        [Fact]
        public async Task VolverAHomeConUnaFuncionCommandQueMiente_RestableceYCsYShellCoinciden()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x_command")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            ResultadoComando define = await herramientas.EjecutarAsync(destino, "command() { builtin command \"$@\"; local rc=$?; [ \"${1-}:${2-}\" = \"unset:__NS_CWD\" ] && return 1; return $rc; }; true", 30, 30).ComoComando();
            _ = define.Estado.Should().Be(EstadoPeticionEnum.Completado, define.Aviso);

            // Act
            ResultadoDirectorioTrabajo resultado = await herramientas.FijarDirectorioAsync(destino, "");
            string pwd = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = resultado.Directorio.Should().BeNull();
            _ = pwd.Should().Be(_sshd!.Sshd.HomePruebas);
            _ = DirectorioDeLaSesion(destino).Should().BeNull();
        }

        // Con el builtin 'unset' desactivado y un 'unset' del PATH que sale con 0 sin tocar nada: antes la variable seguía con X
        // y ssh_set_cwd lo decía (y antes aún respondía «restablecido» con el shell en X). La vuelta a $HOME ya no usa 'unset'
        // (vacía la variable con una asignación): se restablece, y C# y el shell coinciden en $HOME.
        [Fact]
        public async Task VolverAHomeConUnUnsetExternoQueNoHaceNada_SeRestableceYCsYShellCoinciden()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x_unset_externo")).FullName;
            string bin = Directory.CreateDirectory(Path.Combine(_directorio, "bin_unset")).FullName;
            string unsetExterno = Path.Combine(bin, "unset");
            File.WriteAllText(unsetExterno, "#!/bin/sh\nexit 0\n");
            ArchivoEjecutable.Reinstalar(unsetExterno, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            ResultadoComando desactivado = await herramientas.EjecutarAsync(destino, $"enable -n unset; PATH={bin}:$PATH; true", 30, 30).ComoComando();
            _ = desactivado.Estado.Should().Be(EstadoPeticionEnum.Completado, desactivado.Aviso);

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync(destino, ""));
            _ = (await herramientas.EjecutarAsync(destino, "enable unset; true", 30, 30).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            string pwd = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = error.Should().BeNull();
            _ = pwd.Should().Be(_sshd!.Sshd.HomePruebas);
            _ = DirectorioDeLaSesion(destino).Should().BeNull();
        }

        // El directorio cambia sin pasar por el shell (como ssh_set_cwd en un destino de solo lectura) con __NS_CWD de solo
        // lectura. Antes el comando siguiente llevaba delante el export del directorio de native_ssh, que fallaba (996), y no
        // corría. La entrada de cada comando entra en el directorio de native_ssh y V lo comprueba, sin __NS_CWD: los dos
        // comandos corren en el nuevo (el fijado o $HOME), nunca en el de antes, y ssh_reset_shell abre un shell que empieza
        // en él.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CambioSinShellConLaVariableDeSoloLectura_ElComandoCorreEnElDirectorioDeNativeSsh(bool isAOtroDirectorio)
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, $"x_prefijo_{isAOtroDirectorio}")).FullName;
            string y = Directory.CreateDirectory(Path.Combine(_directorio, $"y_prefijo_{isAOtroDirectorio}")).FullName;
            string? nuevo = isAOtroDirectorio ? y : null;
            string esperado = nuevo ?? _sshd!.Sshd.HomePruebas;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            ResultadoComando soloLectura = await herramientas.EjecutarAsync(destino, "readonly __NS_CWD", 30, 30).ComoComando();
            _ = soloLectura.Estado.Should().Be(EstadoPeticionEnum.Completado, soloLectura.Aviso);
            _gestor!.ObtenerSesion(destino).FijarDirectorio(nuevo);

            // Act
            ResultadoComando primero = await herramientas.EjecutarAsync(destino, "printf 'corrio en %s\\n' \"$PWD\"", 30, 30).ComoComando();
            ResultadoComando segundo = await herramientas.EjecutarAsync(destino, "printf 'corrio en %s\\n' \"$PWD\"", 30, 30).ComoComando();
            ResultadoAccion reset = herramientas.ReiniciarShell(destino);
            string pwd = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.Completado, $"native_ssh está en {nuevo ?? "$HOME"}; salida: {primero.Salida}; aviso: {primero.Aviso}");
            _ = primero.Salida.Should().Be($"corrio en {esperado}\n", "corre en el directorio de native_ssh, no en el de antes");
            _ = segundo.Estado.Should().Be(EstadoPeticionEnum.Completado, segundo.Aviso);
            _ = segundo.Salida.Should().Be($"corrio en {esperado}\n");
            _ = reset.IsHecho.Should().BeTrue(reset.Mensaje);
            _ = pwd.Should().Be(esperado);
            _ = DirectorioDeLaSesion(destino).Should().Be(nuevo);
        }

        // El directorio de ssh_set_cwd desaparece (o deja de poder atravesarse) después de fijarlo. Antes, el 'cd' fallaba en
        // silencio y el comando corría en $HOME con native_ssh creyéndolo en X. Ahora no se ejecuta, el error dice cuál de las
        // dos cosas pasa y cómo salir; ssh_set_cwd con una ruta absoluta sigue sirviendo para salir de ahí.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DirectorioDeTrabajoPerdido_ElComandoNoCorreYElErrorDiceCual(bool isBorrado)
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, $"x_perdido_{isBorrado}")).FullName;
            string y = Directory.CreateDirectory(Path.Combine(_directorio, $"y_perdido_{isBorrado}")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            if (isBorrado)
                Directory.Delete(x);
            else
                File.SetUnixFileMode(x, UnixFileMode.None);

            try
            {
                // Act
                ResultadoComando comando = await herramientas.EjecutarAsync(destino, "printf 'corrio en %s\\n' \"$PWD\"", 30, 30).ComoComando();
                ResultadoDirectorioTrabajo otro = await herramientas.FijarDirectorioAsync(destino, y);
                string pwd = await PwdDelShellAsync(herramientas, destino);

                // Assert
                string causa = isBorrado ? "ya no existe en el servidor" : "existe, pero no se puede entrar en él (no es un directorio, o falta el permiso de paso)";
                _ = comando.Estado.Should().Be(EstadoPeticionEnum.Error, $"native_ssh cree que está en {x}; salida: {comando.Salida}; aviso: {comando.Aviso}");
                _ = comando.Aviso.Should().StartWith($"El comando NO se ejecutó: el directorio de trabajo fijado con ssh_set_cwd ({x}) {causa}");
                _ = comando.Salida.Should().NotContain("corrio en");
                _ = otro.Directorio.Should().Be(y);
                _ = pwd.Should().Be(y);
            }
            finally
            {
                if (!isBorrado)
                    File.SetUnixFileMode(x, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        // Un directorio de encima del fijado pierde el permiso de paso: el directorio sigue existiendo, pero el shell no puede
        // comprobarlo ('[ -e ]' da falso igual que si no existiera; medido con bash). El error no debe afirmar que ya no existe:
        // dice las dos posibilidades. Igual por el shell y por un canal aparte.
        [Fact]
        public async Task DirectorioDeTrabajoPerdido_PadreSinPaso_ElErrorNoAfirmaQueNoExiste()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string padre = Directory.CreateDirectory(Path.Combine(_directorio, "padre_sin_paso")).FullName;
            string x = Directory.CreateDirectory(Path.Combine(padre, "x")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            File.SetUnixFileMode(padre, UnixFileMode.None);

            try
            {
                // Act
                ResultadoComando comando = await herramientas.EjecutarAsync(destino, "printf 'corrio en %s\\n' \"$PWD\"", 30, 30).ComoComando();
                Exception? stat = await Record.ExceptionAsync(async () =>
                {
                    ModelContextProtocol.Protocol.CallToolResult r = await herramientas.ConsultarMetadatosHerramientaAsync(destino, ".");
                    throw new InvalidOperationException(string.Join('\n', r.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(b => b.Text)));
                });

                // Assert
                const string Causa = "ya no existe en el servidor, o no se puede llegar hasta él (falta el permiso de paso en un directorio de encima)";
                _ = comando.Estado.Should().Be(EstadoPeticionEnum.Error, $"salida: {comando.Salida}; aviso: {comando.Aviso}");
                _ = comando.Aviso.Should().StartWith($"El comando NO se ejecutó: el directorio de trabajo fijado con ssh_set_cwd ({x}) {Causa}");
                _ = comando.Salida.Should().NotContain("corrio en");
                _ = stat.Should().BeOfType<NativeSshException>($"ssh_stat respondió: {stat?.Message}").Which.Message.Should().StartWith($"No se ha hecho: el directorio de trabajo fijado con ssh_set_cwd ({x}) {Causa}");
            }
            finally
            {
                File.SetUnixFileMode(padre, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        // Con el directorio perdido, ssh_set_cwd con una ruta relativa no se resuelve contra otro directorio (fallaría en $HOME):
        // se rechaza con el mismo error; ssh_set_cwd("") vuelve a $HOME.
        [Fact]
        public async Task DirectorioDeTrabajoPerdido_SetCwdRelativoSeRechazaYVolverAHomeSirve()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x_perdido_rel")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            Directory.Delete(x);

            // Act
            Exception? relativo = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync(destino, "sub"));
            ResultadoDirectorioTrabajo home = await herramientas.FijarDirectorioAsync(destino, "");
            string pwd = await PwdDelShellAsync(herramientas, destino);

            // Assert
            // La relativa se resuelve en native_ssh contra el directorio fijado, que ya no existe.
            _ = relativo.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain($"la ruta no existe: {x}/sub").And.Contain($"sigue siendo {x}");
            _ = home.Directorio.Should().BeNull();
            _ = pwd.Should().Be(_sshd!.Sshd.HomePruebas);
        }

        // Por los canales aparte (las lecturas), una ruta relativa con el directorio perdido: antes iba contra $HOME (ssh_stat de
        // '.' daba el de $HOME); ahora se rechaza sin ejecutar nada. ssh_replace_file_content con una ruta relativa, igual.
        [Fact]
        public async Task DirectorioDeTrabajoPerdido_LecturaYEdicionRelativasSeRechazan()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x_perdido_lect")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            Directory.Delete(x);

            // Act
            Exception? stat = await Record.ExceptionAsync(async () =>
            {
                ModelContextProtocol.Protocol.CallToolResult r = await herramientas.ConsultarMetadatosHerramientaAsync(destino, ".");
                throw new InvalidOperationException(string.Join('\n', r.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(b => b.Text)));
            });
            Exception? edicion = await Record.ExceptionAsync(() => herramientas.ReemplazarContenidoArchivoAsync(destino, $"ns_no_existe_{Guid.NewGuid():N}.txt", "a", "b"));

            // Assert
            _ = stat.Should().BeOfType<NativeSshException>($"ssh_stat respondió: {stat?.Message}").Which.Message.Should().StartWith($"No se ha hecho: el directorio de trabajo fijado con ssh_set_cwd ({x}) ya no existe en el servidor");
            _ = edicion.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain($"el directorio de trabajo fijado con ssh_set_cwd ({x}) ya no existe en el servidor");
        }

        // ssh_write_file con una ruta relativa y el directorio perdido: no se escribe en ningún sitio (antes, por el 'cd ~' del
        // envoltorio, iba a $HOME; esa conducta no se reproduce aquí porque escribiría en el $HOME real de quien pasa las pruebas).
        [Fact]
        public async Task DirectorioDeTrabajoPerdido_EscrituraRelativaNoSeHace()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x_perdido_esc")).FullName;
            string nombre = $"ns_no_escribir_{Guid.NewGuid():N}.txt";
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            Directory.Delete(x);

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync(destino, nombre, "x", overwrite: true));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain($"el directorio de trabajo fijado con ssh_set_cwd ({x}) ya no existe en el servidor");
            _ = File.Exists(Path.Combine(_sshd!.Sshd.HomePruebas, nombre)).Should().BeFalse();
        }

        // Fijar otro directorio con __NS_CWD de solo lectura: antes el export no la cambiaba y ssh_set_cwd decía que seguía en X
        // (y antes aún respondía «fijado a Y» con el shell en X). __NS_CWD ya no es del protocolo: la fijación entra en Y y V lo
        // comprueba, así que se fija, y C#, el shell y el comando siguiente están en Y.
        [Fact]
        public async Task FijarConLaVariableDeSoloLectura_FijaYCsYShellCoinciden()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x_ro_export")).FullName;
            string y = Directory.CreateDirectory(Path.Combine(_directorio, "y_ro_export")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            ResultadoComando soloLectura = await herramientas.EjecutarAsync(destino, "readonly __NS_CWD", 30, 30).ComoComando();
            _ = soloLectura.Estado.Should().Be(EstadoPeticionEnum.Completado, soloLectura.Aviso);

            // Act
            ResultadoDirectorioTrabajo fijado = await herramientas.FijarDirectorioAsync(destino, y);
            string pwd = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = fijado.Directorio.Should().Be(y);
            _ = fijado.Mensaje.Should().Be($"Directorio de trabajo persistente fijado a: {y}");
            _ = pwd.Should().Be(y);
            _ = DirectorioDeLaSesion(destino).Should().Be(y);
        }

        // Un enlace simbólico a un directorio cuyo nombre lleva un ESC (una secuencia de terminal): 'pwd -P' devuelve ese
        // nombre. ssh_set_cwd no lo fija (fallo cerrado), para que no llegue sin sanear a las respuestas ni mueva el cursor del
        // terminal del modelo; el directorio de trabajo sigue como estaba. (Un salto de línea o un separador sí se admite:
        // FijarDirectorio_RutaConUnSeparadorDeLinea.)
        [SupportedOSPlatform("linux")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task SetCwd_EnlaceAUnDirectorioConCaracterDeControl_NoLoFija()
        {
            // Arrange: un directorio real con un salto de línea en el nombre y un enlace con un nombre normal que apunta a él.
            (HerramientasSsh h, string destino) = Crear();
            string real = Path.Combine(_directorio, "dir\u001bcontrol");
            _ = Directory.CreateDirectory(real);
            string enlace = Path.Combine(_directorio, "enlace");
            _ = Directory.CreateSymbolicLink(enlace, real);
            _ = (await h.FijarDirectorioAsync(destino, _directorio)).Directorio.Should().Be(_directorio);

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.FijarDirectorioAsync(destino, enlace));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("carácter de control").And.Contain($"sigue siendo {_directorio}");
            _ = DirectorioDeLaSesion(destino).Should().Be(_directorio);
        }
    }
}

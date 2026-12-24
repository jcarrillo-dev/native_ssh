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
    // El shell no se cree, se comprueba: un comando anterior puede desactivar las órdenes del protocolo ('enable -n cd',
    // 'enable -n eval', 'enable -n command'). En la familia Red Hat hay de serie un 'cd' (y un 'command', un 'read'…) externo,
    // un script 'builtin cd "$@"' que corre en otro proceso: sale con 0 si el directorio existe y no mueve el shell; aquí se
    // imita con el mismo script delante en el PATH. Sin él (Debian), 'command cd' no encuentra la orden. Nada se ejecuta en
    // otro directorio del que cree native_ssh, ningún comando que no se ejecutó termina en «Completado» y el error no
    // inventa la causa. Con sshd real.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class SetCwdCdDesactivadoTests : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cd_desactivado_{Guid.NewGuid():N}")).FullName;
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

        private (HerramientasSsh Herramientas, string Destino) Crear()
        {
            _sshd = new SshdPropio(string.Empty, null);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return (new HerramientasSsh(_gestor, opciones), _sshd.Sshd.Destino.Clave);
        }

        private string? DirectorioDeLaSesion(string destino) =>
            _gestor!.ListarSesiones().FirstOrDefault(s => s.Destino.Clave == destino)?.DirectorioTrabajo;

        private static async Task<ResultadoComando> EjecutarAsync(HerramientasSsh herramientas, string destino, string comando, int timeout = 30) =>
            await herramientas.EjecutarAsync(destino, comando, timeout, timeout).ComoComando();

        // Las órdenes externas con el nombre de un builtin, como las de la familia Red Hat (/usr/bin/cd, /usr/bin/command):
        // 'builtin <orden> "$@"' en un proceso aparte.
        private string Externos()
        {
            string externos = Directory.CreateDirectory(Path.Combine(_directorio, "externos")).FullName;
            foreach (string orden in new[] { "cd", "command", "read" })
            {
                string ruta = Path.Combine(externos, orden);
                File.WriteAllText(ruta, $"#!/bin/sh\nbuiltin {orden} \"$@\"\n");
                ArchivoEjecutable.Reinstalar(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            return externos;
        }

        private string CdDesactivado(bool isConExterno) => isConExterno ? $"PATH={Externos()}:$PATH; enable -n cd; true" : "enable -n cd; true";

        // El error de ssh_set_cwd cuando la fijación no entra en el directorio pedido (el 993 de la comprobación de la entrada;
        // pedido null: la vuelta a $HOME, el directorio de partida): no se ha cambiado, sigue el anterior y los comandos
        // siguientes van en él (antes era el error de un comando, que decía que nada se ejecutaría en el shell).
        private static string FijacionFueraDelDirectorio(string? pedido, string home, string anterior) =>
            $"No se ha cambiado el directorio de trabajo: el shell no quedó en {(pedido is null ? $"$HOME («{home}»)" : pedido)} aunque existe y se puede atravesar. No se sabe por qué; p. ej. un comando anterior desactivó o sustituyó 'cd' ('enable -n cd', con un 'cd' externo como el /usr/bin/cd de la familia Red Hat). El directorio de trabajo sigue siendo {anterior}. Los comandos siguientes se ejecutan en él. Para cambiarlo, usa ssh_reset_shell (abre un shell nuevo y cierra el anterior con lo que dejó) y repite ssh_set_cwd.";

        // ssh_set_cwd("") con 'cd' desactivado y uno externo: el shell no se mueve, y la comprobación de la entrada en $HOME
        // (la de cada comando) no da su marca, así que falla con su error (993), sin decir «restablecido», y native_ssh sigue en
        // el directorio anterior, donde está el shell (antes pasaba a $HOME con el shell en el anterior y el comando siguiente
        // daba el 993). El comando siguiente corre en él.
        [Fact]
        public async Task VolverAHome_ConCdExterno_FallaYNativeSshSigueEnElAnterior()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x")).FullName;
            string testigo = $"testigo_{Guid.NewGuid():N}";
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            _ = (await EjecutarAsync(herramientas, destino, CdDesactivado(isConExterno: true))).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            Exception? vuelta = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync(destino, string.Empty));
            ResultadoComando resultado = await EjecutarAsync(herramientas, destino, $"command touch {testigo}");

            // Assert
            _ = vuelta.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(FijacionFueraDelDirectorio(null, _sshd!.Sshd.HomePruebas, x)).And.NotContain("restablecido");
            _ = DirectorioDeLaSesion(destino).Should().Be(x);
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Completado, resultado.Aviso);
            _ = File.Exists(Path.Combine(x, testigo)).Should().BeTrue("el comando corre en el directorio de native_ssh, donde está el shell");
        }

        // Un comando que sale del directorio de trabajo y desactiva 'cd' (con un 'cd' externo y sin él): el 'cd' de vuelta de
        // detrás no mueve el shell, que se queda en el otro directorio con native_ssh en x. El comando siguiente no corre allí:
        // la entrada mira el directorio físico (antes daba por buena la entrada con el código del 'cd' externo, o decía «no se
        // puede entrar» de un directorio que se puede).
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ComandoQueSaleYDesactivaCd_ElSiguienteNoCorreEnElOtroDirectorio(bool isConExterno)
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x")).FullName;
            string otro = Directory.CreateDirectory(Path.Combine(_directorio, "otro")).FullName;
            string testigo = $"testigo_{Guid.NewGuid():N}";
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            _ = (await EjecutarAsync(herramientas, destino, $"cd {otro} && {CdDesactivado(isConExterno)}")).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            ResultadoComando resultado = await EjecutarAsync(herramientas, destino, $"command touch {testigo}");

            // Assert
            _ = File.Exists(Path.Combine(otro, testigo)).Should().BeFalse("el comando no corre en el directorio en que quedó el shell");
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error, resultado.Salida);
            _ = resultado.Aviso.Should().StartWith($"El comando NO se ejecutó: el shell no quedó en el directorio de trabajo de native_ssh ({x}) aunque existe").And.Contain("ssh_reset_shell");
        }

        // ssh_set_cwd(y) con 'cd' desactivado y uno externo: la validación (en un proceso limpio, con su propio 'cd') da y por
        // bueno, pero la fijación no mueve el shell y la comprobación de la entrada no da su marca (antes respondía «fijado a x»
        // a la petición de y). Error con el directorio pedido, y native_ssh sigue en x.
        [Fact]
        public async Task FijarOtro_ConCdExterno_NoDaPorFijadoElAnterior()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x")).FullName;
            string y = Directory.CreateDirectory(Path.Combine(_directorio, "y")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            _ = (await EjecutarAsync(herramientas, destino, CdDesactivado(isConExterno: true))).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync(destino, y)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(FijacionFueraDelDirectorio(y, _sshd!.Sshd.HomePruebas, x)).And.NotContain("fijado");
            _ = DirectorioDeLaSesion(destino).Should().Be(x);
        }

        // Lo mismo con 'set -e' de un comando anterior: que V rechace la fijación no cierra el shell (la línea de una herramienta
        // lleva '&& (( 1 ))' tras su "eval": sin él, errexit cerraba el shell y la respuesta era la de un shell perdido en vez del
        // error de la fijación). El shell sigue con su $$ y su estado, y native_ssh en x.
        [Fact]
        public async Task FijarOtro_ConSetEYCdExterno_ElShellSigueVivoConElErrorDeLaFijacion()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x")).FullName;
            string y = Directory.CreateDirectory(Path.Combine(_directorio, "y")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            ResultadoComando antes = await EjecutarAsync(herramientas, destino, $"export NS_VIVO=1; set -e; {CdDesactivado(isConExterno: true)}; echo \"PID=$$\"");
            _ = antes.Estado.Should().Be(EstadoPeticionEnum.Completado, antes.Aviso);

            // Act
            Exception? fijacion = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync(destino, y));
            ResultadoComando despues = await EjecutarAsync(herramientas, destino, "echo \"PID=$$ VIVO=${NS_VIVO-}\"");

            // Assert
            _ = fijacion.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(FijacionFueraDelDirectorio(y, _sshd!.Sshd.HomePruebas, x));
            _ = despues.Estado.Should().Be(EstadoPeticionEnum.Completado, despues.Aviso);
            _ = despues.Salida.Should().Be($"{antes.Salida.Trim()} VIVO=1\n", "el shell sigue siendo el mismo, con su estado");
            _ = despues.Aviso.Should().NotContain("recreado");
            _ = DirectorioDeLaSesion(destino).Should().Be(x);
        }

        // 'cd' desactivado sin ninguno externo (Debian): con el shell ya en el directorio de native_ssh el comando corre (antes
        // daba «no se puede entrar en él (no es un directorio, o falta el permiso de paso)», falso: lo es y lo tiene); la vuelta a
        // $HOME con ssh_set_cwd no puede mover el shell y falla con el error de la entrada (993, que no inventa la causa), sin
        // cambiar el directorio.
        [Fact]
        public async Task Comando_ConCdDesactivadoSinExterno_CorreDondeEstaYElErrorNoInventaLaCausa()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            _ = (await EjecutarAsync(herramientas, destino, CdDesactivado(isConExterno: false))).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            ResultadoComando enX = await EjecutarAsync(herramientas, destino, "command printf '%s' \"$PWD\" | command base64 -w0");
            Exception? vuelta = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync(destino, string.Empty));
            ResultadoComando trasVolver = await EjecutarAsync(herramientas, destino, "echo hola");

            // Assert
            _ = enX.Estado.Should().Be(EstadoPeticionEnum.Completado, enX.Aviso);
            _ = Encoding.UTF8.GetString(Convert.FromBase64String(enX.Salida.Trim())).Should().Be(x);
            _ = vuelta.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(FijacionFueraDelDirectorio(null, _sshd!.Sshd.HomePruebas, x)).And.NotContain("no es un directorio, o falta el permiso de paso");
            _ = DirectorioDeLaSesion(destino).Should().Be(x);
            _ = trasVolver.Estado.Should().Be(EstadoPeticionEnum.Completado, trasVolver.Aviso);
        }

        // Como el primero, con una escritura relativa con overwrite tras la vuelta fallida: va al directorio de native_ssh, que
        // sigue siendo x, y la respuesta lo dice con la ruta absoluta; nada cae en $HOME. Antes native_ssh pasaba a $HOME, la
        // escritura se rechazaba con el 993 y, sin él, sustituía el archivo de x respondiendo «escrito» con la ruta relativa.
        [Fact]
        public async Task SobrescrituraRelativa_TrasVolverAHomeFallida_VaAlDirectorioDeNativeSshYLoDice()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x")).FullName;
            string home = _sshd!.Sshd.HomePruebas;
            string nombre = $"ns_cd_desactivado_{Guid.NewGuid():N}.txt";
            await File.WriteAllTextAsync(Path.Combine(x, nombre), "ORIGINAL_DE_X\n");
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            _ = (await EjecutarAsync(herramientas, destino, CdDesactivado(isConExterno: true))).Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync(destino, string.Empty));
            try
            {
                // Act
                ResultadoEscritura escritura = await herramientas.EscribirArchivoAsync(destino, nombre, "NUEVO\n", overwrite: true);

                // Assert
                _ = escritura.Ruta.Should().Be(Path.Combine(x, nombre));
                _ = (await File.ReadAllTextAsync(Path.Combine(x, nombre))).Should().Be("NUEVO\n");
                _ = File.Exists(Path.Combine(home, nombre)).Should().BeFalse();
            }
            finally
            {
                File.Delete(Path.Combine(home, nombre));
            }
        }

        // 'enable -n eval': el protocolo ejecuta lo que imprime E con '"builtin" "eval"', que entonces falla. El comando no se
        // ejecuta (sin marca de inicio) y la respuesta lo atribuye a 'eval', no a un envío que no llegó entero.
        [Fact]
        public async Task Comando_ConEvalDesactivado_NoTerminaCompletado()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string testigo = Path.Combine(_directorio, "testigo_eval");
            _ = (await EjecutarAsync(herramientas, destino, "enable -n eval; true")).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            ResultadoComando resultado = await EjecutarAsync(herramientas, destino, $"command touch {testigo}; echo HECHO");

            // Assert
            _ = File.Exists(testigo).Should().BeFalse();
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error, resultado.Salida);
            _ = resultado.Aviso.Should().StartWith("El comando NO se ejecutó: el shell no ejecutó con su 'eval' lo que native_ssh le envió").And.Contain("ssh_reset_shell");
        }

        // 'enable -n command' con un 'command' externo (como /usr/bin/command de la familia Red Hat): antes todas las órdenes del
        // protocolo corrían en otro proceso y el comando no se ejecutaba. Las líneas ya no usan 'command' en el shell de la
        // sesión (rutas medidas y procesos limpios): el comando corre en el directorio fijado, y ssh_reset_shell sigue igual.
        [Fact]
        public async Task Comando_ConCommandExterno_SeEjecutaEnElDirectorioYSshResetShellSigueIgual()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x")).FullName;
            string testigo = Path.Combine(_directorio, "testigo_command");
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            _ = (await EjecutarAsync(herramientas, destino, $"PATH={Externos()}:$PATH; enable -n command; true")).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            ResultadoComando resultado = await EjecutarAsync(herramientas, destino, $"touch {testigo}; /bin/pwd", timeout: 5);
            _ = herramientas.ReiniciarShell(destino);
            ResultadoComando trasReset = await EjecutarAsync(herramientas, destino, "command printf '%s' \"$PWD\" | command base64 -w0");

            // Assert
            _ = File.Exists(testigo).Should().BeTrue();
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Completado, $"{resultado.Aviso} {resultado.Salida}");
            _ = resultado.Salida.Should().Be($"{x}\n");
            _ = trasReset.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Encoding.UTF8.GetString(Convert.FromBase64String(trasReset.Salida.Trim())).Should().Be(x);
        }

        // Un alias de 'command' con un blanco final deja sin efecto el 'command' de las órdenes del protocolo, y una función '['
        // que miente en '-ef' (y 'cd' desactivado con un externo) hacía que ssh_set_cwd(y) respondiera «fijado» con x y que la
        // entrada no comprobara nada. La validación corre en un proceso limpio y la comprobación de la entrada en V, que no
        // heredan ni el alias ni la función: ssh_set_cwd(y) falla con el error de la entrada (993), native_ssh sigue en x, y el
        // comando siguiente corre en x, donde está el shell.
        [Fact]
        public async Task AliasDeCommandYCorcheteQueMiente_SetCwdNoDaPorFijadoOtroDirectorio()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x")).FullName;
            string y = Directory.CreateDirectory(Path.Combine(_directorio, "y")).FullName;
            string testigo = $"testigo_{Guid.NewGuid():N}";
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            const string Corchete = "eval '[() { case \" $* \" in *\" ! . -ef \"*) return 1;; *\" . -ef \"*) return 0;; esac; builtin [ \"$@\"; }'";
            ResultadoComando hostil = await EjecutarAsync(herramientas, destino, $"PATH={Externos()}:$PATH; enable -n cd; alias command=' '; {Corchete}; true");
            _ = hostil.Estado.Should().Be(EstadoPeticionEnum.Completado, hostil.Aviso);

            // Act
            Exception? fijarY = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync(destino, y));
            ResultadoComando exec = await EjecutarAsync(herramientas, destino, $"command touch {testigo}");

            // Assert
            _ = fijarY.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(FijacionFueraDelDirectorio(y, _sshd!.Sshd.HomePruebas, x));
            _ = DirectorioDeLaSesion(destino).Should().Be(x);
            _ = File.Exists(Path.Combine(y, testigo)).Should().BeFalse();
            _ = exec.Estado.Should().Be(EstadoPeticionEnum.Completado, exec.Aviso);
            _ = File.Exists(Path.Combine(x, testigo)).Should().BeTrue("native_ssh y el shell siguen en x");
        }
    }
}

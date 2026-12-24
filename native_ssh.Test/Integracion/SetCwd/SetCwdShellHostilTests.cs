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
    // ssh_set_cwd frente a un shell que no tiene las órdenes de siempre: 'test' o 'printf' desactivados (enable -n), una
    // función 'builtin' del usuario o una exportada desde el servidor (el bash del shell persistente la importa también con
    // --norc --noprofile), un alias de '[[' o __NS_CWD de solo lectura. La validación corre en un proceso limpio y la fijación
    // es una petición sin programa: la entrada entra en el directorio pedido y V, otro proceso limpio, comprueba que el shell
    // está en él antes de dar su marca. Nada de eso depende de las órdenes del shell de la sesión ni de __NS_CWD, que ya no es
    // del protocolo, así que el shell y native_ssh quedan en el mismo directorio. Con sshd real.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class SetCwdShellHostilTests : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_setcwd_hostil_{Guid.NewGuid():N}")).FullName;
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

        private (HerramientasSsh Herramientas, string Destino) Crear(string? forceCommand = null)
        {
            _sshd = new SshdPropio(string.Empty, forceCommand);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return (new HerramientasSsh(_gestor, opciones), _sshd.Sshd.Destino.Clave);
        }

        private string? DirectorioDeLaSesion(string destino) =>
            _gestor!.ListarSesiones().FirstOrDefault(s => s.Destino.Clave == destino)?.DirectorioTrabajo;

        private static async Task<ResultadoComando> EjecutarAsync(HerramientasSsh herramientas, string destino, string comando)
        {
            ResultadoComando resultado = await herramientas.EjecutarAsync(destino, comando, 30, 30).ComoComando();
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Completado, $"«{comando}»: {resultado.Aviso} {resultado.Salida}");
            return resultado;
        }

        // El directorio en que corre un comando del shell; el base64 con 'command base64' (el externo).
        private static async Task<string> PwdDelShellAsync(HerramientasSsh herramientas, string destino)
        {
            ResultadoComando resultado = await EjecutarAsync(herramientas, destino, "command printf '%s' \"$PWD\" | command base64 -w0");
            return Encoding.UTF8.GetString(Convert.FromBase64String(resultado.Salida.Trim()));
        }

        // Un testigo con el mismo nombre en x y en el directorio de la prueba: una lectura relativa (canal exec, el directorio
        // de C#) y un 'cat' relativo del shell dicen de cuál leen.
        private async Task<string> TestigosAsync(string x)
        {
            string nombre = $"testigo_{Guid.NewGuid():N}.txt";
            await File.WriteAllTextAsync(Path.Combine(x, nombre), "EN_X\n");
            await File.WriteAllTextAsync(Path.Combine(_directorio, nombre), "EN_BASE\n");
            return nombre;
        }

        [Theory]
        [InlineData("enable -n test; true")]
        [InlineData("enable -n printf; true")]
        [InlineData("builtin() { return 1; }; true")]
        public async Task Fijar_ConOrdenesDelShellRotas_ElShellYNativeSshQuedanEnElMismo(string hostil)
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x")).FullName;
            string nombre = await TestigosAsync(x);
            _ = await herramientas.FijarDirectorioAsync(destino, _directorio);
            _ = await EjecutarAsync(herramientas, destino, hostil);

            // Act
            ResultadoDirectorioTrabajo fijado = await herramientas.FijarDirectorioAsync(destino, x);

            // Assert
            _ = fijado.Directorio.Should().Be(x);
            _ = DirectorioDeLaSesion(destino).Should().Be(x);
            _ = (await PwdDelShellAsync(herramientas, destino)).Should().Be(x);
            _ = (await herramientas.LeerArchivoAsync(destino, nombre)).Should().Contain("EN_X");
            _ = (await EjecutarAsync(herramientas, destino, $"command cat {nombre}")).Salida.Should().Contain("EN_X");
        }

        // La vuelta a $HOME con 'test' desactivado: el shell y native_ssh quedan los dos en $HOME.
        [Fact]
        public async Task VolverAHome_ConTestDesactivado_ElShellYNativeSshQuedanEnHome()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x_home")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, x);
            _ = await EjecutarAsync(herramientas, destino, "enable -n test; true");

            // Act
            ResultadoDirectorioTrabajo vuelta = await herramientas.FijarDirectorioAsync(destino, string.Empty);

            // Assert
            _ = vuelta.Directorio.Should().BeNull();
            _ = DirectorioDeLaSesion(destino).Should().BeNull();
            _ = (await PwdDelShellAsync(herramientas, destino)).Should().Be(_sshd!.Sshd.HomePruebas);
        }

        // El servidor exporta una función 'builtin' desde el perfil (aquí, en el entorno del shell de login): el bash del
        // shell persistente la importa y la apertura la quita ('unset -f' en modo POSIX de las órdenes que busca el shell;
        // antes se quedaba). ssh_set_cwd y la entrada de cada comando en el directorio de native_ssh funcionan igual.
        [Fact]
        public async Task Fijar_ConUnaFuncionBuiltinExportadaPorElServidor_ElShellYNativeSshQuedanEnElMismo()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear("env 'BASH_FUNC_builtin%%=() { return 1; }' /bin/bash -l");
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x_servidor")).FullName;
            string y = Directory.CreateDirectory(Path.Combine(_directorio, "y_servidor")).FullName;
            string nombre = await TestigosAsync(x);
            _ = (await EjecutarAsync(herramientas, destino, "declare -F builtin; echo FIN")).Salida.Trim().Should().Be("FIN", "la apertura quitó la función que importó el shell");

            // Act
            ResultadoDirectorioTrabajo fijado = await herramientas.FijarDirectorioAsync(destino, x);
            string pwd = await PwdDelShellAsync(herramientas, destino);
            // Sin el shell (como tras un ssh_set_cwd en un destino de solo lectura): la entrada del comando siguiente entra en él.
            _gestor!.ObtenerSesion(destino).FijarDirectorio(y);
            string pwdConPrefijo = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = fijado.Directorio.Should().Be(x);
            _ = pwd.Should().Be(x);
            _ = (await herramientas.LeerArchivoAsync(destino, Path.Combine(x, nombre))).Should().Contain("EN_X");
            _ = pwdConPrefijo.Should().Be(y);
        }

        // Un alias de '[[' que siempre falla: antes falseaba la lectura de vuelta de __NS_CWD en el shell de la sesión, y
        // ssh_set_cwd no se confirmaba. Ninguna comprobación corre ya en ese shell (la validación y V son procesos limpios, que
        // no heredan alias): se fija x, el comando siguiente corre en x, y un shell nuevo (ssh_reset_shell) empieza en x.
        [Fact]
        public async Task Fijar_ConUnAliasDeCorchete_FijaYElSiguienteCorreEnElNuevo()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x_alias")).FullName;
            _ = await herramientas.FijarDirectorioAsync(destino, _directorio);
            _ = await EjecutarAsync(herramientas, destino, "alias '[['=false");

            // Act
            ResultadoDirectorioTrabajo fijado = await herramientas.FijarDirectorioAsync(destino, x);
            ResultadoComando siguiente = await herramientas.EjecutarAsync(destino, "command printf '%s' \"$PWD\"", 30, 30).ComoComando();
            _ = herramientas.ReiniciarShell(destino).IsHecho.Should().BeTrue();
            string tras = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = fijado.Directorio.Should().Be(x);
            _ = DirectorioDeLaSesion(destino).Should().Be(x);
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = siguiente.Salida.Should().Be(x);
            _ = tras.Should().Be(x);
        }

        // __NS_CWD de solo lectura y vacía (el shell en $HOME, sin ssh_set_cwd): antes el export de ssh_set_cwd fallaba y
        // native_ssh y el shell seguían en $HOME (y antes aún, una variable vacía casaba con cualquier directorio y native_ssh
        // pasaba a x con el shell en $HOME). __NS_CWD ya no es del protocolo: la fijación entra en x y V comprueba que el shell
        // está en él, así que native_ssh y el shell quedan los dos en x.
        [Fact]
        public async Task Fijar_ConLaVariableVaciaDeSoloLectura_FijaYElShellQuedaEnElNuevo()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino) = Crear();
            string x = Directory.CreateDirectory(Path.Combine(_directorio, "x_vacia")).FullName;
            _ = await EjecutarAsync(herramientas, destino, "readonly __NS_CWD");

            // Act
            ResultadoDirectorioTrabajo fijado = await herramientas.FijarDirectorioAsync(destino, x);
            string pwd = await PwdDelShellAsync(herramientas, destino);

            // Assert
            _ = fijado.Directorio.Should().Be(x);
            _ = fijado.Mensaje.Should().Be($"Directorio de trabajo persistente fijado a: {x}");
            _ = DirectorioDeLaSesion(destino).Should().Be(x);
            _ = pwd.Should().Be(x);
        }

    }
}

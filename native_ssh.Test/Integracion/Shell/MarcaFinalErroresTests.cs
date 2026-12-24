using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // Contra un sshd de verdad con un perfil (el BASH_ENV que lee el 'bash -c' de los canales exec) que tira la línea con que
    // native_ssh cierra el stderr del script y lo que venga detrás: lo que escribió el programa llega entero, pero sin esa
    // línea, así que pudo faltarle el final. Donde se cite ese stderr, la marca « […]» de native_ssh va detrás de lo citado,
    // entera y fuera de las comillas del texto del servidor: en los errores y avisos de ssh_logs (con y sin guardarLocal), en
    // el error de ssh_set_cwd en solo lectura, en el de un trozo de una bajada, en el del script de una bajada y en el
    // borrado del temporal de una subida cancelada. Y la salida temprana del envoltorio (exit 125, sin línea de fin de
    // stderr) no cita un stderr como incompleto.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IDisposable si hay IAsyncLifetime).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class MarcaFinalErroresTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Marca = " […]";
        private const int Trozo = 256 * 1024;

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_marcafinal_{Guid.NewGuid():N}")).FullName;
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

        private string Dir(string relativo) => Directory.CreateDirectory(Path.Combine(_directorio, relativo)).FullName;

        private string Perfil
        {
            get
            {
                string perfil = Path.Combine(_directorio, "perfil.sh");
                if (!File.Exists(perfil))
                    File.WriteAllText(perfil, "exec 2> >(sed -u '/__NS_EXEC_EFIN_/,$d' >&2)\n");
                return perfil;
            }
        }

        private static void Ejecutable(string ruta, string texto)
        {
            File.WriteAllText(ruta, texto);
            ArchivoEjecutable.Reinstalar(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // El sshd con 'configuracion' (líneas extra de sshd_config) y las herramientas, con bandeja y temporales propios.
        private (HerramientasSsh Herramientas, string Destino, OpcionesNativeSsh Opciones) Crear(string configuracion, Func<OpcionesNativeSsh, OpcionesNativeSsh>? ajustar = null, TimeSpan? pausa = null, Func<Stream, Stream>? envolverDestino = null)
        {
            _sshd = new SshdPropio(configuracion);
            _ = Dir("parciales");
            string bandeja = Path.Combine(_directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string directorio in (string[])[bandeja, Path.Combine(bandeja, "send"), Path.Combine(bandeja, "recv")])
                File.SetUnixFileMode(Directory.CreateDirectory(directorio).FullName, SoloDueno);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { RutaBandeja = bandeja, PrefijoParciales = Path.Combine(_directorio, "parciales", "ns"), TamanoTrozoTransferencia = Trozo };
            if (ajustar is not null)
                opciones = ajustar(opciones);
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones) { PausaEntreTrozos = pausa ?? TimeSpan.Zero, EnvolverDestinoPrueba = envolverDestino };
            return (h, _sshd.Sshd.Destino.Clave, opciones);
        }

        // Un 'tail' en el PATH de la sesión que escribe en stderr una línea de más de 200 caracteres (lo que Sanear deja) en
        // las lecturas del log ('tail -n'); si 'isFallo', sale con 1 sin leer.
        private string TailFalso(bool isFallo)
        {
            string bin = Dir("bin");
            string largo = "tail: " + new string('y', 300);
            Ejecutable(Path.Combine(bin, "tail"), isFallo
                ? $"#!/bin/sh\ncase \"$1\" in -n) printf '%s\\n' '{largo}' >&2; exit 1;; esac\nexec /usr/bin/tail \"$@\"\n"
                : $"#!/bin/sh\ncase \"$1\" in -n) /usr/bin/tail \"$@\"; r=$?; printf '%s\\n' '{largo}' >&2; exit $r;; esac\nexec /usr/bin/tail \"$@\"\n");
            return bin;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Logs_FalloConElStderrSinSuFinal_LaMarcaVaFueraDeLaCitaYEntera(bool isGuardarLocal)
        {
            // Arrange
            string pm2 = Dir("pm2");
            await File.WriteAllTextAsync(Path.Combine(Dir("pm2/logs"), "app-out.log"), "linea uno\nlinea dos\n");
            string bin = TailFalso(isFallo: true);
            (HerramientasSsh h, string destino, _) = Crear($"SetEnv BASH_ENV={Perfil} PATH={bin}:/usr/bin:/bin PM2_HOME={pm2}");

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.LeerLogsAsync(destino, "pm2", "app", guardarLocal: isGuardarLocal));

            // Assert
            string mensaje = error.Should().BeOfType<NativeSshException>().Which.Message;
            salida.WriteLine(mensaje);
            _ = mensaje.Should().Contain("tail terminó con el código 1: «tail: yyy").And.Contain($"…»{Marca}.").And.NotContain("[…]»");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Logs_AvisoConElStderrSinSuFinal_LaMarcaVaFueraDeLaCitaYEntera(bool isGuardarLocal)
        {
            // Arrange
            string pm2 = Dir("pm2");
            await File.WriteAllTextAsync(Path.Combine(Dir("pm2/logs"), "app-out.log"), "linea uno\nlinea dos\n");
            string bin = TailFalso(isFallo: false);
            (HerramientasSsh h, string destino, _) = Crear($"SetEnv BASH_ENV={Perfil} PATH={bin}:/usr/bin:/bin PM2_HOME={pm2}");

            // Act
            string texto = await h.LeerLogsAsync(destino, "pm2", "app", guardarLocal: isGuardarLocal);

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().Contain("el servidor escribió en la salida de errores: «tail: yyy").And.Contain($"…»{Marca}.").And.NotContain("[…]»");
        }

        [Fact]
        public async Task SetCwdEnSoloLectura_ErrorConElStderrSinSuFinal_TerminaEnLaMarca()
        {
            // Arrange
            _ = DestinosSoloLectura.TryParsear("127.0.0.1", out DestinosSoloLectura soloLectura, out _).Should().BeTrue();
            (HerramientasSsh h, string destino, _) = Crear($"SetEnv BASH_ENV={Perfil}", o => o with { SoloLectura = soloLectura });
            string ruta = Path.Combine(_directorio, "no_existe");

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.FijarDirectorioAsync(destino, ruta));

            // Assert
            string mensaje = error.Should().BeOfType<NativeSshException>().Which.Message;
            salida.WriteLine(mensaje);
            _ = mensaje.Should().Contain($"no_existe{Marca} ");
        }

        [Fact]
        public async Task Bajada_TrozoQueFallaConElStderrSinSuFinal_ElErrorTerminaEnLaMarca()
        {
            // Arrange: el archivo deja de poderse leer justo antes de bajar su primer trozo (tras la comprobación).
            string remoto = Path.Combine(Dir("remoto"), "datos.bin");
            await File.WriteAllBytesAsync(remoto, new byte[2 * Trozo]);
            (HerramientasSsh h, string destino, _) = Crear($"SetEnv BASH_ENV={Perfil}", envolverDestino: flujo =>
            {
                File.SetUnixFileMode(remoto, UnixFileMode.None);
                return flujo;
            });

            // Act
            Exception? error;
            try
            {
                error = await Record.ExceptionAsync(() => h.BajarArchivoAsync(destino, remoto, "datos.bin", esperarSegundos: 60));
            }
            finally
            {
                File.SetUnixFileMode(remoto, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            // Assert
            string mensaje = error.Should().BeOfType<NativeSshException>().Which.Message;
            salida.WriteLine(mensaje);
            _ = mensaje.Should().Contain("No se pudo leer el trozo").And.Contain($"(no existe o no se puede leer).{Marca}");
        }

        [Fact]
        public async Task Bajada_ScriptQueFallaConElStderrSinSuFinal_ElErrorTerminaEnLaMarca()
        {
            // Arrange
            (HerramientasSsh h, string destino, _) = Crear($"SetEnv BASH_ENV={Perfil}");
            string ruta = Path.Combine(Dir("remoto"), "no_existe.bin");

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.BajarArchivoAsync(destino, ruta, "no_existe.bin", esperarSegundos: 60));

            // Assert
            string mensaje = error.Should().BeOfType<NativeSshException>().Which.Message;
            salida.WriteLine(mensaje);
            _ = mensaje.Should().Contain($"no_existe.bin{Marca} No queda nada a medias");
        }

        [Fact]
        public async Task SubidaCancelada_BorradoQueFallaConElStderrSinSuFinal_LaCausaTerminaEnLaMarca()
        {
            // Arrange: un solo canal y una pausa entre trozos; el directorio de los temporales sin escritura una vez creado el
            // temporal: rm no puede borrarlo al cancelar.
            (HerramientasSsh h, string destino, OpcionesNativeSsh opciones) = Crear($"SetEnv BASH_ENV={Perfil}", o => o with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(200));
            byte[] datos = new byte[40 * Trozo];
            await File.WriteAllBytesAsync(Path.Combine(opciones.RutaBandeja!, "send", "grande.bin"), datos);
            string parciales = Path.Combine(_directorio, "parciales", $"ns-{_sshd!.Sshd.Usuario}", "subidas");
            ResultadoComando r = await h.SubirArchivoAsync(destino, "grande.bin", Path.Combine(Dir("remoto"), "grande.bin"), esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == r.Id).Bytes > 0 || h.Estado().Transferencias!.Single(t => t.Id == r.Id).Estado.IsFinal(), TimeSpan.FromSeconds(30));
            UnixFileMode modo = File.GetUnixFileMode(parciales);
            File.SetUnixFileMode(parciales, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            ResultadoComando fin;
            try
            {
                // Act
                ResultadoComando cancelada = await h.CancelarAsync(r.Id).ComoComando();
                fin = cancelada;
                for (int i = 0; i < 20 && !fin.Estado.IsFinal(); i++)
                    fin = await h.LeerSalidaAsync(r.Id, 0, 30).ComoComando();
            }
            finally
            {
                File.SetUnixFileMode(parciales, modo);
            }

            // Assert
            salida.WriteLine(fin.Salida);
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Cancelado, fin.Salida);
            _ = fin.Salida.Should().Contain("No se pudo borrar lo subido").And.Contain("rm:").And.Contain($"{Marca}): sigue en el servidor");
        }

        // El envoltorio sale con 125 si no puede decodificar el script (aquí, un 'base64' del PATH que falla cuando la prueba
        // crea su archivo de aviso): sale tras sus marcas de inicio y sin la línea de fin de stderr. Ese stderr llegó entero:
        // lo que se diga no termina en « […]».
        [Fact]
        public async Task SalidaTempranaDelEnvoltorio_NoDaElStderrPorIncompleto()
        {
            // Arrange
            string bin = Dir("bin");
            string aviso = Path.Combine(_directorio, "base64_falla");
            Ejecutable(Path.Combine(bin, "base64"), $"#!/bin/sh\nif [ -e '{aviso}' ]; then printf 'base64: entrada no válida Pf7Kd2\\n' >&2; exit 1; fi\nexec /usr/bin/base64 \"$@\"\n");
            (HerramientasSsh h, string destino, _) = Crear($"SetEnv PATH={bin}:/usr/bin:/bin");
            string archivo = Path.Combine(Dir("remoto"), "leible.txt");
            await File.WriteAllTextAsync(archivo, "hola\n");
            _ = await h.LeerArchivoAsync(destino, archivo);
            await File.WriteAllTextAsync(aviso, string.Empty);

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.LeerArchivoAsync(destino, archivo));

            // Assert
            string mensaje = error.Should().BeOfType<NativeSshException>().Which.Message;
            salida.WriteLine(mensaje);
            _ = mensaje.Should().Contain("125").And.NotContain("[…]");
        }
    }
}

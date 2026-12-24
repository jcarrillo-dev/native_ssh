using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // Un servidor que se deja en segundo plano sigue vivo si se lanza como dice ssh_exec: la receta se lee de su descripción. El Ctrl+C de
    // ssh_cancel y el de un plazo agotado llegan a todo el grupo del terminal, también a lo que lanzó otra orden, y con 'nohup cmd &' paraba
    // a los servidores de dos clases: el que atiende INT por su cuenta y el que restablece sus señales al arrancar, como node. A este
    // último lo para también el cierre del shell. Con bash real (sshd local); los procesos se miran en /proc del anfitrión.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed partial class ServidorEnSegundoPlanoTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        // Apunta su pid cuando ya ha puesto sus señales, y lanza un hijo, que apunta el suyo. Los dos acaban solos al minuto si la prueba no llega a pararlos.
        private const string Servidor = """
            import os, signal, sys
            archivo, clase = sys.argv[1:]
            if clase == 'atiende':
                signal.signal(signal.SIGINT, lambda *a: os._exit(0))
            else:
                signal.signal(signal.SIGINT, signal.SIG_DFL)
                signal.signal(signal.SIGHUP, signal.SIG_DFL)
            def apunta(sufijo):
                with open(archivo + sufijo + '.t', 'w') as f: f.write(str(os.getpid()))
                os.rename(archivo + sufijo + '.t', archivo + sufijo)
            apunta('.hijo' if os.fork() == 0 else '')
            signal.alarm(60)
            while True: signal.pause()
            """;

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_servidor_{Guid.NewGuid():N}")).FullName;
        private readonly SshdPropio _sshd = new(string.Empty);
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => File.WriteAllTextAsync(Path.Combine(_directorio, "servidor.py"), Servidor);

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
            _sshd.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        private HerramientasSsh Herramientas()
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        private string Destino => _sshd.Sshd.Destino.Clave;

        [GeneratedRegex("'(setsid cmd > archivo\\.log [^']*&)'; guarda \\$!")]
        private static partial Regex RecetaDeSshExec();

        private static string Receta()
        {
            string descripcion = typeof(HerramientasSsh).GetMethods().Single(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == "ssh_exec").GetCustomAttribute<DescriptionAttribute>()!.Description;
            Match receta = RecetaDeSshExec().Match(descripcion);
            _ = receta.Success.Should().BeTrue("la descripción de ssh_exec trae la receta entera entre comillas");
            return receta.Groups[1].Value;
        }

        // Vive el proceso con ese pid y el directorio de esta prueba en su línea de órdenes (un zombi ya no vive). Solo lee /proc.
        private bool IsVivo(int pid)
        {
            string proceso = $"/proc/{pid.ToString(CultureInfo.InvariantCulture)}";
            try
            {
                string estado = File.ReadAllText(Path.Combine(proceso, "stat"));
                return File.ReadAllText(Path.Combine(proceso, "cmdline")).Contains(_directorio, StringComparison.Ordinal) && estado[(estado.LastIndexOf(')') + 2)..][0] != 'Z';
            }
            catch (IOException)
            {
                return false;
            }
        }

        // El grupo de procesos (el quinto campo de stat, el tercero tras el nombre).
        private static int GrupoDe(int pid)
        {
            string estado = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
            return int.Parse(estado[(estado.LastIndexOf(')') + 2)..].Split(' ')[2], CultureInfo.InvariantCulture);
        }

        // Lanza un servidor con esa forma ('cmd' y 'archivo.log' son lo que hay que cambiar) y devuelve lo que dio $! y los pid que apuntaron él y su hijo.
        private async Task<(int Dicho, int Servidor, int Hijo)> LanzarAsync(HerramientasSsh h, string forma, string clase)
        {
            string archivo = Path.Combine(_directorio, $"{clase}{Guid.NewGuid():N}");
            string orden = forma.Replace("archivo.log", archivo + ".log", StringComparison.Ordinal).Replace("cmd", $"python3 {_directorio}/servidor.py {archivo} {clase}", StringComparison.Ordinal);
            ResultadoComando r = await h.EjecutarAsync(Destino, orden + " echo $!", 30, 30).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => File.Exists(archivo) && File.Exists(archivo + ".hijo"), EsperasPrueba.LimiteShell);
            // La última línea: antes, el shell escribe «[1] <pid>», como en cualquier terminal.
            return (int.Parse(r.Salida.TrimEnd().Split('\n')[^1], CultureInfo.InvariantCulture), int.Parse(await File.ReadAllTextAsync(archivo), CultureInfo.InvariantCulture), int.Parse(await File.ReadAllTextAsync(archivo + ".hijo"), CultureInfo.InvariantCulture));
        }

        // El testigo es el mismo servidor lanzado con nohup: cuando ha muerto, la señal ya llegó a quien tuviera que llegar. Si un día deja de
        // morir, sobran la advertencia de la descripción y el límite de docs/limitaciones.md.
        [Theory]
        [InlineData("ssh_cancel")]
        [InlineData("timeoutSegundos")]
        [InlineData("ssh_reset_shell")]
        [InlineData("ssh_disconnect")]
        public async Task LanzadoComoDiceSshExec_SigueVivo_YConNohupNo(string suceso)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            (int dicho, int atiende, _) = await LanzarAsync(h, Receta(), "atiende");
            (_, int restablece, _) = await LanzarAsync(h, Receta(), "restablece");
            (_, int testigo, _) = await LanzarAsync(h, "nohup cmd > archivo.log 2>&1 &", "restablece");
            _ = ((int[])[atiende, restablece, testigo]).Should().OnlyContain(p => IsVivo(p), "los tres están en marcha antes");

            // Act
            switch (suceso)
            {
                case "ssh_cancel":
                    string id = (await h.EjecutarAsync(Destino, "echo PUESTO; sleep 30", 60, 0).ComoComando()).Id;
                    await EsperasPrueba.EsperarSalidaAsync(_gestor!, id, "PUESTO");
                    _ = await h.CancelarAsync(id).ComoComando();
                    break;
                case "timeoutSegundos":
                    _ = await h.EjecutarAsync(Destino, "sleep 30", 1, 30).ComoComando();
                    break;
                case "ssh_reset_shell":
                    _ = h.ReiniciarShell(Destino);
                    break;
                default:
                    _ = await h.DesconectarAsync(Destino);
                    break;
            }

            await EsperasPrueba.EsperarHastaAsync(() => !IsVivo(testigo), EsperasPrueba.LimiteShell);

            // Assert
            salida.WriteLine($"{suceso}: atiende {atiende} {IsVivo(atiende)}, restablece {restablece} {IsVivo(restablece)}, testigo {testigo} {IsVivo(testigo)}");
            using AssertionScope condiciones = new();
            _ = IsVivo(atiende).Should().BeTrue("la receta lo deja fuera del Ctrl+C y del cierre del terminal, y este atiende INT");
            _ = IsVivo(restablece).Should().BeTrue("la receta lo deja fuera del Ctrl+C y del cierre del terminal, y este restablece sus señales");
            _ = dicho.Should().Be(atiende, "$! es el pid del servidor: setsid no lanza otro proceso");
        }

        // La skill y docs/herramientas.md: el pid que da $! es también el de su grupo, y 'kill -- -<pid>' lo para con todo lo que lanzó.
        [Fact]
        public async Task LanzadoComoDiceSshExec_KillDeSuGrupoLoParaConLoQueLanzo()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            (int dicho, int servidor, int hijo) = await LanzarAsync(h, Receta(), "atiende");
            _ = (IsVivo(servidor) && IsVivo(hijo)).Should().BeTrue("los dos están en marcha antes");
            _ = (dicho, GrupoDe(servidor), GrupoDe(hijo)).Should().Be((servidor, servidor, servidor), "la señal va a un grupo que es solo suyo: si no, no se manda");

            // Act
            ResultadoComando r = await h.EjecutarAsync(Destino, $"kill -- -{dicho}", 30, 30).ComoComando();

            // Assert
            _ = r.CodigoSalida.Should().Be(0, r.Salida);
            await EsperasPrueba.EsperarHastaAsync(() => !IsVivo(servidor) && !IsVivo(hijo), EsperasPrueba.LimiteShell);
        }
    }
}

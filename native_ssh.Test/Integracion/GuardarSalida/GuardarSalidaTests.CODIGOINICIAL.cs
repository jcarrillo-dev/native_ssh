using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    // La tabla de efectos de guardarSalida (TablaCodigoInicial) con el bash de esta máquina.
    public sealed partial class GuardarSalidaTests
    {
        [Theory]
        [MemberData(nameof(TablaCodigoInicial.Filas), MemberType = typeof(TablaCodigoInicial))]
        public async Task TablaCodigoInicial_ComoSinGuardarSalida(string preparacion, bool isSetE, string comando)
        {
            // Arrange
            HerramientasSsh h = HerramientasConGrabadores(out string grabadores);

            // Act
            List<string> fallos = await TablaCodigoInicial.CeldaAsync(h, Destino, SondearLocal, grabadores, "local", preparacion, isSetE, comando, salida.WriteLine);

            // Assert
            _ = fallos.Should().BeEmpty();
        }

        [Fact]
        public async Task TablaCodigoInicial_ConSetXYLineno_ElArchivoEsElDelComando()
        {
            // Arrange
            HerramientasSsh h = HerramientasConGrabadores(out _);

            // Act
            List<string> fallos = await TablaCodigoInicial.TrazaYLineaAsync(h, Destino, SondearLocal, salida.WriteLine);

            // Assert
            _ = fallos.Should().BeEmpty();
        }

        // Las sesiones de la prueba con los grabadores de env y bash de TablaCodigoInicial (en un directorio propio, con su
        // sudo de stub cerrado: ArnesProgramas).
        private HerramientasSsh HerramientasConGrabadores(out string grabadores)
        {
            grabadores = ArnesProgramas.NuevoDirectorioGrabador("gs");
            _grabadores.Add(grabadores);
            string[] reales = SondearLocal("command -v env; command -v bash", []).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            ArnesProgramas.Sustituir(grabadores, "env", TablaCodigoInicial.GrabadorEnv(reales[0]));
            ArnesProgramas.Sustituir(grabadores, "bash", TablaCodigoInicial.GrabadorBash(reales[1]));
            string rutaModo = Path.Combine(grabadores, "modo");
            File.WriteAllText(rutaModo, "lista\n");
            File.SetUnixFileMode(rutaModo, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            ProgramasPrueba programas = ArnesProgramas.Para(ArnesProgramas.NuevoDirectorio());
            programas.GrabadorEnv = Path.Combine(grabadores, "env");
            programas.GrabadorBash = Path.Combine(grabadores, "bash");
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { PrefijoGuardado = Prefijo, ProgramasPrueba = programas };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        // Un sh limpio de la cuenta (env -i, HOME propio, sin historial) con tope de tiempo, fuera de native_ssh.
        private string SondearLocal(string script, string[] argumentos)
        {
            ProcessStartInfo inicio = new("/usr/bin/env", ["-i", $"HOME={_raiz}", "HISTFILE=/dev/null", "PATH=/usr/bin:/bin", "/usr/bin/timeout", "60", "/bin/sh", "-c", script, "ns", .. argumentos]) { RedirectStandardOutput = true, RedirectStandardError = true };
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string texto = proceso.StandardOutput.ReadToEnd();
            proceso.WaitForExit();
            _ = errores.Result;
            return texto;
        }
    }
}

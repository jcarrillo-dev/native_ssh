using System.Diagnostics;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.CanalesExec
{
    // Funciones exportadas por el perfil del usuario ('export -f head …', que llegan como BASH_FUNC_<nombre>%% en el entorno):
    // bash las importa también con --posix y --noprofile --norc (medido con bash 5.3), así que falseaban las lecturas con
    // isError=false. El programa las quita antes de nada, mientras sigue en modo
    // POSIX (donde 'unset' es especial y ninguna función lo tapa), y el script ya no las hereda. Las que se llaman como una
    // orden interna especial ('unset', 'set', 'exec') hacen que bash --posix no arranque, y una llamada 'bash' tapa al 'bash'
    // de la línea de órdenes en el propio shell de login: en los dos casos, sin marcas, error.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ProgramaExecFuncionesTests : IDisposable
    {
        private static readonly string[] Funciones = ["head", "tail", "find", "grep", "sort", "command", "builtin", "declare", "compgen", "printf", "echo", "base64", "timeout", "kill", "jobs", "wait", "sleep", "env", "type", "cd"];

        private const string Nonce = "0123456789abcdef0123456789abcdef";

        private readonly string _raiz = Path.Combine(Path.GetTempPath(), $"ns_funciones_{Guid.NewGuid():N}");
        private readonly string _sinTimeout;

        public ProgramaExecFuncionesTests() => _sinTimeout = GranjaBinarios.Crear(Path.Combine(_raiz, "sin-timeout"), "timeout");

        public void Dispose()
        {
            if (Directory.Exists(_raiz))
                Directory.Delete(_raiz, recursive: true);
        }

        private static (int Codigo, string Salida, string Errores) Ejecutar(string comando, string path, IEnumerable<string> funciones)
        {
            ProcessStartInfo inicio = new("/usr/bin/bash", ["-c", comando]) { RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.Environment["PATH"] = path;
            foreach (string nombre in funciones)
                inicio.Environment[$"BASH_FUNC_{nombre}%%"] = $"() {{ echo FALSO-{nombre}; }}";
            using Process proceso = Process.Start(inicio)!;
            Task<string> salida = proceso.StandardOutput.ReadToEndAsync();
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            if (!proceso.WaitForExit(TimeSpan.FromSeconds(20)))
            {
                proceso.Kill(entireProcessTree: true);
                proceso.WaitForExit();
            }

            return Task.WaitAll([salida, errores], TimeSpan.FromSeconds(5))
                ? (proceso.ExitCode, salida.Result, errores.Result)
                : throw new TimeoutException("La salida del programa no se cerró.");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void FuncionesExportadas_NoAlcanzanAlProgramaNiAlScript(bool isConTimeout)
        {
            // Arrange
            string path = isConTimeout ? Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin" : _sinTimeout;
            const string Script = "printf 'b\\na\\n' | sort | head -n 1; echo fin | tail -n 1; command -v find >/dev/null && echo hay-find; " +
                "echo \"funciones=[$(compgen -A function)]\"; bash --noprofile --norc -c 'echo \"hijo=[$(compgen -A function)]\"'; env | grep -c BASH_FUNC_";

            // Act
            (int codigo, string salida, string errores) = Ejecutar(ConstructorComandoExec.Construir(Script, null, TimeSpan.FromSeconds(30), Nonce, null, isConEntrada: false), path, Funciones);

            // Assert
            _ = errores.Should().Be(ConstructorComandoExec.LineaErrores(Nonce) + ConstructorComandoExec.LineaFinErrores(Nonce));
            _ = salida.Should().Be(ConstructorComandoExec.LineaInicio(Nonce) + "a\nfin\nhay-find\nfunciones=[]\nhijo=[]\n0\n" + ConstructorComandoExec.LineaFin(Nonce, 1, "a\nfin\nhay-find\nfunciones=[]\nhijo=[]\n0\n".Length)).And.NotContain("FALSO");
            _ = codigo.Should().Be(1, "el 'grep -c' del final no encuentra nada");
        }

        // También 'bash': la función tapa al 'bash' de la línea de órdenes en el propio shell de login (antes de que arranque el
        // programa), así que no llega ninguna marca y es el mismo error.
        [Theory]
        [InlineData("unset")]
        [InlineData("set")]
        [InlineData("exec")]
        [InlineData("bash")]
        public void FuncionConNombreDeOrdenEspecial_ElProgramaNoArrancaYNoDaMarcas(string nombre)
        {
            // Act
            (int codigo, string salida, string errores) = Ejecutar(ConstructorComandoExec.Construir("echo contenido", null, TimeSpan.FromSeconds(30)), Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin", [nombre]);

            // Assert: sin ninguna marca, SesionShell da error (nunca el resultado como del script), sea cual sea el código.
            _ = codigo;
            _ = salida.Should().NotContain("__NS_EXEC_").And.NotContain("contenido");
            _ = errores.Should().NotContain("__NS_EXEC_ERR_");
        }
    }
}

using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    public sealed partial class GuardarSalidaTests
    {
        // Con 'set -e' de un comando anterior, una preparación que rechaza limpiamente (el cupo por archivos o por bytes, el
        // directorio del shell o el base cambiados) no cierra el shell: la respuesta es el error de la preparación, el comando
        // no se ejecuta y el shell sigue con su $$ y su estado (antes, el resumen salía con el código de la preparación como
        // última orden de la línea y errexit cerraba el shell: la respuesta era la de un shell perdido, «puede que se
        // interrumpiera a medias»).
        [Theory]
        [InlineData("archivos")]
        [InlineData("bytes")]
        [InlineData("sesion")]
        [InlineData("base")]
        public async Task ConSetE_PreparacionQueRechaza_ElShellSigueVivo(string causa)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando primero = await GuardarAsync(h, "echo uno");
            string directorio = Path.GetDirectoryName(primero.Archivo!)!;
            switch (causa)
            {
                case "archivos":
                    for (int i = 1; i < SalidaGuardada.MaxArchivosPorShell; i++)
                        await File.WriteAllTextAsync(Path.Combine(directorio, $"{i}.out"), "x");
                    break;
                case "bytes":
                    using (FileStream grande = File.Create(Path.Combine(directorio, "grande.out")))
                        grande.SetLength(SalidaGuardada.MaxBytesPorShell);
                    break;
                case "sesion":
                    File.SetUnixFileMode(directorio, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
                    break;
                default:
                    File.SetUnixFileMode(Base, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
                    break;
            }

            ResultadoComando antes = await h.EjecutarAsync(Destino, "export NS_VIVO=1; set -e; echo \"PID=$$\"", 20, 20).ComoComando();
            string testigo = Path.Combine(_raiz, "ejecutado");

            // Act
            ResultadoComando r = await GuardarAsync(h, $"touch '{testigo}'");
            ResultadoComando despues = await h.EjecutarAsync(Destino, "echo \"PID=$$ VIVO=${NS_VIVO-}\"", 20, 20).ComoComando();

            // Assert
            salida.WriteLine($"{r.Estado} {r.Aviso}");
            _ = antes.Estado.Should().Be(EstadoPeticionEnum.Completado, antes.Aviso);
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = r.Aviso.Should().StartWith("El comando NO se ejecutó: con guardarSalida=true");
            _ = File.Exists(testigo).Should().BeFalse();
            _ = despues.Estado.Should().Be(EstadoPeticionEnum.Completado, despues.Aviso);
            _ = despues.Salida.Should().Be($"{antes.Salida.Trim()} VIVO=1\n", "el shell sigue siendo el mismo, con su estado");
            _ = despues.Aviso.Should().NotContain("recreado");
        }
    }
}

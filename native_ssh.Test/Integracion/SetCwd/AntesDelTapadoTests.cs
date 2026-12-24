using System.Runtime.Versioning;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;
using Xunit.Abstractions;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Integracion.SetCwd
{
    // La salida de una herramienta por el shell (ssh_set_cwd, ssh_write_file) no se tapa al escribirse: native_ssh la
    // interpreta. Cuando un error la cita, no puede salir un trozo de un secreto de ssh_input de la sesión porque se haya
    // limpiado antes de taparla: aquí el $HOME de la cuenta se llama 'casa_' + ESC + el secreto, la ruta relativa se resuelve
    // con él (texto del servidor) y el script lo escribe en su error; al limpiar, ESC + la primera letra del secreto era una
    // secuencia de dos bytes, y el resto, ya sin reconocer, salía en el mensaje. Un bash local como servidor (ServidorBashLocal).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class AntesDelTapadoTests(ITestOutputHelper salida) : IDisposable
    {
        // Empieza por una letra: con ESC delante, la limpieza se la comía.
        private const string Secreto = "Lz7Kq2Wm9Pd4Rb";
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_antestapado_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        // Un trozo del secreto de 4 bytes o más en 'texto'.
        private static string? Trozo(string texto)
        {
            for (int i = 0; i + 4 <= Secreto.Length; i++)
                if (texto.Contains(Secreto.Substring(i, 4), StringComparison.Ordinal))
                    return Secreto.Substring(i, 4);
            return null;
        }

        private async Task<string> ErrorConElSecretoEnElHomeAsync(Func<HerramientasSsh, Task> herramienta)
        {
            string casa = Directory.CreateDirectory(Path.Combine(_directorio, "casa_\u001b" + Secreto)).FullName;
            await using ServidorBashLocal servidor = new(casa, casa);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));
            ResultadoComando lectura = await h.EjecutarAsync(ServidorBashLocal.Destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(servidor.Gestor, lectura.Id);
            _ = (await h.EnviarEntradaAsync(lectura.Id, Secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            Exception? error = await Record.ExceptionAsync(() => PorElFiltro(async () =>
            {
                await herramienta(h);
                return new CallToolResult { Content = [] };
            }));
            string mensaje = error.Should().BeOfType<NativeSshException>().Which.Message;
            salida.WriteLine(mensaje.Replace("\u001b", "\\e", StringComparison.Ordinal));
            return mensaje;
        }

        [Fact]
        public async Task SetCwdRelativo_ConUnEscAntesDelSecretoEnElHome_ElErrorNoEnsenaUnTrozo()
        {
            // Act
            string mensaje = await ErrorConElSecretoEnElHomeAsync(h => h.FijarDirectorioAsync(ServidorBashLocal.Destino, "no_existe"));

            // Assert
            _ = mensaje.Should().Contain("no_existe");
            _ = Trozo(mensaje).Should().BeNull("ningún trozo del secreto");
        }

        [Fact]
        public async Task EscrituraRelativa_ConUnEscAntesDelSecretoEnElHome_ElErrorNoEnsenaUnTrozo()
        {
            // Act
            string mensaje = await ErrorConElSecretoEnElHomeAsync(h => h.EscribirArchivoAsync(ServidorBashLocal.Destino, "no_existe/rel.txt", "x\n", overwrite: true));

            // Assert: el error cita el directorio (el temporal no se pudo crear en él), no el nombre del archivo.
            _ = mensaje.Should().Contain("no_existe");
            _ = Trozo(mensaje).Should().BeNull("ningún trozo del secreto");
        }
    }
}

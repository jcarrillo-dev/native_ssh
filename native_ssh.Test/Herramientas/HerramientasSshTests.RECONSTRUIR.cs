using System.Linq;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Utilidades;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Herramientas
{
    // La salida de una herramienta por el shell (aquí, la validación de ssh_set_cwd) no se tapa al escribirse: native_ssh la
    // interpreta. Con un secreto en la sesión, se tapa en crudo antes de limpiarla. Un ESC del servidor justo delante del
    // secreto (una ruta resuelta con un $HOME así) se comía al limpiar la primera letra del secreto, y el resto salía en el
    // error sin reconocer.
    public sealed partial class HerramientasSshTests
    {
        // Empieza por 'L' (0x4C): ESC y 'L' son una secuencia de dos bytes que la limpieza quita.
        private const string SecretoTrasEsc = "Lz7Kq2Wm9Pd4Rb";

        [Fact]
        public async Task SetCwd_ConUnEscDelanteDelSecretoEnElError_NoEnsenaUnTrozo()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "largo", esperarSegundos: 5).ComoComando();
            SesionShell sesion = _gestor.ListarSesiones().Single();
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoTrasEsc));

            // Act
            Exception? error = await Record.ExceptionAsync(() => PorElFiltro(async () =>
            {
                _ = await _herramientas.FijarDirectorioAsync("servidor", "ruta_esc_secreto");
                return new CallToolResult { Content = [] };
            }));

            // Assert
            string mensaje = error.Should().BeOfType<NativeSshException>().Which.Message;
            _ = mensaje.Should().Contain("ruta_esc_secreto").And.Contain(FiltroPrueba.Marca);
            for (int i = 0; i + 4 <= SecretoTrasEsc.Length; i++)
                _ = mensaje.Should().NotContain(SecretoTrasEsc.Substring(i, 4), "ningún trozo del secreto en el error");
        }
    }
}

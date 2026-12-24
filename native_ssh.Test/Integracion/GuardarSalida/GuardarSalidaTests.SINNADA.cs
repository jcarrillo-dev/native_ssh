using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Comun;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    // guardarSalida sin nada creado: un shell que llegó a anotarse para guardarSalida (al empezar a enviar el comando) sin que
    // su comando creara nada en el servidor (aquí, el directorio base no se pudo crear; con ssh_disconnect en el mismo turno,
    // el comando cortado antes de crearlo) no da después ninguna alarma: ni ssh_disconnect dice que no pudo comprobar si
    // quedaban archivos, ni el ssh_reset_shell siguiente que el borrado anterior falló. Antes los dos lo decían, y en el
    // servidor no había nada. Lo que sí pudo dejar algo sigue avisando: el directorio base sustituido por un enlace, aunque no
    // se creara nada, y el base movido con salidas creadas (Disconnect_ConElBaseMovido_DiceQueNoSePudoComprobar).
    public sealed partial class GuardarSalidaTests
    {
        // guardarSalida con el directorio que contiene el base sin escritura: el envoltorio no puede crear el base y el comando
        // no se ejecuta. Se devuelve la escritura después.
        private async Task<ResultadoComando> GuardarSinPoderCrearElBaseAsync(HerramientasSsh h)
        {
            _ = await h.EjecutarAsync(Destino, "true", esperarSegundos: 30).ComoComando();
            File.SetUnixFileMode(_raiz, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                return await GuardarAsync(h, "echo uno");
            }
            finally
            {
                Escribible(_raiz);
            }
        }

        [Fact]
        public async Task Disconnect_SinNadaCreadoNiDirectorioBase_NoAvisa()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando guardado = await GuardarSinPoderCrearElBaseAsync(h);

            // Act
            ResultadoAccion desconexion = await h.DesconectarAsync(Destino);

            // Assert
            salida.WriteLine($"{guardado.Estado} {guardado.Aviso}\n{desconexion.Mensaje}");
            using AssertionScope condiciones = new();
            _ = guardado.Estado.Should().Be(EstadoPeticionEnum.Error, "precondición: sin el directorio base, el comando no se ejecuta");
            _ = Directory.Exists(Base).Should().BeFalse("precondición: no se creó nada en el servidor");
            _ = desconexion.Mensaje.Should().NotContain("No se pudo comprobar").And.NotContain("guardarSalida", "no se creó nada, y en el servidor no hay nada que revisar");
        }

        [Fact]
        public async Task ResetSinNadaCreadoNiDirectorioBase_ElSiguienteResetNoDiceQueFallo()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            _ = await GuardarSinPoderCrearElBaseAsync(h);
            ResultadoAccion primero = h.ReiniciarShell(Destino);
            await EsperarBorradosDelResetAsync();

            // Act
            ResultadoAccion segundo = h.ReiniciarShell(Destino);

            // Assert
            salida.WriteLine($"{primero.Mensaje}\n{segundo.Mensaje}");
            _ = segundo.Mensaje.Should().NotContain("borrado del ssh_reset_shell anterior", "el anterior no tenía nada que borrar");
        }

        // El base sustituido por un enlace: aunque no se creara nada (el envoltorio no escribe en él), ssh_disconnect sigue
        // diciendo que no lo pudo comprobar.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Disconnect_ConElBaseSustituidoPorUnEnlace_SinNadaCreado_DiceQueNoSePudoComprobar(bool isEnlaceRoto)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string otro = Path.Combine(_raiz, "otro");
            if (!isEnlaceRoto)
                _ = Directory.CreateDirectory(otro);
            _ = Directory.CreateSymbolicLink(Base, otro);
            ResultadoComando guardado = await GuardarAsync(h, "echo uno");

            // Act
            ResultadoAccion desconexion = await h.DesconectarAsync(Destino);

            // Assert
            salida.WriteLine($"{guardado.Estado} {guardado.Aviso}\n{desconexion.Mensaje}");
            using AssertionScope condiciones = new();
            _ = guardado.Estado.Should().Be(EstadoPeticionEnum.Error, "precondición: el envoltorio no escribe en un base que es un enlace");
            _ = desconexion.Mensaje.Should().Contain("No se pudo comprobar");
        }
    }
}

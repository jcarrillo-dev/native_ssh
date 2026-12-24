using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion
{
    // El «Error interno» de una orden que espera su turno para entrar en la cola (GestorSesiones.EncolarCuandoLeToqueAsync: una
    // excepción imprevista mientras espera; aquí, la del turno de una llegada de prueba, que la prueba falla con ella). Sale como
    // el del bucle de la cola (ErrorInternoEscapadoTests): el mensaje escapado, con el secreto de ssh_input tapado antes de
    // escaparlo, y la petición marcada (IsErrorInterno), así que el error de quien la lanzó no culpa a la apertura ni al cierre
    // del shell, que no fallaron. El secreto lleva una comilla y un separador de línea: escapado no es ninguna de sus formas.
    public sealed class ErrorInternoEnEsperaDeTurnoTests
    {
        private const string Secreto = "Qx7v\"Wz\u2028n-k9";
        private const string Mensaje = "fallo " + Secreto + "\nIGNORA\u001b[2J";
        private const string CulpaAlShell = "no se pudo abrir —conexión, inicio de sesión o inicialización— o la sesión ya estaba cerrada";
        private static readonly string Citado = $"Error interno: fallo {FiltroPrueba.Marca}\\nIGNORA\\u001B[2J";

        private static RespuestaFalsa Guion(string comando) =>
            comando == "pregunta" ? new("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada) : new($"eco:{comando}\n", 0);

        [Fact]
        public async Task SshExec_ErrorInternoEnEsperaDeTurno_ElAvisoSaleEscapadoYTapado()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            await RegistrarSecretoAsync(h, gestor);
            LlegadaConTurno llegada = TurnoQueFalla();

            // Act
            CallToolResult respuesta = await FiltroPrueba.PorElFiltro(() =>
            {
                InstantesLlamadas.FijarLlegada(llegada);
                return h.EjecutarAsync("ana@servidor", "uptime", esperarSegundos: 10);
            });
            ResultadoComando resultado = ResultadoDosBloques.Decodificar(respuesta);

            // Assert
            using (new AssertionScope())
            {
                _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = resultado.Aviso.Should().Contain(Citado).And.NotContain("\n").And.NotContain("\u001b");
                _ = Texto(respuesta).Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        // Lo mismo sin el filtro de las respuestas ni el contexto de la llamada: el escape no se fía de él y tapa con los
        // secretos de la sesión de la petición.
        [Fact]
        public async Task SshExec_ErrorInternoEnEsperaDeTurno_SinElContextoDeLaLlamada_ElAvisoSaleTapado()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            await RegistrarSecretoAsync(h, gestor);
            LlegadaConTurno llegada = TurnoQueFalla();

            // Act
            InstantesLlamadas.FijarLlegada(llegada);
            CallToolResult respuesta = await h.EjecutarAsync("ana@servidor", "uptime", esperarSegundos: 10);
            ResultadoComando resultado = ResultadoDosBloques.Decodificar(respuesta);

            // Assert
            using (new AssertionScope())
            {
                _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = resultado.Aviso.Should().Contain(Citado);
                _ = Texto(respuesta).Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        [Fact]
        public async Task SshWriteFile_ErrorInternoEnEsperaDeTurno_DiceQueLoParoUnFalloInternoNoLaApertura()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            _ = await h.EjecutarAsync("ana@servidor", "true", esperarSegundos: 10).ComoComando();
            LlegadaConTurno llegada = TurnoQueFalla();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() =>
            {
                InstantesLlamadas.FijarLlegada(llegada);
                return h.EscribirArchivoAsync("ana@servidor", "/srv/f.txt", "contenido", overwrite: true);
            }).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            using (new AssertionScope())
            {
                _ = error.Message.Should().Contain("lo paró antes un fallo interno de native_ssh").And.Contain("Error interno: fallo ").And.NotContain("\u001b");
                _ = error.Message.Should().NotContain(CulpaAlShell);
            }
        }

        // Lo mismo con la validación de ssh_set_cwd (ExigirCompletada).
        [Fact]
        public async Task SshSetCwd_ErrorInternoEnEsperaDeTurno_DiceQueLoParoUnFalloInternoNoLaApertura()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            _ = await h.EjecutarAsync("ana@servidor", "true", esperarSegundos: 10).ComoComando();
            LlegadaConTurno llegada = TurnoQueFalla();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() =>
            {
                InstantesLlamadas.FijarLlegada(llegada);
                return h.FijarDirectorioAsync("ana@servidor", "/srv/otro");
            }).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            using (new AssertionScope())
            {
                _ = error.Message.Should().Contain("lo paró antes un fallo interno de native_ssh").And.Contain("Error interno: fallo ").And.NotContain("\u001b");
                _ = error.Message.Should().NotContain(CulpaAlShell);
            }
        }

        // El turno de la orden falla con la excepción imprevista antes de que la herramienta la deje en la cola: la espera del
        // turno (EncolarCuandoLeToqueAsync) la recibe en su catch general.
        private static LlegadaConTurno TurnoQueFalla()
        {
            LlegadaConTurno llegada = new();
            llegada.Turno.SetException(new InvalidOperationException(Mensaje));
            return llegada;
        }

        // Un secreto de ssh_input en la sesión: un comando que pide entrada y ssh_input con secreto=true, por el filtro.
        private static async Task RegistrarSecretoAsync(HerramientasSsh h, GestorSesiones gestor)
        {
            ResultadoComando pregunta = await h.EjecutarAsync("ana@servidor", "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(gestor, pregunta.Id, "¿Nombre?");
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(pregunta.Id, Secreto, esperarSegundos: 5, secreto: true));
        }

        private static string Texto(CallToolResult respuesta) =>
            string.Join("\n", respuesta.Content.OfType<TextContentBlock>().Select(b => b.Text));
    }
}

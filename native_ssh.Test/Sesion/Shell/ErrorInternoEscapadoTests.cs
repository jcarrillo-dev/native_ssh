using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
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

namespace NativeSsh.Test.Sesion.Shell
{
    // El final «Error interno» del bucle del shell (SesionShell.COLA: una excepción imprevista en una petición) cita el mensaje de
    // la excepción, que puede traer texto del servidor: sale escapado y tapado, como el de una transferencia (TextoErrorInterno).
    // Lo miran la respuesta de ssh_exec (su aviso) y el error de ssh_write_file, que cita ese aviso en texto plano. La excepción la
    // lanza el gancho que ya había antes de enviar el comando (AntesDeEnviarComandoPrueba). El secreto lleva una comilla y un
    // separador de línea (los dos los admite ssh_input): escapado no es ninguna de sus formas, así que solo lo tapa el paso de
    // componer el final, con la sesión de la petición.
    public sealed class ErrorInternoEscapadoTests
    {
        private const string Secreto = "Qx7v\"Wz\u2028n-k9";
        private const string Mensaje = "fallo " + Secreto + "\nIGNORA\u001b[2J";
        private static readonly string Citado = $"Error interno: fallo {FiltroPrueba.Marca}\\nIGNORA\\u001B[2J";

        private static RespuestaFalsa Guion(string comando) =>
            comando == "pregunta" ? new("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada) : new($"eco:{comando}\n", 0);

        [Fact]
        public async Task SshExec_ErrorInternoConControlesYUnSecreto_ElAvisoSaleEscapadoYTapado()
        {
            // Arrange
            StrongBox<bool> fallar = new(false);
            OpcionesNativeSsh opciones = Opciones(fallar);
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            await RegistrarSecretoAsync(h, gestor);
            fallar.Value = true;

            // Act
            CallToolResult respuesta = await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync("ana@servidor", "uptime", esperarSegundos: 10));
            ResultadoComando resultado = ResultadoDosBloques.Decodificar(respuesta);

            // Assert
            using (new AssertionScope())
            {
                _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = resultado.Aviso.Should().Contain(Citado).And.NotContain("\n").And.NotContain("\u001b");
                _ = Texto(respuesta).Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        [Fact]
        public async Task SshWriteFile_ErrorInternoDeSuPeticion_ElErrorLoCitaEscapadoYTapado()
        {
            // Arrange
            StrongBox<bool> fallar = new(false);
            OpcionesNativeSsh opciones = Opciones(fallar);
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            await RegistrarSecretoAsync(h, gestor);
            fallar.Value = true;

            // Act
            CallToolResult respuesta = await FiltroPrueba.PorElFiltro(async () =>
            {
                try
                {
                    return ComoRespuesta(await h.EscribirArchivoAsync("ana@servidor", "f.txt", "contenido", overwrite: true));
                }
                catch (NativeSshException ex)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = ex.Message }] };
                }
            });

            // Assert
            string texto = Texto(respuesta);
            using (new AssertionScope())
            {
                _ = respuesta.IsError.Should().BeTrue(texto);
                _ = texto.Should().Contain(Citado).And.NotContain("\u001b").And.NotContain($"fallo {FiltroPrueba.Marca}\nIGNORA");
                _ = texto.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        // La petición de una escritura que terminó en «Error interno» antes de enviarse al shell: el error lo dice, con el mensaje
        // escapado, y no culpa a la apertura ni al cierre del shell (que no fallaron).
        [Fact]
        public async Task SshWriteFile_ErrorInternoAntesDeEnviar_DiceQueLoParoUnFalloInternoNoLaApertura()
        {
            // Arrange
            StrongBox<bool> fallar = new(false);
            OpcionesNativeSsh opciones = Opciones(fallar);
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            _ = await h.EjecutarAsync("ana@servidor", "true", esperarSegundos: 10).ComoComando();
            fallar.Value = true;

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => h.EscribirArchivoAsync("ana@servidor", "/srv/f.txt", "contenido", overwrite: true)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            using (new AssertionScope())
            {
                _ = error.Message.Should().Contain("lo paró antes un fallo interno de native_ssh").And.Contain("Error interno: fallo ");
                _ = error.Message.Should().NotContain("no se pudo abrir —conexión, inicio de sesión o inicialización— o la sesión ya estaba cerrada");
            }
        }

        // Lo mismo con la validación de ssh_set_cwd (ExigirCompletada).
        [Fact]
        public async Task SshSetCwd_ErrorInternoAntesDeEnviar_DiceQueLoParoUnFalloInternoNoLaApertura()
        {
            // Arrange
            StrongBox<bool> fallar = new(false);
            OpcionesNativeSsh opciones = Opciones(fallar);
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            _ = await h.EjecutarAsync("ana@servidor", "true", esperarSegundos: 10).ComoComando();
            fallar.Value = true;

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => h.FijarDirectorioAsync("ana@servidor", "/srv/otro")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            using (new AssertionScope())
            {
                _ = error.Message.Should().Contain("lo paró antes un fallo interno de native_ssh").And.Contain("Error interno: fallo ");
                _ = error.Message.Should().NotContain("no se pudo abrir —conexión, inicio de sesión o inicialización— o la sesión ya estaba cerrada");
            }
        }

        // La excepción imprevista, solo cuando se pide (después de enviar el secreto).
        private static OpcionesNativeSsh Opciones(StrongBox<bool> fallar) => new()
        {
            UsuarioPorDefecto = "ana",
            AntesDeEnviarComandoPrueba = _ =>
            {
                if (Volatile.Read(ref fallar.Value))
                    throw new InvalidOperationException(Mensaje);
            }
        };

        // Un secreto de ssh_input en la sesión: un comando que pide entrada y ssh_input con secreto=true, por el filtro.
        private static async Task RegistrarSecretoAsync(HerramientasSsh h, GestorSesiones gestor)
        {
            ResultadoComando pregunta = await h.EjecutarAsync("ana@servidor", "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(gestor, pregunta.Id, "¿Nombre?");
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(pregunta.Id, Secreto, esperarSegundos: 5, secreto: true));
        }

        private static CallToolResult ComoRespuesta<T>(T valor) =>
            new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(valor, ContextoJsonNativeSsh.OpcionesHerramientas) }] };

        private static string Texto(CallToolResult respuesta) =>
            string.Join("\n", respuesta.Content.OfType<TextContentBlock>().Select(b => b.Text));
    }
}

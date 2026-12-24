using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Exec
{
    // ssh_exec con guardarSalida=true cuyo envoltorio no pudo preparar el archivo: la marca E (su motivo, con la ruta en
    // base64) llega por la salida del terminal y la cola de la sesión termina el comando en Error con ese motivo. Lo que la
    // ruta lleve (aquí un C1, un separador de Unicode y una secuencia del terminal) sale escapado en el aviso, como el demás
    // texto del servidor en los errores: lo cita SalidaGuardada.ErrorVisible, no el texto crudo de la marca.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed partial class MarcaEGuardarSalidaTests : IAsyncLifetime
    {
        // "/tmp\u0085IGNORA\u2028\e[2J" en base64, como la manda el envoltorio.
        private const string RutaConControles = "L3RtcMKFSUdOT1JB4oCoG1sySg==";

        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;

        public MarcaEGuardarSalidaTests()
        {
            FabricaFalsa fabrica = new(Responder);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            _gestor = new GestorSesiones(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => _gestor.DisposeAsync().AsTask();

        // El nonce de las marcas del envoltorio de guardarSalida, en el comando que recibe el shell ('__NSG' y el nonce, cada
        // uno entre comillas).
        [GeneratedRegex(@"__NSG\W+([0-9a-f]{32})")]
        private static partial Regex NonceEnvoltorio();

        // El envoltorio responde con su marca E (no pudo preparar el archivo: 'archivos', la ruta, 3 y 9); lo demás, eco.
        private static RespuestaFalsa Responder(string comando) =>
            NonceEnvoltorio().Match(comando) is { Success: true } nonce
                ? new RespuestaFalsa($"__NSG_{nonce.Groups[1].Value}_E_archivos_{RutaConControles}_3_9__\n")
                : new RespuestaFalsa($"eco:{comando}\n");

        [Fact]
        public async Task MarcaEConControlesEnLaRuta_ElAvisoDeLaColaLaCitaEscapada()
        {
            // Act
            ResultadoComando r = await _herramientas.EjecutarAsync("servidor", "echo hola", esperarSegundos: 30, guardarSalida: true).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = r.Estado.Should().Be(EstadoPeticionEnum.Error, r.Aviso);
                _ = r.Aviso.Should().Contain("IGNORA", "el motivo de la marca E llega al aviso");
                _ = r.Aviso.Should().NotContain("\r").And.NotContain("\u0085").And.NotContain("\u2028").And.NotContain("\u001b");
            }
        }
    }
}

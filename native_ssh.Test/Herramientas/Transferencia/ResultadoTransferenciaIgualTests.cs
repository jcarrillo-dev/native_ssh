using System.Reflection;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Configuracion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // El resultado de una transferencia es un texto que compone native_ssh con lo que dio el servidor y rutas de los dos lados, y lo
    // dan cuatro respuestas: ssh_status, ssh_output, ssh_cancel y la de la propia herramienta. Las cuatro dan el mismo texto: se tapa
    // una vez, al terminar, con los secretos de todas las sesiones abiertas (Peticion.TryFinalizarConTexto). Con la salida tapada
    // aparte y solo con los de su sesión, el secreto de otra salía por las otras tres, entero o detrás de la marca de uno de la suya
    // que lleva dentro.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class ResultadoTransferenciaIgualTests
    {
        private const string DeLaPropia = "hunter2-Qx";
        private const string DeLaOtra = "hunter2-Qx-prod-2024";

        [Theory]
        [InlineData(false, DeLaOtra, true)]
        [InlineData(true, DeLaOtra, true)]
        [InlineData(false, DeLaOtra, false)]
        [InlineData(true, DeLaOtra, false)]
        [InlineData(false, "hunter2-Qx\u001b[0m-prod-2024", true)]
        [InlineData(true, "hunter2-Qx\t-prod-2024", false)]
        [InlineData(true, DeLaPropia, true)]
        public async Task ResultadoConElSecretoDeOtraSesionAbierta_LasCuatroRespuestasDanElMismoTextoTapado(bool isPropiaConSecreto, string enElTexto, bool isCompletada)
        {
            // Arrange
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(DeLaOtra));
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(new FabricaFalsa(static _ => new RespuestaFalsa("ok\n")), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            try
            {
                SesionDeLlamada llamada = gestor.Atar("ana@127.0.0.1");
                if (isPropiaConSecreto)
                    _ = llamada.Sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(DeLaPropia));
                EstadoTransferencia transferencia = new("ssh_download_file", "/srv/a.bin", "/bandeja/a.bin", TimeProvider.System);
                Peticion peticion = gestor.RegistrarTransferencia(llamada, transferencia, TimeSpan.FromSeconds(30), Guid.NewGuid());
                string Resultado(string valor) => isCompletada ? $"Bajado '/srv/a.bin' a '/bandeja/{valor}/a.bin': 10 bytes, sha256 comprobado." : $"La bajada falló. stderr del servidor: no se pudo abrir '/srv/{valor}/a.bin'. Repite la llamada para reanudar.";
                string esperado = Resultado(isPropiaConSecreto || enElTexto != DeLaPropia ? TapadoSecretos.Marca : enElTexto);

                // Act
                _ = peticion.TryFinalizarConTexto(isCompletada ? EstadoPeticionEnum.Completado : EstadoPeticionEnum.Error, isCompletada ? 0 : 1, Resultado(enElTexto), aviso: null).Should().BeTrue();
                string? estado = herramientas.Estado("ana@127.0.0.1").Transferencias![0].Resultado;
                string salida = (await FiltroPrueba.PorElFiltro(() => herramientas.LeerSalidaAsync(peticion.IdTexto, 0, 0)).ComoComando()).Salida;
                string cancelada = (await FiltroPrueba.PorElFiltro(() => herramientas.CancelarAsync(peticion.IdTexto)).ComoComando()).Salida;
                string directa = await RespuestaDirectaAsync(herramientas, peticion);

                // Assert
                using AssertionScope condiciones = new();
                _ = estado.Should().Be(esperado, "ssh_status");
                _ = salida.Should().Be(esperado, "ssh_output");
                _ = cancelada.Should().Be(esperado, "ssh_cancel de una petición ya terminada");
                _ = directa.Should().Be(isCompletada ? esperado : $"{esperado} (petición {peticion.IdTexto}, estado Error).", "la respuesta de la herramienta");
            }
            finally
            {
                otra.Liberar();
            }
        }

        // La respuesta de ssh_upload_file y ssh_download_file (HerramientasSsh.ResponderTransferenciaAsync) por la frontera de las
        // respuestas: la salida de sus dos bloques o, si no se completó, el mensaje de su error (sin el aviso de la marca que pone
        // detrás la frontera).
        private static async Task<string> RespuestaDirectaAsync(HerramientasSsh herramientas, Peticion peticion)
        {
            MethodInfo responder = typeof(HerramientasSsh).GetMethod("ResponderTransferenciaAsync", BindingFlags.NonPublic | BindingFlags.Instance, [typeof(Peticion), typeof(int), typeof(CancellationToken)]) ?? throw new InvalidOperationException("HerramientasSsh ya no tiene ResponderTransferenciaAsync: esta prueba hay que llevarla a donde responda ahora una transferencia.");
            try
            {
                return (await FiltroPrueba.PorElFiltro(() => (Task<CallToolResult>)responder.Invoke(herramientas, [peticion, 0, CancellationToken.None])!).ComoComando()).Salida;
            }
            catch (NativeSshException ex)
            {
                int aviso = ex.Message.IndexOf(TapadoSecretos.Aviso, StringComparison.Ordinal);
                return aviso < 0 ? ex.Message : ex.Message[..aviso].TrimEnd();
            }
        }
    }
}

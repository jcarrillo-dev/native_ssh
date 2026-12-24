using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // Un comando que ssh_reset_shell corta (al momento, sin Ctrl+C) y cuya salida llevaba un secreto de ssh_input: ssh_output de
    // su id, por la frontera de las respuestas (como lo ve el modelo), da la marca y su aviso, nunca el secreto, y el aviso del
    // reset. Dos formas: el comando que recibe el secreto lo imprime y se queda bloqueado, u otro comando posterior de la sesión
    // lo imprime (de una variable del shell: el comando no lo lleva) y se queda bloqueado. El bloqueo es una orden externa
    // (sleep), no una interna detrás de un read (la excepción de bash que dice la descripción de ssh_reset_shell).
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ResetConSecretoTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd.Dispose();
            }
        }

        private HerramientasSsh Herramientas()
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        // Todo el texto de una respuesta (los dos bloques), para buscar el secreto también en el de control.
        private static string Texto(CallToolResult respuesta) => string.Join("\n", respuesta.Content.OfType<TextContentBlock>().Select(b => b.Text));

        [Theory]
        [InlineData("mismo")]
        [InlineData("otro")]
        public async Task ComandoCortadoPorElResetConUnSecretoEnSuSalida_Ssh_outputDaLaMarcaYSuAvisoNuncaElSecreto(string forma)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            string secreto = $"CortadoPorElReset{RandomNumberGenerator.GetInt32(10_000_000, 99_999_999).ToString(CultureInfo.InvariantCulture)}";
            string marca = RandomNumberGenerator.GetInt32(10_000_000, 99_999_999).ToString(CultureInfo.InvariantCulture);
            string imprimir = $"printf 'eco:%s:fin\\n' \"$S\"; sleep 20.{marca}";
            ResultadoComando lanzado;
            if (forma == "mismo")
            {
                lanzado = await h.EjecutarAsync(destino, $"read -rs S; {imprimir}", esperarSegundos: 0, timeoutSegundos: 120).ComoComando();
                await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, lanzado.Id);
                _ = await h.EnviarEntradaAsync(lanzado.Id, secreto, esperarSegundos: 0, secreto: true);
            }
            else
            {
                ResultadoComando lectura = await h.EjecutarAsync(destino, "read -rs S; echo leida", esperarSegundos: 0).ComoComando();
                await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, lectura.Id);
                ResultadoComando entrada = await h.EnviarEntradaAsync(lectura.Id, secreto, esperarSegundos: 10, secreto: true).ComoComando();
                _ = entrada.Estado.Should().Be(EstadoPeticionEnum.Completado, entrada.Salida);
                lanzado = await h.EjecutarAsync(destino, imprimir, esperarSegundos: 0, timeoutSegundos: 120).ComoComando();
            }

            await EsperasPrueba.EsperarSalidaAsync(_gestor!, lanzado.Id, ":fin");

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(destino);
            // Desde 0: la respuesta del ssh_input de arriba, que se descarta, puede haber dado ya la línea del eco si llegó antes
            // de componerla (sin desdeByte, la lectura empieza en lo que aún no se dio).
            CallToolResult respuesta = await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(lanzado.Id, desdeByte: 0, esperarSegundos: 15));
            ResultadoComando final = ResultadoDosBloques.Decodificar(respuesta);

            // Assert
            salida.WriteLine($"forma {forma}; reinicio '{reinicio.Mensaje}'; final {final.Estado} {final.CodigoSalida} '{final.Salida}' aviso '{final.Aviso}'");
            _ = reinicio.IsHecho.Should().BeTrue(reinicio.Mensaje);
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = final.Aviso.Should().Contain("ssh_reset_shell", "el aviso del reset que lo cortó");
            _ = final.Salida.Should().Contain($"eco:{FiltroPrueba.Marca}:fin", "la salida que llevaba el secreto sale con la marca");
            _ = Texto(respuesta).Should().NotContain(secreto, "ni la salida ni el control dan el secreto");
            _ = FiltroPrueba.Veces(final.Aviso ?? string.Empty, FiltroPrueba.AvisoMarca).Should().Be(1, "la respuesta enseña la marca y lo avisa una vez");
        }
    }
}

using System.Diagnostics.CodeAnalysis;
using System.Linq;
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
    // guardarSalida sin sitio donde se guarda: lo dice el código del canal de la vista previa (SalidaGuardada.CodigoSinEspacio, sumado
    // al de la vista previa), y la respuesta no da la salida por completa. Con el disco lleno de verdad, en contenedores
    // (ContenedorSudoTests.GuardarSalida_SinSitioDondeSeGuarda_NoSeDaPorCompleta).
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed partial class SinSitioGuardarSalidaTests : IAsyncLifetime
    {
        private const string Mirar = "stat -f -c %a/%b";

        private readonly FabricaFalsa _fabrica;
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;
        private int _lineas;
        private int _codigo;
        private bool _isPideEntrada;

        public SinSitioGuardarSalidaTests()
        {
            _fabrica = new FabricaFalsa(Responder);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => _gestor.DisposeAsync().AsTask();

        [GeneratedRegex(@"__NSG\W+(?<nonce>[0-9a-f]{32})")]
        private static partial Regex NonceEnvoltorio();

        [GeneratedRegex(@"/tmp/native_ssh-[^/']+/[0-9a-f]{32}/[^/']+\.out")]
        private static partial Regex RutaGuardada();

        // El envoltorio da la ruta de su archivo y el recuento de la fila (y, si se pide, espera entrada antes de acabar); el canal de la
        // vista previa, tres líneas (o ninguna) y el código de la fila; lo demás, eco.
        private RespuestaFalsa Responder(string comando)
        {
            if (comando.Contains(Mirar, StringComparison.Ordinal))
                return new RespuestaFalsa(comando.Contains("head -c", StringComparison.Ordinal) ? "a\nb\nc\n" : string.Empty, _codigo);
            if (NonceEnvoltorio().Match(comando) is not { Success: true } marca)
                return new RespuestaFalsa($"eco:{comando}\n");
            string n = marca.Groups["nonce"].Value;
            string ruta = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(RutaGuardada().Match(comando).Value));
            return new RespuestaFalsa($"__NSG_{n}_A_{ruta}__\n__NSG_{n}_F_{_lineas}_{_lineas * 2}_0__\n", 0, _isPideEntrada ? ComportamientoFalsoEnum.PideEntrada : ComportamientoFalsoEnum.Normal);
        }

        // Un código con ese mismo bit que no es del script (9, 13, 24, 127) es un fallo de la lectura: ni disco lleno ni vista previa.
        [Theory]
        [InlineData(3, 0, false, true)]
        [InlineData(3, 4, false, true)]
        [InlineData(3, 8, true, true)]
        [InlineData(3, 12, true, true)]
        [InlineData(3, 9, false, false)]
        [InlineData(3, 13, false, false)]
        [InlineData(3, 24, false, false)]
        [InlineData(3, 127, false, false)]
        [InlineData(0, 0, false, false)]
        [InlineData(0, 8, true, false)]
        [InlineData(0, 9, false, false)]
        public async Task ElCodigoDelCanal_DiceSiLaSalidaPuedeEstarCortada(int lineas, int codigo, bool isCortada, bool hasVista)
        {
            // Arrange
            (_lineas, _codigo) = (lineas, codigo);

            // Act
            ResultadoComando r = await _herramientas.EjecutarAsync("servidor", "echo hola", esperarSegundos: 30, guardarSalida: true).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Aviso);
            _ = r.Lineas.Should().Be(lineas, "precondición: la respuesta es la de un comando guardado");
            string[] miradas = [.. _fabrica.Ultima!.Comandos.Where(static c => c.Contains(Mirar, StringComparison.Ordinal))];
            _ = miradas.Should().ContainSingle();
            _ = miradas.Any(static c => c.Contains("head -c", StringComparison.Ordinal)).Should().Be(lineas > 0, "sin líneas no se lee nada del archivo");
            _ = r.Aviso.Should().StartWith($"Salida{(isCortada ? string.Empty : " completa")} guardada en {r.Archivo}");
            _ = r.Aviso!.Contains("PUEDE ESTAR CORTADA", StringComparison.Ordinal).Should().Be(isCortada, r.Aviso);
            // Con el 4 (también dentro del 12), la última línea llegó cortada y lo dice.
            _ = r.Salida.Contains($"a\nb\nc{(codigo is 4 or 12 ? " […]" : string.Empty)}\n", StringComparison.Ordinal).Should().Be(hasVista, r.Salida);
            _ = r.Aviso.Contains("Sin vista previa", StringComparison.Ordinal).Should().Be(lineas > 0 && !hasVista, r.Aviso);
        }

        // Con un secreto propio de menos de cuatro bytes, que en el archivo está en claro: se mira el sitio sin leer nada de él.
        [Theory]
        [InlineData(8, true)]
        [InlineData(0, false)]
        public async Task ConUnSecretoPropio_SeMiraElSitioSinLeerElArchivo(int codigo, bool isCortada)
        {
            // Arrange
            (_lineas, _codigo, _isPideEntrada) = (3, codigo, true);
            ResultadoComando lector = await _herramientas.EjecutarAsync("servidor", "read -r x", esperarSegundos: 0, guardarSalida: true).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor, lector.Id);

            // Act
            ResultadoComando r = await _herramientas.EnviarEntradaAsync(lector.Id, "Sc1", esperarSegundos: 30, secreto: true).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Aviso);
            _ = _fabrica.Ultima!.Comandos.Where(static c => c.Contains(Mirar, StringComparison.Ordinal)).Should().ContainSingle().Which.Should().NotContain("head -c");
            _ = r.Aviso.Should().StartWith($"Salida{(isCortada ? string.Empty : " completa")} guardada en {r.Archivo}").And.Contain("Sin vista previa: se envió un secreto");
            _ = r.Aviso!.Contains("PUEDE ESTAR CORTADA", StringComparison.Ordinal).Should().Be(isCortada, r.Aviso);
        }
    }
}

using System.Diagnostics.CodeAnalysis;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // La salida de la lectura previa de ssh_replace_file_content es el archivo en base64. La petición terminada se queda en el
    // registro (ssh_status, hasta 64) y nada vuelve a leer esa salida: se libera (a cero) en todos los finales de la llamada,
    // también cuando la lectura termina con un código distinto de 0, vence, se cancela o el shell se pierde a mitad.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class ReemplazoSalidaLecturaTests : IAsyncLifetime
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(20);
        private static readonly byte[] Archivo = "CLAVE_SECRETA=valor-de-prueba\nlinea 2\n"u8.ToArray();
        private readonly OpcionesNativeSsh _opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
        private readonly GestorSesiones _gestor;
        private Func<string, RespuestaFalsa> _lectura = _ => new RespuestaFalsa(string.Empty, 0);

        public ReemplazoSalidaLecturaTests()
        {
            FabricaFalsa fabrica = new(comando => comando.Contains("INICIO ", StringComparison.Ordinal) ? _lectura(comando) : new RespuestaFalsa(string.Empty, 0));
            _gestor = new GestorSesiones(fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        // El principio de lo que escribe el script de la lectura: la marca de inicio con el id de la llamada y el base64.
        private static string PrincipioDeLaLectura(string comando)
        {
            int posicion = comando.IndexOf("INICIO ", StringComparison.Ordinal) + "INICIO ".Length;
            return $"__NS_B64_INICIO_{comando[posicion..(posicion + 32)]}__\n{Convert.ToBase64String(Archivo)}\n";
        }

        private Peticion PeticionLectura() => _gestor.ListarPeticiones().Single(p => p.Descripcion.Contains("(lectura)", StringComparison.Ordinal));

        private static int BytesLegibles(Peticion peticion)
        {
            byte[] destino = new byte[4096];
            return peticion.Salida.Leer(0, destino).Copiados;
        }

        private Task<ResultadoEscritura> ReemplazarAsync(HerramientasSsh herramientas, CancellationToken cancelacion = default) =>
            herramientas.ReemplazarContenidoArchivoAsync("servidor", "/srv/app/.env", "linea 2", "linea dos", cancellationToken: cancelacion);

        [Fact]
        public async Task LecturaConCodigoDistintoDeCero_SuSalidaSeLibera()
        {
            // Arrange
            _lectura = comando => new RespuestaFalsa(PrincipioDeLaLectura(comando), 88);
            HerramientasSsh herramientas = new(_gestor, _opciones);

            // Act
            Exception? error = await Record.ExceptionAsync(() => ReemplazarAsync(herramientas));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("no se pudo leer");
            Peticion lectura = PeticionLectura();
            _ = lectura.Salida.Longitud.Should().BePositive("la lectura llegó a escribir el archivo en su salida");
            _ = BytesLegibles(lectura).Should().Be(0, "la salida de la lectura (el archivo en base64) no se queda en el registro");
        }

        [Fact]
        public async Task LecturaVencida_SuSalidaSeLibera()
        {
            // Arrange: la sesión y el shell, abiertos antes con otro comando, como en las de la cancelación y del shell perdido
            // (que esperan a que la lectura escriba): el plazo forzado de 500 ms es el de la lectura, y con la carga del arranque
            // de la suite se gastaba en abrirlos y la lectura no llegaba a escribir nada.
            _lectura = comando => new RespuestaFalsa(PrincipioDeLaLectura(comando), 0, ComportamientoFalsoEnum.Colgado);
            _ = await new HerramientasSsh(_gestor, _opciones).EjecutarAsync("servidor", "true", esperarSegundos: 20).WaitAsync(Limite);
            HerramientasSsh herramientas = new(_gestor, _opciones) { TimeoutForzado = TimeSpan.FromMilliseconds(500) };

            // Act
            Exception? error = await Record.ExceptionAsync(() => ReemplazarAsync(herramientas).WaitAsync(Limite));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            Peticion lectura = PeticionLectura();
            _ = lectura.Estado.Should().NotBe(EstadoPeticionEnum.Completado);
            _ = lectura.Salida.Longitud.Should().BePositive("la lectura llegó a escribir el archivo en su salida");
            _ = BytesLegibles(lectura).Should().Be(0, "la salida de la lectura (el archivo en base64) no se queda en el registro");
        }

        [Fact]
        public async Task LecturaCancelada_SuSalidaSeLibera()
        {
            // Arrange
            _lectura = comando => new RespuestaFalsa(PrincipioDeLaLectura(comando), 0, ComportamientoFalsoEnum.Colgado);
            HerramientasSsh herramientas = new(_gestor, _opciones);
            using CancellationTokenSource cancelacion = new();
            Task<ResultadoEscritura> reemplazo = ReemplazarAsync(herramientas, cancelacion.Token);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Descripcion.Contains("(lectura)", StringComparison.Ordinal) && p.Salida.Longitud > 0), Limite);

            // Act
            cancelacion.Cancel();
            Exception? error = await Record.ExceptionAsync(() => reemplazo.WaitAsync(Limite));

            // Assert
            _ = error.Should().BeAssignableTo<OperationCanceledException>();
            _ = BytesLegibles(PeticionLectura()).Should().Be(0, "la salida de la lectura (el archivo en base64) no se queda en el registro");
        }

        [Fact]
        public async Task ShellPerdidoDuranteLaLectura_SuSalidaSeLibera()
        {
            // Arrange
            _lectura = comando => new RespuestaFalsa(PrincipioDeLaLectura(comando), 0, ComportamientoFalsoEnum.Colgado);
            HerramientasSsh herramientas = new(_gestor, _opciones);
            Task<ResultadoEscritura> reemplazo = ReemplazarAsync(herramientas);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Descripcion.Contains("(lectura)", StringComparison.Ordinal) && p.Salida.Longitud > 0), Limite);
            Peticion lectura = PeticionLectura();

            // Act
            _ = await herramientas.DesconectarAsync("servidor");
            Exception? error = await Record.ExceptionAsync(() => reemplazo.WaitAsync(Limite));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            _ = lectura.Estado.Should().NotBe(EstadoPeticionEnum.Completado);
            _ = BytesLegibles(lectura).Should().Be(0, "la salida de la lectura (el archivo en base64) no se queda en el registro");
        }
    }
}

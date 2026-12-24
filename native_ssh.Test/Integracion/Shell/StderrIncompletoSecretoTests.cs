using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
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
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Integracion.Shell
{
    // Un stderr que llega incompleto puede acabar a mitad de un secreto de ssh_input de la sesión: ese principio no es el
    // secreto entero y ni el tapado ni la frontera lo reconocen. Dos caminos, con un perfil (el BASH_ENV que lee el 'bash -c'
    // de los canales exec; el shell de ssh_exec, interactivo, no lo lee, y por él llega el secreto):
    // - el programa arranca y el perfil le corta stderr ('exec 2> >(head -c N >&2)') a mitad de su línea de error, que cita
    //   una ruta con el secreto: se barre N para que el corte caiga en cada byte;
    // - un canal con flujo (la bajada) conserva solo los primeros 16 KiB de stderr y tira el resto: el perfil escribe en
    //   stderr de modo que el secreto quede partido en el byte 16384.
    // El error que cita ese stderr no deja ver el principio del secreto.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class StderrIncompletoSecretoTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Secreto = "Pf7Kd2Lq9Wv4Mn6Br3";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_stderrincompleto_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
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
                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private string Perfil => Path.Combine(_directorio, "perfil.sh");

        // Un trozo del secreto de 4 bytes o más en 'texto'.
        private static string? Trozo(string texto)
        {
            for (int i = 0; i + 4 <= Secreto.Length; i++)
                if (texto.Contains(Secreto.Substring(i, 4), StringComparison.Ordinal))
                    return Secreto.Substring(i, 4);
            return null;
        }

        // El sshd con el perfil, las herramientas (con bandeja para la bajada) y el secreto ya enviado con secreto=true.
        private async Task<(HerramientasSsh Herramientas, string Destino)> PrepararAsync()
        {
            _sshd = new SshdPropio($"SetEnv BASH_ENV={Perfil}");
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with
            {
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns")
            };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            ResultadoComando lectura = await h.EjecutarAsync(destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor, lectura.Id);
            _ = (await h.EnviarEntradaAsync(lectura.Id, Secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            return (h, destino);
        }

        [Fact]
        public async Task ProgramaArrancado_StderrCortadoAMitadDeUnSecreto_ElErrorNoDejaVerSuPrincipio()
        {
            // Arrange
            await File.WriteAllTextAsync(Perfil, string.Empty);
            (HerramientasSsh h, string destino) = await PrepararAsync();
            string ruta = Path.Combine(_directorio, "dir_" + Secreto, "no_existe.txt");
            List<string> mal = [];
            List<string> sinAviso = [];
            List<string> conAviso = [];
            List<int> conRutaEntera = [];
            List<int> conRutaEnteraYAviso = [];
            int conSecretoPartido = 0;

            // Act: el corte cae en cada byte, del principio de stderr a pasada la ruta.
            for (int n = 1; n <= 400; n++)
            {
                await File.WriteAllTextAsync(Perfil, $"exec 2> >(head -c {n} >&2)\n");
                Exception? error = await Record.ExceptionAsync(() => PorElFiltro(async () => new CallToolResult { Content = [new TextContentBlock { Text = await h.LeerArchivoAsync(destino, ruta) }] }));
                string mensaje = error?.Message ?? string.Empty;
                if (mensaje.Contains("dir_" + Secreto[..4], StringComparison.Ordinal) || mensaje.Contains("dir_[native_ssh", StringComparison.Ordinal))
                    conSecretoPartido++;
                if (Trozo(mensaje) is { } trozo)
                    mal.Add($"N={n}: «{trozo}» en «{mensaje[..Math.Min(mensaje.Length, 300)]}»");
                // El error del programa ya se cita, pero la ruta no llegó entera: el corte se dice.
                if (mensaje.Contains("no existe", StringComparison.Ordinal) && !mensaje.Contains("no_existe.txt", StringComparison.Ordinal) && !mensaje.Contains(" […]", StringComparison.Ordinal))
                    sinAviso.Add($"N={n}: «{mensaje[..Math.Min(mensaje.Length, 300)]}»");
                if (mensaje.Contains(" […]", StringComparison.Ordinal) && mensaje.Contains("/dir_", StringComparison.Ordinal))
                    conAviso.Add($"N={n}: «{mensaje[..Math.Min(mensaje.Length, 300)]}»");
                if (mensaje.Contains("no_existe.txt", StringComparison.Ordinal))
                {
                    conRutaEntera.Add(n);
                    if (mensaje.Contains(" […]", StringComparison.Ordinal))
                        conRutaEnteraYAviso.Add(n);
                }
            }

            salida.WriteLine($"{conSecretoPartido} errores citan la ruta; {mal.Count} mal:\n{string.Join('\n', mal)}\n{sinAviso.Count} sin « […]»:\n{string.Join('\n', sinAviso)}\n{conAviso.Count} con « […]» y la ruta cortada en su último directorio:\n{string.Join('\n', conAviso)}");

            // Assert
            _ = mal.Should().BeEmpty();
            _ = sinAviso.Should().BeEmpty();
            // Con la ruta entera, « […]» solo donde no se puede saber si el programa terminó de escribir: el corte que deja la
            // ruta sin su salto de línea y el que cae justo antes de la línea de fin de stderr. Un trozo de esa línea (con el
            // nonce de la llamada) dice que lo de delante llegó entero.
            salida.WriteLine($"con la ruta entera: {conRutaEntera.Count}; con « […]»: {string.Join(", ", conRutaEnteraYAviso)}");
            _ = conRutaEntera.Should().NotBeEmpty();
            _ = conRutaEnteraYAviso.Should().HaveCountLessThanOrEqualTo(2).And.Equal(conRutaEntera.Take(conRutaEnteraYAviso.Count));
        }

        [Theory]
        [InlineData(6)]
        [InlineData(12)]
        [InlineData(17)]
        public async Task Bajada_StderrDeMasDe16KiBConElSecretoEnElCorte_ElErrorNoDejaVerSuPrincipio(int bytesDelSecreto)
        {
            // Arrange: relleno en líneas de 100 bytes y después 'Error del perfil: ' + el secreto, que queda partido en el byte
            // 16384 tras 'bytesDelSecreto' bytes.
            const string Delante = "Error del perfil: ";
            int relleno = (16 * 1024) - Delante.Length - bytesDelSecreto;
            StringBuilder texto = new(relleno);
            while (texto.Length + 100 <= relleno)
                _ = texto.Append('X', 99).Append('\n');
            _ = texto.Append('X', relleno - texto.Length - 1).Append('\n');
            string archivoRelleno = Path.Combine(_directorio, "relleno.txt");
            await File.WriteAllTextAsync(archivoRelleno, texto.ToString());
            await File.WriteAllTextAsync(Perfil, $"cat '{archivoRelleno}' >&2\nprintf '%s%s\\n' '{Delante}' '{Secreto}' >&2\n");
            (HerramientasSsh h, string destino) = await PrepararAsync();

            // Act
            Exception? error = await Record.ExceptionAsync(() => PorElFiltro(() => h.BajarArchivoAsync(destino, Path.Combine(_directorio, "no_existe.bin"), "no_existe.bin", esperarSegundos: 60)));

            // Assert
            string mensaje = error.Should().BeOfType<NativeSshException>().Which.Message;
            salida.WriteLine($"{mensaje.Length} caracteres; el final: «{mensaje[Math.Max(0, mensaje.Length - 300)..]}»");
            _ = Trozo(mensaje).Should().BeNull("ningún trozo del secreto");
            _ = mensaje.Should().Contain("Error del perfil: […]", "lo que se tiró de stderr no lo avisa nada más");
        }
    }
}

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // Lo que mueve por la red la lectura de un tramo por sftp (cada trozo de ssh_download_file): solo el tramo y lo que cuesta
    // el protocolo. Antes cada trozo se leía con SftpFileStream y Seek, que rehace su lector sin saber dónde para quien lee:
    // pedía hasta 100 lecturas de 32 KiB más allá del tramo, que se leían enteras y se tiraban, y el cierre esperaba detrás
    // de ellas (bajar 128 MiB movía 175,7 MiB). Se mide con los bytes recibidos por el socket de la conexión (bytes_received
    // de ss), con un sshd propio en esta máquina: su conexión es el único socket hacia su puerto.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd se libera en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed partial class LecturaTramoSftpTests : IAsyncLifetime
    {
        private const int Mib = 1024 * 1024;

        // Lo que cuesta el protocolo: cada respuesta de 32 KiB lleva menos de 100 bytes de cabeceras de sftp y de ssh,
        // relleno y MAC (un 0,3 %), y abrir y cerrar el archivo, unos pocos cientos. Lo de antes eran unos 3 MiB de más.
        private const long MargenProtocolo = 64 * 1024;

        private readonly SshdPropio _sshd = new($"Subsystem sftp {SshdLocalSftp.RutaSftpServer()}");
        private readonly string _directorio = Path.Combine(Path.GetTempPath(), $"ns_tramo_{Guid.NewGuid():N}");

        public Task InitializeAsync()
        {
            _ = Directory.CreateDirectory(_directorio);
            return Task.CompletedTask;
        }

        public Task DisposeAsync()
        {
            try
            {
                foreach (string archivo in Directory.EnumerateFiles(_directorio))
                    File.Delete(archivo);
                Directory.Delete(_directorio);
            }
            finally
            {
                _sshd.Dispose();
            }

            return Task.CompletedTask;
        }

        [Theory]
        [InlineData(4L * Mib, 4L * Mib)]
        [InlineData((5L * Mib) + 12345, (3L * Mib) + 777)]
        public async Task Leer_UnTramoDeUnArchivoMayor_SoloMueveElTramo(long desde, long longitud)
        {
            // Arrange
            byte[] datos = new byte[16 * Mib];
            Random.Shared.NextBytes(datos);
            string ruta = Path.Combine(_directorio, "archivo.bin");
            await File.WriteAllBytesAsync(ruta, datos);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            using FabricaConexionSsh fabrica = _sshd.Sshd.Fabrica(opciones);
            using IConexionSsh conexion = await fabrica.ConectarAsync(_sshd.Sshd.Destino, CancellationToken.None).WaitAsync(EsperasPrueba.LimiteShell);
            using ICanalSftp canal = conexion.AbrirSftp();
            using MemoryStream destino = new();
            long antes = BytesRecibidos(_sshd.Sshd.Puerto);

            // Act
            long leidos = canal.Leer(ruta, desde, longitud, destino, _ => { });
            long recibidos = BytesRecibidos(_sshd.Sshd.Puerto) - antes;

            // Assert
            _ = leidos.Should().Be(longitud);
            _ = destino.ToArray().AsSpan().SequenceEqual(datos.AsSpan((int)desde, (int)longitud)).Should().BeTrue("llega el tramo pedido");
            _ = recibidos.Should().BeLessThanOrEqualTo(longitud + (longitud / 100) + MargenProtocolo, $"la lectura de {longitud} bytes no lee por delante más allá del tramo (recibió {recibidos})");
        }

        // bytes_received (ss -i) del único socket establecido de esta máquina hacia el puerto del sshd propio: el de la
        // conexión de la prueba.
        private static long BytesRecibidos(int puerto)
        {
            string orden = $"ss -Htin state established '( dport = :{puerto.ToString(CultureInfo.InvariantCulture)} )'";
            string salida = BashLocal.Ejecutar(orden);
            MatchCollection encontrados = ExpresionBytesRecibidos().Matches(salida);
            return encontrados.Count == 1
                ? long.Parse(encontrados[0].Groups["n"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture)
                : throw new InvalidOperationException($"Se esperaba un socket establecido hacia el puerto {puerto} con sus bytes recibidos, y hay {encontrados.Count}: sin él no se puede medir lo que movió la lectura. {orden}:\n{salida}");
        }

        [GeneratedRegex(@"bytes_received:(?<n>[0-9]+)")]
        private static partial Regex ExpresionBytesRecibidos();
    }
}

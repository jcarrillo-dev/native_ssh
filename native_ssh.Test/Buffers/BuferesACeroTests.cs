using System.Reflection;
using System.Text;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Transferencia;
using NativeSsh.Ssh;

namespace NativeSsh.Test.Buffers
{
    // Los búferes que tuvieron el contenido de un archivo o la salida de un canal vuelven a cero a su pool (PoolFijado: arrays
    // fijados, que el recolector no mueve): el siguiente que alquila uno no ve los bytes. Lo que cada método devuelve al pool se
    // mira en el momento de devolverlo (DevolucionesPoolFijado).
    public sealed class BuferesACeroTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_buferes_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        private SafeFileHandle Archivo(byte[] contenido)
        {
            string ruta = Path.Combine(_directorio, $"{Guid.NewGuid():N}.bin");
            File.WriteAllBytes(ruta, contenido);
            return File.OpenHandle(ruta, FileMode.Open, FileAccess.Read);
        }

        [Fact]
        public void TrozosCalcular_DevuelveElBloqueACero()
        {
            // Arrange
            byte[] marca = Encoding.ASCII.GetBytes($"CONTENIDO_CALCULAR_{Guid.NewGuid():N}");
            using SafeFileHandle archivo = Archivo(marca);

            // Act: el bloque sale del pool de arrays fijados (PoolFijado) y vuelve a él.
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() => _ = TrozosTransferencia.Calcular(archivo, marca.Length, 4 * 1024 * 1024, _ => { }, CancellationToken.None));

            // Assert
            _ = devueltos.Should().ContainSingle().Which.Should().Be((TrozosTransferencia.Bloque, true));
        }

        [Fact]
        public void TrozosSha256Tramo_DevuelveElBloqueACero()
        {
            // Arrange
            byte[] marca = Encoding.ASCII.GetBytes($"CONTENIDO_TRAMO_{Guid.NewGuid():N}");
            using SafeFileHandle archivo = Archivo(marca);

            // Act
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() => _ = TrozosTransferencia.Sha256Tramo(archivo, 0, marca.Length, CancellationToken.None));

            // Assert
            _ = devueltos.Should().ContainSingle().Which.Should().Be((TrozosTransferencia.Bloque, true));
        }

        // Recibir (la bajada por exec: stdout del canal a un archivo) usa un bloque de lectura y lo retenido del final; los
        // dos, a cero. Son privados de CanalExecSshNet (solo los llama su copia de flujos): se llaman por reflexión.
        [Fact]
        public void CanalExecRecibir_DevuelveElBloqueYLoRetenidoACero()
        {
            // Arrange
            const string Nonce = "0123456789abcdef0123456789abcdef";
            string marca = $"CONTENIDO_RECIBIR_{Guid.NewGuid():N}";
            MethodInfo recibir = typeof(CanalExecSshNet).GetMethod("Recibir", BindingFlags.NonPublic | BindingFlags.Static)!;
            Type tipoControl = typeof(CanalExecSshNet).GetNestedType("ControlLectura", BindingFlags.NonPublic)!;
            object control = Activator.CreateInstance(tipoControl, int.MaxValue)!;
            using MemoryStream origen = new(Encoding.ASCII.GetBytes($"__NS_EXEC_{Nonce}\n{marca}\n__NS_EXEC_FIN_{Nonce}:000:{marca.Length + 1}\n"));
            using MemoryStream destino = new();

            // Act: los dos salen del pool de arrays fijados (PoolFijado) y vuelven a él.
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() => _ = recibir.Invoke(null, [origen, destino, null, control]));

            // Assert
            _ = Encoding.ASCII.GetString(destino.ToArray()).Should().Be($"{marca}\n", "la copia funciona");
            _ = devueltos.Should().Contain(d => d.Longitud == 16 * 1024, "el bloque de lectura vuelve al pool");
            _ = devueltos.Should().Contain(d => d.Longitud == 1024, "lo retenido del final vuelve al pool");
            _ = devueltos.Should().OnlyContain(d => d.IsACero);
        }

        [Fact]
        public void CanalExecLeerAcotado_DevuelveElBloqueACero()
        {
            // Arrange
            string marca = $"ERRORES_ACOTADO_{Guid.NewGuid():N}";
            MethodInfo leerAcotado = typeof(CanalExecSshNet).GetMethod("LeerAcotado", BindingFlags.NonPublic | BindingFlags.Static)!;
            using MemoryStream origen = new(Encoding.ASCII.GetBytes(marca));

            object? resultado = null;

            // Act
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() => resultado = leerAcotado.Invoke(null, [origen, 1024]));
            using FlujoBorrable leido = (FlujoBorrable)resultado!;

            // Assert
            _ = Encoding.ASCII.GetString(leido.Escrito.Span).Should().Be(marca);
            _ = devueltos.Should().Contain(d => d.Longitud == 16 * 1024, "el bloque de lectura vuelve al pool");
            _ = devueltos.Should().OnlyContain(d => d.IsACero);
        }

        // La copia de la entrada del canal exec (la subida por exec), por un bloque del pool que vuelve a cero, en un método
        // propio para probarla sin un canal real. El tramo leído por sftp ya no se copia: SftpClient.ReadFile (externo/SSH.NET)
        // lo escribe en el destino desde los búferes de sus respuestas, que vuelven a cero al pool, y eso lo prueba su suite
        // (SftpClientTest_ReadFile); con un sshd real, ContenidoEnMemoriaTests.Bajada_ElArchivoNoQueda.
        [Fact]
        public void CanalExecCopiarEntrada_DevuelveElBloqueACero()
        {
            // Arrange
            byte[] marca = Encoding.ASCII.GetBytes($"ENTRADA_EXEC_{Guid.NewGuid():N}");
            using MemoryStream entrada = new(marca);
            using MemoryStream remota = new();

            // Act
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() => CanalExecSshNet.CopiarEntrada(entrada, remota, _ => { }));

            // Assert
            _ = remota.ToArray().Should().Equal(marca);
            _ = devueltos.Should().ContainSingle(d => d.Longitud == 16 * 1024, "el bloque vuelve al pool").Which.IsACero.Should().BeTrue();
        }
    }
}

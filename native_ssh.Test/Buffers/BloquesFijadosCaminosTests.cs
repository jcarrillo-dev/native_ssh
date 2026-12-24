using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Transferencia;
using NativeSsh.Seguridad;
using NativeSsh.Sistema;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Buffers
{
    // Los caminos que alquilan un bloque fijado (PoolFijado) y que no recorre el camino bueno de las demás pruebas: la lectura
    // de un fichero secreto que falla a mitad o que queda vacío, el token de fichero que se rechaza, el secreto que ya era un
    // string, el resumen del token y la copia de la base de una bajada con overwrite. Cada uno devuelve su bloque al pool, a
    // cero, también cuando el camino termina en error; se mira en el momento de devolverlo (DevolucionesPoolFijado).
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class BloquesFijadosCaminosTests : IDisposable
    {
        private static readonly DescripcionSecreto Descripcion = new("de la prueba", "el secreto", "un secreto", "NATIVE_SSH_PRUEBA_FICHERO", "la variable");
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_bloques_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        private string EscribirSecreto(string contenido)
        {
            string ruta = Path.Combine(_directorio, $"{Guid.NewGuid():N}.secreto");
            File.WriteAllText(ruta, contenido);
            File.SetUnixFileMode(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return ruta;
        }

        [Fact]
        public void FicheroSecreto_LecturaQueFallaAMitad_DevuelveLoLeidoACero()
        {
            // Arrange: la lectura deja parte del secreto en el bloque y falla en la llamada siguiente, como un EIO del disco.
            string ruta = EscribirSecreto("secreto-de-la-lectura-que-falla");
            byte[] parte = Encoding.ASCII.GetBytes("secreto-de");
            int llamadas = 0;
            FicheroSecreto.LecturaPrueba.Value = (_, destino, _) =>
            {
                if (++llamadas > 1)
                    throw new IOException("sonda: fallo de lectura a mitad");
                parte.AsSpan().CopyTo(destino);
                return parte.Length;
            };
            bool isLeido = true;
            string? error = null;

            // Act
            List<(int Longitud, bool IsACero)> devueltos;
            try
            {
                devueltos = DevolucionesPoolFijado.Capturar(() => isLeido = FicheroSecreto.TryLeer(ruta, InteropLinux.UsuarioEfectivo(), Descripcion, out _, out error));
            }
            finally
            {
                FicheroSecreto.LecturaPrueba.Value = null;
            }

            // Assert
            _ = isLeido.Should().BeFalse();
            _ = error.Should().Contain("No se pudo leer").And.Contain("sonda: fallo de lectura a mitad");
            _ = llamadas.Should().Be(2, "la segunda lectura es la que falla, con la primera ya en el bloque");
            _ = devueltos.Should().ContainSingle("el bloque de la lectura vuelve al pool aunque la lectura falle").Which.IsACero.Should().BeTrue();
        }

        [Fact]
        public void FicheroSecreto_SoloConSaltosDeLinea_DevuelveLosDosBloquesACero()
        {
            // Arrange: lo leído y el UTF-8 recortado (vacío) se alquilan los dos; el secreto vacío se rechaza.
            string ruta = EscribirSecreto("\r\n\n");
            bool isLeido = true;
            string? error = null;

            // Act
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() => isLeido = FicheroSecreto.TryLeer(ruta, InteropLinux.UsuarioEfectivo(), Descripcion, out _, out error));

            // Assert
            _ = isLeido.Should().BeFalse();
            _ = error.Should().Contain("está vacío");
            _ = devueltos.Should().HaveCount(2).And.OnlyContain(d => d.IsACero);
        }

        [Fact]
        public void SecretoLeido_DesdeUnTexto_DevuelveSuUtf8ACero()
        {
            // Act
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() =>
            {
                using SecretoLeido secreto = SecretoLeido.Desde("secreto-que-ya-era-un-string");
                _ = secreto.Bytes.Length.Should().Be(28);
            });

            // Assert
            _ = devueltos.Should().ContainSingle().Which.IsACero.Should().BeTrue();
        }

        // El token de fichero que se rechaza (varias líneas, espacios en un extremo, demasiado corto): lo leído y su UTF-8
        // vuelven los dos al pool, a cero, aunque no se llegue a resumir.
        [Theory]
        [InlineData("token-de-prueba-largo-uno\ntoken-dos-en-otra-linea")]
        [InlineData(" token-de-prueba-con-espacio-delante")]
        [InlineData("corto")]
        public void TokenDeFicheroRechazado_DevuelveLoLeidoYSuUtf8ACero(string contenido)
        {
            // Arrange
            string ruta = EscribirSecreto(contenido);
            bool isCargado = true;
            string? error = null;

            // Act
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() => isCargado = TokenHttp.TryCargar(v => v == TokenHttp.VariableFichero ? ruta : null, InteropLinux.UsuarioEfectivo(), out _, out error));

            // Assert
            _ = isCargado.Should().BeFalse(error);
            _ = devueltos.Should().HaveCount(2).And.OnlyContain(d => d.IsACero);
        }

        // El token de la variable de entorno y una cabecera presentada: cada resumen pasa por un bloque que vuelve a cero.
        [Fact]
        public void TokenDeLaVariableYCabeceraPresentada_CadaResumenDevuelveSuBloqueACero()
        {
            // Arrange
            const string Token = "token-de-la-variable-de-entorno";
            TokenHttp? token = null;

            // Act
            List<(int Longitud, bool IsACero)> alCargar = DevolucionesPoolFijado.Capturar(() => _ = TokenHttp.TryCargar(v => v == TokenHttp.VariableToken ? Token : null, InteropLinux.UsuarioEfectivo(), out token, out _));
            List<(int Longitud, bool IsACero)> alComprobar = DevolucionesPoolFijado.Capturar(() => _ = token!.IsValido($"Bearer {Token}-otro").Should().BeFalse());

            // Assert
            _ = alCargar.Should().ContainSingle().Which.IsACero.Should().BeTrue();
            _ = alComprobar.Should().ContainSingle().Which.IsACero.Should().BeTrue();
        }

        // La base de una bajada con overwrite (el archivo local que se va a sustituir) se copia al temporal por un bloque fijado
        // que lleva el contenido del archivo y vuelve a cero a su pool. CopiarBase es privado de HerramientasSsh: se llama por
        // reflexión, y si deja de existir la prueba lo dice.
        [Fact]
        public void CopiarBaseDeUnaBajada_DevuelveElBloqueACero()
        {
            // Arrange
            string origen = Path.Combine(_directorio, "base.bin");
            byte[] contenido = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat($"CONTENIDO_DE_LA_BASE_{Guid.NewGuid():N}", 4000)));
            File.WriteAllBytes(origen, contenido);
            string temporal = Path.Combine(_directorio, "temporal.bin");
            MethodInfo copiar = typeof(HerramientasSsh).GetMethod("CopiarBase", BindingFlags.NonPublic | BindingFlags.Static) ?? throw new InvalidOperationException("HerramientasSsh ya no tiene CopiarBase: esta prueba hay que llevarla a donde se copie ahora la base de una bajada.");

            // Act: la base ya abierta, como la deja BandejaLocal.AbrirBaseBajada.
            List<(int Longitud, bool IsACero)> devueltos;
            using (SafeFileHandle abierta = File.OpenHandle(origen, FileMode.Open, FileAccess.Read))
            using (SafeFileHandle destino = File.OpenHandle(temporal, FileMode.CreateNew, FileAccess.ReadWrite))
                devueltos = DevolucionesPoolFijado.Capturar(() => _ = copiar.Invoke(null, [abierta, destino, (long)contenido.Length, CancellationToken.None]));

            // Assert
            _ = File.ReadAllBytes(temporal).Should().Equal(contenido);
            _ = devueltos.Should().ContainSingle().Which.Should().Be((TrozosTransferencia.Bloque, true));
        }
    }
}

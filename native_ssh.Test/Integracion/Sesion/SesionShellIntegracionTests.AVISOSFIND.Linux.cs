using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Ssh;

namespace NativeSsh.Test.Integracion.Sesion
{
    public partial class SesionShellIntegracionTests
    {
        // ssh_find y ssh_list_dir con un directorio por debajo de la ruta que find no puede recorrer (modo 0000, del propio usuario
        // del sshd aislado, en un temporal de la prueba): find escribe su error, sigue con el resto y sale con 1. La respuesta da
        // lo que encontró y avisa de que pueden faltar resultados, nombrando el directorio cerrado (lo dice el error de find);
        // también cuando lo único que había estaba dentro (un «no se encontraron» sin el aviso engañaría). Sin directorios
        // cerrados, ningún aviso.
        [SupportedOSPlatform("linux")]
        [Theory]
        [InlineData("find", "cerrado")]
        [InlineData("find", "solo_en_el_cerrado")]
        [InlineData("find", "sin_cerrado")]
        [InlineData("list_dir", "cerrado")]
        [InlineData("list_dir", "sin_cerrado")]
        public async Task FindYListDir_DirectorioQueFindNoPuedeRecorrer_AvisaDeQuePuedenFaltarYLoNombra(string herramienta, string caso)
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"ns_find_cerrado_{Guid.NewGuid():N}");
            string cerrado = Path.Combine(dirTemporal, "cerrado_ns");
            try
            {
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "abierto"));
                _ = Directory.CreateDirectory(cerrado);
                if (caso != "solo_en_el_cerrado")
                    await File.WriteAllTextAsync(Path.Combine(dirTemporal, "abierto", "objetivo.txt"), "x");
                await File.WriteAllTextAsync(Path.Combine(cerrado, "objetivo.txt"), "x");
                if (caso != "sin_cerrado")
                    File.SetUnixFileMode(cerrado, UnixFileMode.None);

                // Act
                string respuesta = herramienta == "find"
                    ? await herramientas.BuscarPorNombreAsync(sshd.Destino.Clave, "objetivo.txt", dirTemporal)
                    : await herramientas.ListarDirectoriosAsync(sshd.Destino.Clave, dirTemporal, incluirArchivos: true);

                // Assert
                string encontrado = herramienta == "find" ? "abierto/objetivo.txt" : "abierto/\nabierto/objetivo.txt";
                _ = caso == "solo_en_el_cerrado"
                    ? respuesta.Should().StartWith($"No se encontraron elementos que coincidan con 'objetivo.txt' en '{dirTemporal}'.")
                    : respuesta.Should().Contain(encontrado);
                if (caso == "sin_cerrado")
                    _ = respuesta.Should().NotContain("[Aviso", "sin nada que find no pueda recorrer no hay aviso");
                else
                {
                    int aviso = respuesta.IndexOf("[Aviso: find", StringComparison.Ordinal);
                    _ = aviso.Should().BeGreaterThan(0, $"find salió con 1: la respuesta avisa de que pueden faltar resultados («{respuesta}»)");
                    _ = respuesta[aviso..].Should().Contain("pueden faltar resultados").And.Contain("cerrado_ns", "el aviso nombra lo que no se pudo recorrer, con el error de find");
                }
            }
            finally
            {
                if (Directory.Exists(cerrado))
                    File.SetUnixFileMode(cerrado, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }

        // El directorio que find no puede recorrer está a más de 1000 bytes de la raíz de la búsqueda: su error es una sola línea más
        // larga que lo que guarda el script, así que no se cita, y la respuesta lo dice en lugar de avisar sin ninguna causa.
        [SupportedOSPlatform("linux")]
        [Theory]
        [InlineData("find")]
        [InlineData("list_dir")]
        public async Task FindYListDir_ErrorDeFindDeUnaSolaLineaDeMasDe1000Bytes_DicenQueNoLoCitan(string herramienta)
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            await using GestorSesiones gestor = new(
                sshd.Fabrica(opciones),
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            string dirTemporal = Path.Combine(Path.GetTempPath(), $"ns_find_largo_{Guid.NewGuid():N}");
            string nombre = new('d', 240);
            string cerrado = Path.Combine(dirTemporal, nombre, nombre, nombre, nombre, nombre);
            try
            {
                _ = Directory.CreateDirectory(cerrado);
                File.SetUnixFileMode(cerrado, UnixFileMode.None);

                // Act
                string respuesta = herramienta == "find"
                    ? await herramientas.BuscarPorNombreAsync(sshd.Destino.Clave, "objetivo.txt", dirTemporal)
                    : await herramientas.ListarDirectoriosAsync(sshd.Destino.Clave, dirTemporal, profundidadMax: 10);

                // Assert
                _ = respuesta.Should().EndWith($"\n\n{HerramientasSsh.InicioAvisoFind}. Su error no se cita: acaba en una línea de más de 1000 bytes.]");
            }
            finally
            {
                if (Directory.Exists(cerrado))
                    File.SetUnixFileMode(cerrado, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }
    }
}

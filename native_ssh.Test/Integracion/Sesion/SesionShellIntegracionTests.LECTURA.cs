using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Ssh;

namespace NativeSsh.Test.Integracion.Sesion
{
    public partial class SesionShellIntegracionTests
    {
        [Fact]
        public async Task LeerArchivo_RangoLineasYArchivoInexistente()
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

            string archivoTemporal = Path.GetTempFileName();
            try
            {
                string[] lineas = ["Línea 1", "Línea 2", "Línea 3", "Línea 4", "Línea 5"];
                await File.WriteAllLinesAsync(archivoTemporal, lineas);

                // Act 1: Leer líneas 2 a 4
                string contenido = await herramientas.LeerArchivoAsync(sshd.Destino.Clave, archivoTemporal, lineaInicio: 2, lineaFin: 4);

                // Assert 1: Devuelve la cabecera de metadatos y exactamente las líneas 2 a 4 con saltos de línea reales
                _ = contenido.Should().Be("[Líneas 2-4 de 5]\nLínea 2\nLínea 3\nLínea 4\n");

                // Act 2: Pedir un archivo que no existe
                string rutaInexistente = Path.Combine(Path.GetTempPath(), $"no_existe_{Guid.NewGuid():N}.txt");
                NativeSshException error = (await FluentActions.Awaiting(() => herramientas.LeerArchivoAsync(sshd.Destino.Clave, rutaInexistente)).Should().ThrowAsync<NativeSshException>()).Which;

                // Assert 2: Lanza la excepción con el mensaje de error del archivo inexistente
                _ = error.Message.Should().Contain($"Error: el archivo no existe: {rutaInexistente}");

                // Act 3: Pedir un directorio
                NativeSshException errorDir = (await FluentActions.Awaiting(() => herramientas.LeerArchivoAsync(sshd.Destino.Clave, "/tmp")).Should().ThrowAsync<NativeSshException>()).Which;

                // Assert 3: Lanza la excepción indicando que es un directorio
                _ = errorDir.Message.Should().Contain("Error: la ruta es un directorio: /tmp");
            }
            finally
            {
                if (File.Exists(archivoTemporal))
                    File.Delete(archivoTemporal);
            }
        }

        [Fact]
        public async Task LeerArchivo_SinEspecificarLineaFin_DevuelveFinEfectivo()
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

            string archivoTemporal = Path.GetTempFileName();
            try
            {
                string[] lineas = ["Línea 1", "Línea 2", "Línea 3", "Línea 4", "Línea 5"];
                await File.WriteAllLinesAsync(archivoTemporal, lineas);

                // Act: lectura de archivo completo sin especificar lineaFin
                string contenido = await herramientas.LeerArchivoAsync(sshd.Destino.Clave, archivoTemporal);

                // Assert: devuelve [Líneas 1-5 de 5] y no [Líneas 1-800 de 5]
                _ = contenido.Should().StartWith("[Líneas 1-5 de 5]\n");
                _ = contenido.Should().NotContain("[Líneas 1-800 de 5]");
                _ = contenido.Should().Be("[Líneas 1-5 de 5]\nLínea 1\nLínea 2\nLínea 3\nLínea 4\nLínea 5\n");
            }
            finally
            {
                if (File.Exists(archivoTemporal))
                    File.Delete(archivoTemporal);
            }
        }

        [Fact]
        public async Task LeerArchivo_RutaConCaracteresEspeciales_EsSeguraYPrevieneInyeccion()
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

            // Archivo cuyo nombre empieza por guion y contiene comillas, espacios y signos $
            string nombreEspecial = "--archivo 'con comillas' y $HOME.txt";
            string rutaCompleta = Path.Combine(Path.GetTempPath(), nombreEspecial);
            try
            {
                await File.WriteAllLinesAsync(rutaCompleta, ["Contenido 1", "Contenido 2"]);

                // Act 1: Leer archivo existente con nombre especial y guiones iniciales
                string contenido = await herramientas.LeerArchivoAsync(sshd.Destino.Clave, rutaCompleta);

                // Assert 1: sed procesa el archivo gracias al flag '--' y devuelve el contenido
                _ = contenido.Should().Be("[Líneas 1-2 de 2]\nContenido 1\nContenido 2\n");

                // Act 2: Ruta inexistente con caracteres de inyección y comillas
                string rutaMaliciosa = "/tmp/-n $(echo inyeccion) ' \"";
                NativeSshException error = (await FluentActions.Awaiting(() => herramientas.LeerArchivoAsync(sshd.Destino.Clave, rutaMaliciosa)).Should().ThrowAsync<NativeSshException>()).Which;

                // Assert 2: printf imprime exactamente la ruta literal sin evaluar el subshell $(echo inyeccion)
                _ = error.Message.Should().Contain($"Error: el archivo no existe: {rutaMaliciosa}");
                _ = error.Message.Should().Contain("$(echo inyeccion)");

                // Act 3: Ruta con flag tipo -n
                NativeSshException errorFlag = (await FluentActions.Awaiting(() => herramientas.LeerArchivoAsync(sshd.Destino.Clave, "-n")).Should().ThrowAsync<NativeSshException>()).Which;
                _ = errorFlag.Message.Should().Contain("Error: el archivo no existe: -n");
            }
            finally
            {
                if (File.Exists(rutaCompleta))
                    File.Delete(rutaCompleta);
            }
        }

        [Fact]
        public async Task ConsultarMetadatos_ArchivoExistenteEInexistente()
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

            string archivoTemporal = Path.Combine(Path.GetTempPath(), $"ns_stat_test_{Guid.NewGuid():N}.txt");
            string rutaInexistente = Path.Combine(Path.GetTempPath(), $"ns_no_existe_{Guid.NewGuid():N}.txt");
            try
            {
                await File.WriteAllTextAsync(archivoTemporal, "123456789012345"); // 15 bytes

                // Act 1: Archivo existente
                ResultadoMetadatos resExistente = await herramientas.ConsultarMetadatosAsync(sshd.Destino.Clave, archivoTemporal);
                // Assert
                _ = resExistente.Existe.Should().BeTrue();
                _ = resExistente.TamanoBytes.Should().Be(15);
                _ = resExistente.TamanoHumano.Should().Be("15 B");

                // Act 2: Archivo inexistente
                ResultadoMetadatos resInexistente = await herramientas.ConsultarMetadatosAsync(sshd.Destino.Clave, rutaInexistente);
                // Assert
                _ = resInexistente.Existe.Should().BeFalse();
                _ = resInexistente.Mensaje.Should().Contain("no existe");
            }
            finally
            {
                if (File.Exists(archivoTemporal))
                    File.Delete(archivoTemporal);
            }
        }
    }
}

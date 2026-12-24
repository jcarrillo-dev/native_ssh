using FluentAssertions;
using System.Linq;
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
        public async Task EscribirArchivo_CicloCompleto_EscrituraDuplicadoSobrescrituraYAnexado()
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

            string archivoTemporal = Path.Combine(Path.GetTempPath(), $"test_write_{Guid.NewGuid():N}.txt");
            try
            {
                // Act 1: Escritura de archivo nuevo
                ResultadoEscritura res1 = await herramientas.EscribirArchivoAsync(sshd.Destino.Clave, archivoTemporal, "Primera línea\n");

                // Assert 1: Mensaje de confirmación y contenido verificado con LeerArchivoAsync
                _ = res1.Mensaje.Should().Contain("Archivo escrito correctamente");
                string leido1 = await herramientas.LeerArchivoAsync(sshd.Destino.Clave, archivoTemporal);
                _ = leido1.Should().Contain("Primera línea\n");

                // Act 2: Intento de reescribir sin overwrite ni append debe fallar
                NativeSshException errorDuplicado = (await FluentActions.Awaiting(() =>
                    herramientas.EscribirArchivoAsync(sshd.Destino.Clave, archivoTemporal, "Intento sin overwrite", overwrite: false, append: false))
                    .Should().ThrowAsync<NativeSshException>()).Which;

                // Assert 2: Mensaje de error indica que el archivo ya existe y sugiere overwrite/append
                _ = errorDuplicado.Message.Should().Contain("el archivo ya existe");
                _ = errorDuplicado.Message.Should().Contain("overwrite=true");

                // Act 3: Sobrescritura con overwrite = true
                ResultadoEscritura res3 = await herramientas.EscribirArchivoAsync(sshd.Destino.Clave, archivoTemporal, "Contenido sobrescrito\n", overwrite: true);

                // Assert 3: Archivo contiene únicamente el contenido sobrescrito
                _ = res3.Mensaje.Should().Contain("Archivo escrito correctamente");
                string leido3 = await herramientas.LeerArchivoAsync(sshd.Destino.Clave, archivoTemporal);
                _ = leido3.Should().Contain("Contenido sobrescrito\n");
                _ = leido3.Should().NotContain("Primera línea");

                // Act 4: Anexado con append = true
                ResultadoEscritura res4 = await herramientas.EscribirArchivoAsync(sshd.Destino.Clave, archivoTemporal, "Segunda línea anexada\n", append: true);

                // Assert 4: Archivo contiene el contenido concatenado
                _ = res4.Mensaje.Should().Contain("Contenido anexado correctamente");
                string leido4 = await herramientas.LeerArchivoAsync(sshd.Destino.Clave, archivoTemporal);
                _ = leido4.Should().Contain("Contenido sobrescrito\nSegunda línea anexada\n");
            }
            finally
            {
                if (File.Exists(archivoTemporal))
                    File.Delete(archivoTemporal);
            }
        }

        [Fact]
        public async Task EscribirArchivo_RutaConCaracteresEspecialesYEspacios_EsSegura()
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

            string nombreEspecial = $"--write 'comillas' $HOME {Guid.NewGuid():N}.txt";
            string rutaCompleta = Path.Combine(Path.GetTempPath(), nombreEspecial);
            try
            {
                // Act: Escribir archivo con caracteres especiales
                ResultadoEscritura res = await herramientas.EscribirArchivoAsync(sshd.Destino.Clave, rutaCompleta, "Contenido seguro");

                // Assert: Escrito correctamente y leíble sin evaluar subshells
                _ = res.Mensaje.Should().Contain("Archivo escrito correctamente");
                string leido = await herramientas.LeerArchivoAsync(sshd.Destino.Clave, rutaCompleta);
                _ = leido.Should().Contain("Contenido seguro");
            }
            finally
            {
                if (File.Exists(rutaCompleta))
                    File.Delete(rutaCompleta);
            }
        }

        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task EscribirArchivo_OverwriteYAppendSimultaneos_LanzaExcepcion()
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

            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() =>
                herramientas.EscribirArchivoAsync(sshd.Destino.Clave, "archivo.txt", "contenido", overwrite: true, append: true))
                .Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().Contain("No se puede especificar 'overwrite=true' y 'append=true' simultáneamente.");
        }

        [Fact]
        public async Task EscribirArchivo_RutaEsDirectorioExistente_LanzaExcepcion()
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

            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() =>
                herramientas.EscribirArchivoAsync(sshd.Destino.Clave, "/tmp", "contenido"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().Be("Error: la ruta es un directorio: /tmp");
        }

        [Fact]
        public async Task EscribirArchivo_AppendEnArchivoInexistente_CreaYEscribeCorrectamente()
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

            string archivoTemporal = Path.Combine(Path.GetTempPath(), $"test_append_nuevo_{Guid.NewGuid():N}.txt");
            try
            {
                // Act: append = true sobre un archivo que no existía previamente
                ResultadoEscritura res = await herramientas.EscribirArchivoAsync(sshd.Destino.Clave, archivoTemporal, "Contenido inicial append\n", append: true);

                // Assert: Se crea y escribe correctamente
                _ = res.Mensaje.Should().Contain("Contenido anexado correctamente");
                string leido = await herramientas.LeerArchivoAsync(sshd.Destino.Clave, archivoTemporal);
                _ = leido.Should().Contain("Contenido inicial append\n");
            }
            finally
            {
                if (File.Exists(archivoTemporal))
                    File.Delete(archivoTemporal);
            }
        }

        [Fact]
        public async Task ReemplazarContenidoArchivo_CicloCompleto_ModificacionQuirurgicaYSwapAtomico()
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

            string archivoTemporal = Path.Combine(Path.GetTempPath(), $"ns_test_replace_{Guid.NewGuid():N}.txt");
            try
            {
                // Act 1: Escribir archivo de 10 líneas
                string contenidoInicial = string.Concat(Enumerable.Range(1, 10).Select(i => $"linea {i}\n"));
                _ = await herramientas.EscribirArchivoAsync(sshd.Destino.Clave, archivoTemporal, contenidoInicial);

                // Act 2: Reemplazo quirúrgico en líneas 4 a 6
                string target = "linea 4\nlinea 5\nlinea 6";
                string replacement = "linea 4 mod\nlinea 5 mod\nlinea 6 mod";
                ResultadoEscritura resMod = await herramientas.ReemplazarContenidoArchivoAsync(
                    sshd.Destino.Clave,
                    archivoTemporal,
                    target,
                    replacement,
                    lineaInicio: 4,
                    lineaFin: 6);

                // Assert 2: Mensaje de confirmación
                _ = resMod.Mensaje.Should().Contain("Archivo modificado quirúrgicamente con éxito");
                _ = resMod.Mensaje.Should().Contain("1 reemplazo(s) realizado(s)");

                // Assert 3: Leer y comprobar que líneas 1-3 y 7-10 no sufrieron alteración
                string leido = await herramientas.LeerArchivoAsync(sshd.Destino.Clave, archivoTemporal);
                _ = leido.Should().Contain("linea 1\nlinea 2\nlinea 3\n");
                _ = leido.Should().Contain("linea 4 mod\nlinea 5 mod\nlinea 6 mod\n");
                _ = leido.Should().Contain("linea 7\nlinea 8\nlinea 9\nlinea 10\n");

                // Act 4 & Assert 4: Probar targetContent inexistente
                NativeSshException errorNoExiste = (await FluentActions.Awaiting(() =>
                    herramientas.ReemplazarContenidoArchivoAsync(
                        sshd.Destino.Clave,
                        archivoTemporal,
                        "texto inexistente",
                        "nuevo",
                        lineaInicio: 1,
                        lineaFin: 5))
                    .Should().ThrowAsync<NativeSshException>()).Which;

                _ = errorNoExiste.Message.Should().Contain("No se encontró 'targetContent'");

                // Act 5 & Assert 5: Probar allowMultiple = true
                _ = await herramientas.EscribirArchivoAsync(sshd.Destino.Clave, archivoTemporal, "item_dup\nitem_dup\n", append: true);
                ResultadoEscritura resDup = await herramientas.ReemplazarContenidoArchivoAsync(
                    sshd.Destino.Clave,
                    archivoTemporal,
                    "item_dup",
                    "item_ok",
                    lineaInicio: 10,
                    lineaFin: 13,
                    allowMultiple: true);

                _ = resDup.Mensaje.Should().Contain("2 reemplazo(s) realizado(s)");
                string leidoDup = await herramientas.LeerArchivoAsync(sshd.Destino.Clave, archivoTemporal);
                _ = leidoDup.Should().NotContain("item_dup");
                _ = leidoDup.Should().Contain("item_ok\nitem_ok\n");
            }
            finally
            {
                if (File.Exists(archivoTemporal))
                    File.Delete(archivoTemporal);
            }
        }
    }
}

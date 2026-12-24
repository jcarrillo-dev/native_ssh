using System.Linq;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Las escrituras, los reemplazos y las colocaciones con ruta relativa y un directorio de trabajo fijado se resuelven a
    // absoluta en C#, con el de la llamada: el script recibe la ruta absoluta y no depende de en qué directorio esté el shell.
    // El resultado y los mensajes dicen la ruta absoluta. Sin ssh_set_cwd ($HOME) quedan relativas y la petición lleva la
    // comprobación de que el shell está en $HOME (no es libre del directorio).
    public sealed partial class SoloLecturaConexionTests
    {
        private Peticion[] PeticionesDe(string herramienta) => [.. _gestor!.ListarPeticiones().Where(p => p.Herramienta == herramienta)];

        private int ComandosConArgumento(string ruta) => _fabrica.Ultima!.Comandos.Count(c => ConexionFalsa.IsPrimerArgumento(c, ruta));

        [Fact]
        public async Task EscrituraRelativa_ElScriptRecibeLaRutaAbsoluta()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync("web", "rel.txt", "x", overwrite: true);

            // Assert
            _ = ComandosConArgumento("/proyecto/a/rel.txt").Should().Be(1);
            _ = ComandosConArgumento("rel.txt").Should().Be(0);
            _ = resultado.Ruta.Should().Be("/proyecto/a/rel.txt");
            _ = resultado.Mensaje.Should().StartWith("Archivo escrito correctamente: /proyecto/a/rel.txt ");
            _ = PeticionesDe("ssh_write_file").Should().ContainSingle().Which.IsDirectorioLibre.Should().BeFalse("la ruta pedida era relativa: exige el directorio de la llamada");
        }

        // Sin ssh_set_cwd la ruta se resuelve con el $HOME que capturó el shell al abrirse (no se lee $HOME por otro canal) y
        // la petición exige que el shell esté en él.
        [Fact]
        public async Task EscrituraRelativaSinDirectorio_SeResuelveConElHomeCapturadoYExigeElDirectorio()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("");

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync("web", "rel.txt", "x", overwrite: true);

            // Assert
            _ = ComandosConArgumento("/home/ana/rel.txt").Should().Be(1);
            _ = ComandosConArgumento("rel.txt").Should().Be(0);
            _ = resultado.Ruta.Should().Be("/home/ana/rel.txt");
            // La primera solo abre el shell (para saber su $HOME), sin enviarle nada; la escritura exige el directorio.
            _ = PeticionesDe("ssh_write_file").Should().HaveCount(2).And.ContainSingle(p => p.IsSoloApertura);
            _ = PeticionesDe("ssh_write_file").Single(p => !p.IsSoloApertura).IsDirectorioLibre.Should().BeFalse();
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => FabricaFalsa.IdBloqueHome(c) != null, "no se lee $HOME");
            _ = _fabrica.Ultima.ComandosExec.Should().BeEmpty("ningún canal exec");
        }

        [Fact]
        public async Task ReemplazoRelativo_LecturaYEscrituraRecibenLaRutaAbsoluta()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            // Act
            _ = await herramientas.ReemplazarContenidoArchivoAsync("web", "rel.txt", "hola", "adios");

            // Assert
            string[] conRuta = [.. _fabrica.Ultima!.Comandos.Where(c => c.Contains("rel.txt", StringComparison.Ordinal))];
            _ = conRuta.Should().HaveCount(2, "la lectura y la escritura");
            _ = conRuta.Should().OnlyContain(c => c.Contains("'/proyecto/a/rel.txt'", StringComparison.Ordinal) && !c.Contains("'rel.txt'", StringComparison.Ordinal));
            _ = PeticionesDe("ssh_replace_file_content").Should().HaveCount(2).And.OnlyContain(p => !p.IsDirectorioLibre);
        }

        // Con la subida por el shell (el servidor no admite otro canal): la preparación y la colocación.
        [Fact]
        public async Task EscrituraVolcadaRelativa_LaColocacionRecibeLaRutaAbsoluta()
        {
            // Arrange
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync("web", "rel.txt", volcado.Marca, overwrite: true, contexto: contexto);

            // Assert
            _ = ComandosConArgumento("/proyecto/a/rel.txt").Should().Be(1);
            _ = ComandosConArgumento("rel.txt").Should().Be(0);
            _ = resultado.Ruta.Should().Be("/proyecto/a/rel.txt");
        }
    }
}

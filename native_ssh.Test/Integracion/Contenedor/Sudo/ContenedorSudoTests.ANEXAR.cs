using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Anexar a un archivo de un directorio que no existe falla sin tocar nada y el error nombra la ruta. Con bash 4.2
    // (CentOS 7) el error de la redirección '{candado}>>' nombraba la variable ('candado: No such file or directory'), no la
    // ruta; con bash 5 ya la nombraba.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(CentOs7)]
        [InlineData(ContenedorSudo.Debian)]
        public async Task Anexar_EnUnDirectorioQueNoExiste_ElErrorNombraLaRuta(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string directorio = $"{entorno.DirectorioUsuario}/no_existe_{Guid.NewGuid():N}";
            string ruta = $"{directorio}/x.txt";

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => h.EscribirArchivoAsync(entorno.Destino, ruta, "x\n", append: true)).Should().ThrowAsync<NativeSshException>()).Which;
            salida.WriteLine($"{distro}: {error.Message}");

            // Assert
            _ = error.Message.Should().Contain(directorio).And.NotContain("candado:");
            _ = entorno.Servidor.ComoUsuario("test -e \"$1\" && echo existe || echo no", directorio).TrimEnd().Should().Be("no");
        }
    }
}

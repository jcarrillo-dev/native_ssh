using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad.Bandeja;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Con el temporal de una bajada anterior en la bandeja, una bajada cuyo primer script (la
    // comprobación del archivo en el servidor) falla no sabe si el servidor tiene sha256: lo conserva para reanudar y no da
    // una causa falsa. Antes lo borraba diciendo «sin sha256 en el servidor no se puede reanudar con garantías».
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task BajadaConTemporalAnterior_FallaLaComprobacion_ConservaElTemporal(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1);
            string directorio = entorno.DirectorioUsuario;
            _ = entorno.Servidor.ComoUsuario("printf 'linea1\\nlinea2\\n' > \"$1/datos.txt\"", directorio);
            string parcial = Path.Combine(bandeja, BandejaLocal.NombreParcialesRecepcion, ".datos.txt.ns_parcial");
            await File.WriteAllTextAsync(parcial, "linea1\n");
            File.SetUnixFileMode(parcial, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            RomperBashrc(entorno, "exec 2>&1");
            try
            {
                // Act
                (EstadoPeticionEnum estado, string texto) = await BajarHastaElFinAsync(h, entorno.Destino, $"{directorio}/datos.txt", "datos.txt");

                // Assert
                salida.WriteLine($"{estado}: {texto}");
                _ = estado.Should().Be(EstadoPeticionEnum.Error);
                _ = texto.Should().Contain("se conserva en la bandeja").And.NotContain("sin sha256").And.NotContain("Se borró");
                _ = File.Exists(parcial).Should().BeTrue();
            }
            finally
            {
                RestaurarBashrc(entorno);
                Directory.Delete(bandeja, recursive: true);
            }
        }
    }
}

using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // El caso tardío de PerfilQueRepiteLosErroresEnLaSalida_NuncaDaUnResultadoFalso, sin carrera: un ~/.bashrc cuyo stderr va a
    // un proceso que lo lee hasta el final (hasta que el programa y el shell de login terminan) y solo entonces lo escribe en
    // stdout, así que la línea de inicio de stderr llega siempre detrás de la línea de fin del programa. Es el perfil que mezcla
    // los errores con la salida, y el error lo dice; antes decía que el perfil escribe después de la orden.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Debian)]
        public async Task PerfilQueRepiteLosErroresDetrasDelFin_DiceQueMezclaLosErrores(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string directorio = entorno.DirectorioUsuario;
            _ = entorno.Servidor.ComoUsuario("printf 'linea1\\nlinea2\\n' > \"$1/datos.txt\"", directorio);
            RomperBashrc(entorno, "exec 2> >(t=$(cat); printf '%s\\n' \"$t\")");
            string[] resultados;
            try
            {
                // Act
                resultados =
                [
                    await IntentoAsync(() => h.LeerArchivoAsync(entorno.Destino, $"{directorio}/datos.txt")),
                    await IntentoAsync(() => h.BuscarPorNombreAsync(entorno.Destino, "*.txt", directorio)),
                    await IntentoAsync(() => h.ListarDirectoriosAsync(entorno.Destino, directorio, profundidadMax: 1, incluirArchivos: true))
                ];
            }
            finally
            {
                RestaurarBashrc(entorno);
            }

            // Assert
            salida.WriteLine(string.Join("\n--\n", resultados));
            foreach (string r in resultados)
                _ = r.Should().StartWith("ERROR: ").And.Contain("mezcla los errores").And.NotContain("escribe en la salida después").And.NotContain("__NS_");
        }
    }
}

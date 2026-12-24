using System.Linq;
using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Un TMOUT exportado por el perfil: bash lo usa como plazo de todo 'read', también en el script de una lectura, y el bucle
    // que lee los nombres de find terminaba antes de tiempo y daba la lista vacía (o cortada) como completa (medido
    // con un find de unas décimas de segundo). El programa quita TMOUT y FUNCNEST antes del script.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "export TMOUT=0.1")]
        [InlineData(ContenedorSudo.CentOs, "export TMOUT=0.1")]
        [InlineData(ContenedorSudo.Debian, "export FUNCNEST=1")]
        public async Task PerfilConTmoutOFuncnest_LasListasSalenEnteras(string distro, string linea)
        {
            // Arrange: un 'sort' lento en /usr/local/bin (delante en el PATH), para que la lista tarde más que el TMOUT en llegar
            // al bucle que la lee.
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string grande = $"{entorno.DirectorioUsuario}/grande";
            _ = entorno.Servidor.ComoUsuario("mkdir -p \"$1\" && cd \"$1\" && seq -f 'f%06g' 1 20 | xargs touch", grande);
            _ = entorno.Root("""
                real=$(command -v sort) || exit 3
                printf '#!/bin/sh\nsleep 0.5\nexec %s "$@"\n' "$real" > /usr/local/bin/sort
                chmod 755 /usr/local/bin/sort
                """);
            RomperBashrc(entorno, linea);
            try
            {
                // Act
                string listado = await h.ListarDirectoriosAsync(entorno.Destino, grande, profundidadMax: 1, incluirArchivos: true, maxResultados: 5);
                string porNombre = await h.BuscarPorNombreAsync(entorno.Destino, "f00000*", grande);

                // Assert
                salida.WriteLine($"{listado}\n--\n{porNombre}");
                _ = listado.Split('\n')[0].Should().Be("f000001");
                _ = porNombre.Split('\n')[..9].Should().Equal(Enumerable.Range(1, 9).Select(i => $"f{i:000000}"));
            }
            finally
            {
                RestaurarBashrc(entorno);
                _ = entorno.Servidor.RootConCodigo("rm -f /usr/local/bin/sort");
            }
        }
    }
}

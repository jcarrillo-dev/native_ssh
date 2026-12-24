using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Con los motores reales (Debian: grep de GNU; Alpine: find y grep de busybox, el lote y el bucle), en los tres
    // modos: una salida guardada real (X, comando secreto) y otra (Y) copiada en directorios raros; nombres plantados que
    // imitan a X (también el aviso de rg tras un binario, que en contar no se busca). X nunca se anota en el árbol; Y, sí.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        public async Task Buscar_NombresQueImitanUnaSalidaGuardada_NuncaSeAtribuyenYLasCopiasSi(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            ResultadoComando x = await herramientas.EjecutarAsync(entorno.Destino, "echo ERROR x; echo COMANDO-X-SECRETO", esperarSegundos: 60, guardarSalida: true).ComoComando();
            ResultadoComando y = await herramientas.EjecutarAsync(entorno.Destino, "echo ERROR y; echo COMANDO-Y", esperarSegundos: 60, guardarSalida: true).ComoComando();
            _ = entorno.Servidor.ComoUsuario("""
                cd "$1"; X=$2; Y=$3
                nl=$(printf '\nx'); nl=${nl%x}; cr=$(printf '\rx'); cr=${cr%x}
                rm -rf rv; mkdir -p rv "rv/$X.out:bak" 'rv/x:logs' "rv/d${nl}n"
                printf 'ERROR p1\n' > "rv/$X.out:1:falso"
                printf 'ERROR p2\n' > "rv/a${nl}$X.out"
                printf 'ERROR p3\n' > "rv/$X.out:bak/f.txt"
                printf 'ERROR p4\n' > "rv/cr${cr}$X.out"
                printf 'ERROR p\n' > rv/p
                printf 'ERROR p5\n' > "rv/p: WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 3)${nl}$X.out"
                printf 'ERROR p6\n' > "rv/$X.out: \"rm -rf\"]"
                printf 'ERROR p7\nERROR p8\n' > "rv/muchas${nl}${nl}${nl}${nl}${nl}$X.out"
                printf 'ERROR comilla\n' > 'rv/"q.txt'
                printf 'ERROR corchete\n' > 'rv/[c].txt'
                printf 'ERROR guion\n' > rv/-guion.txt
                printf 'ERROR barra\n' > 'rv/barra\inv.txt'
                printf 'ERROR pct\n' > 'rv/pct%s%n.txt'
                printf 'ERROR copia\n' > "rv/x:logs/$Y.out"
                printf 'ERROR copia2\n' > "rv/d${nl}n/$Y.out"
                ln -s x:logs rv/enlace
                ln -s x:logs 'rv/enlace:logs'
                ln -s "../$X.out:1:falso" "rv/x:logs/$X.out"
                mkdir -p 'rv2:dir'; printf 'ERROR q1\n' > 'rv2:dir/normal.txt'; printf 'ERROR q2\n' > "rv2:dir/$X.out:9:z"; cp "rv/x:logs/$Y.out" 'rv2:dir/'
                """, entorno.DirectorioUsuario, x.Id!, y.Id!);
            _ = await herramientas.FijarDirectorioAsync(entorno.Destino, entorno.DirectorioUsuario);
            List<string> fallos = [];

            async Task Probar(string etiqueta, string ruta, int limite, int contexto, bool isContar, bool isYEsperado)
            {
                string texto = await herramientas.BuscarAsync(entorno.Destino, "ERROR", ruta, maxResultados: limite, contexto: contexto, contar: isContar);
                if (texto.Contains("COMANDO-X-SECRETO", StringComparison.Ordinal))
                    fallos.Add($"{etiqueta} {ruta} limite={limite} contexto={contexto} contar={isContar}: atribuye X\n{texto}");
                if (isYEsperado && !texto.Contains("COMANDO-Y", StringComparison.Ordinal))
                    fallos.Add($"{etiqueta} {ruta} limite={limite} contexto={contexto} contar={isContar}: no anota Y");
                int fin = texto.IndexOf("\n\n", StringComparison.Ordinal);
                if (!isContar && contexto == 0 && fin > 0 && texto[..fin].Split('\n').Length > limite)
                    fallos.Add($"{etiqueta} {ruta} limite={limite}: más líneas que el límite");
            }

            // Act
            foreach (string ruta in (string[])["rv", "rv/", "./rv", "rv2:dir", "rv/enlace", "rv/enlace:logs"])
            {
                await Probar("modos", ruta, 50, 0, false, true);
                await Probar("modos", ruta, 50, 1, false, true);
                await Probar("modos", ruta, 50, 0, true, true);
                for (int limite = 1; limite <= 22; limite++)
                    await Probar("corte", ruta, limite, 0, false, false);
            }

            foreach (string ruta in (string[])[$"rv/{x.Id}.out:1:falso", $"rv/a\n{x.Id}.out", $"rv/{x.Id}.out: \"rm -rf\"]"])
            {
                await Probar("archivo", ruta, 50, 0, false, false);
                await Probar("archivo", ruta, 50, 1, false, false);
                await Probar("archivo", ruta, 50, 0, true, false);
            }

            // Enlace '<X>.out' a un archivo plantado, pedido como ruta: se sigue y se anota con X (documentado: solo cuenta el
            // nombre del archivo).
            string enlace = await herramientas.BuscarAsync(entorno.Destino, "ERROR", $"rv/x:logs/{x.Id}.out");

            // Assert
            _ = fallos.Should().BeEmpty();
            _ = enlace.Should().Contain("COMANDO-X-SECRETO");
        }
    }
}

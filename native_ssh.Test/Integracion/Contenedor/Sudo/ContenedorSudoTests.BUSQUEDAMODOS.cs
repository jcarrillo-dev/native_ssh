using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Punto 2 de la v2.5 con los motores de verdad: Debian (grep de GNU, -P) y Alpine (busybox: recorrido con find + grep
    // -E y el bucle por archivo del contexto). Recuento, contexto y tope por archivo dan lo mismo en las dos; los binarios que
    // casan solo los nombra Debian (busybox los busca como texto).
    public sealed partial class ContenedorSudoTests
    {
        private static string PrepararArbolModos(Entorno entorno)
        {
            _ = entorno.Servidor.ComoUsuario("""
                cd "$1"
                mkdir -p modos/logs 'modos/dir:raro'
                printf 'inicio\nERROR uno\nERROR dos\nnada\nnada\nnada\nERROR tres\nfin\n' > modos/logs/app-2026-10-19.log
                printf 'ERROR a\nb\nc\n' > 'modos/dir:raro/x:1:y.txt'
                printf 'todo bien\n' > modos/logs/limpio.log
                printf '\0cabecera\nERROR binario\n' > modos/logs/volcado.bin
                """, entorno.DirectorioUsuario);
            return $"{entorno.DirectorioUsuario}/modos";
        }

        // busybox con el recorrido en bytes (patrón sin '.', clases ni escapes): el '?' de 'extension' cuenta bytes, así que no
        // casa con un carácter no ASCII. Con un patrón que se busca en caracteres, sí. Limitación declarada.
        [FactContenedor]
        public async Task Buscar_BusyboxConInterrogacionEnExtension_CuentaBytesSoloSiElPatronVaEnBytes()
        {
            // Arrange
            await using Entorno entorno = Preparar(ContenedorSudo.Alpine);
            HerramientasSsh herramientas = entorno.Herramientas();
            _ = entorno.Servidor.ComoUsuario("""
                cd "$1"
                mkdir -p extension
                printf 'hola\n' > extension/x.tñt
                printf 'hola\n' > extension/x.txt
                """, entorno.DirectorioUsuario);
            _ = await herramientas.FijarDirectorioAsync(entorno.Destino, $"{entorno.DirectorioUsuario}/extension");

            // Act
            string enBytes = await herramientas.BuscarAsync(entorno.Destino, "hola", ".", extension: "*.t?t");
            string enCaracteres = await herramientas.BuscarAsync(entorno.Destino, "ho.a", ".", extension: "*.t?t");

            // Assert
            _ = enBytes.Should().Contain("x.txt").And.NotContain("x.tñt");
            _ = enCaracteres.Should().Contain("x.txt").And.Contain("x.tñt");
        }

        // Con los motores de verdad: un nombre con salto de línea y ':500' no falsifica nada.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Buscar_NombreHostil_NoFalsificaElRecuento(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            _ = entorno.Servidor.ComoUsuario("""
                cd "$1"
                mkdir -p hostil
                printf 'ERROR uno\nERROR dos\n' > "hostil/z:500
                q"
                """, entorno.DirectorioUsuario);
            _ = await herramientas.FijarDirectorioAsync(entorno.Destino, $"{entorno.DirectorioUsuario}/hostil");

            // Act
            string recuento = await herramientas.BuscarAsync(entorno.Destino, "ERROR", ".", contar: true);

            // Assert
            _ = recuento.Should().Be($"\"./z:500\\nq\":2\n\n[Total: 2 líneas que casan en 1 archivo; recuento sin tope]\n[motor: {Motor(distro)}]");
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Buscar_RecuentoContextoYTopePorArchivo_IgualesEnLasDosDistros(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            _ = await herramientas.FijarDirectorioAsync(entorno.Destino, PrepararArbolModos(entorno));
            string pie = $"[motor: {Motor(distro)}]";
            string binarios = ContenedorSudo.IsGnu(distro)
                ? "[1 archivo casa con el patrón y pueden faltarle líneas: ./logs/volcado.bin. Es binario (lleva un byte NUL: como mucho sale lo de antes, y contar=true no lo cuenta), cambió durante la búsqueda o el motor falló antes de acabarlo. Para verlo, ssh_read_file.]\n"
                : string.Empty;

            // Act
            string recuento = await herramientas.BuscarAsync(entorno.Destino, "ERROR [a-z]+", ".", contar: true, maxResultados: 1);
            string contexto = await herramientas.BuscarAsync(entorno.Destino, "ERROR [a-z]+", "logs/app-2026-10-19.log", contexto: 1);
            string porArchivo = await herramientas.BuscarAsync(entorno.Destino, "ERROR [a-z]+", "logs/app-2026-10-19.log", maxPorArchivo: 1);

            // Assert
            string volcado = ContenedorSudo.IsGnu(distro) ? string.Empty : "./logs/volcado.bin:1\n";
            _ = recuento.Should().Be($"./dir:raro/x:1:y.txt:1\n./logs/app-2026-10-19.log:3\n{volcado}\n[Total: {(ContenedorSudo.IsGnu(distro) ? 4 : 5)} líneas que casan en {(ContenedorSudo.IsGnu(distro) ? 2 : 3)} archivos; recuento sin tope]\n{binarios}{pie}");
            _ = contexto.Should().Be($"logs/app-2026-10-19.log-1-inicio\nlogs/app-2026-10-19.log:2:ERROR uno\nlogs/app-2026-10-19.log:3:ERROR dos\nlogs/app-2026-10-19.log-4-nada\n--\nlogs/app-2026-10-19.log-6-nada\nlogs/app-2026-10-19.log:7:ERROR tres\nlogs/app-2026-10-19.log-8-fin\n\n{pie}");
            _ = porArchivo.Should().Be($"logs/app-2026-10-19.log:2:ERROR uno\n\n{pie}");
        }
    }
}

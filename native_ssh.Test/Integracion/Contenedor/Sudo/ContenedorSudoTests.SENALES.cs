using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // El script de una lectura muere por una señal que manda otro antes de su plazo (un 'kill', el OOM killer, la parada del
    // servidor), al bash del script o a una de sus subshells: bash escribe en stderr el aviso de esa muerte con el texto de la
    // orden que murió, que es el de native_ssh («Terminated  timeout -k 2 "$2" bash --noprofile --norc -c "$s" …» o el script
    // entero). El error dice la señal y no da ese texto. Que al vencer el plazo no quede ningún proceso del script vivo lo
    // prueba ContenedorSudoTests.HUERFANOS.
    public sealed partial class ContenedorSudoTests
    {
        // Como root: un 'head' falso en /usr/local/bin que, al leer datos.txt, manda 'senal' al bash del script ('script': el
        // padre de su subshell) o a la subshell que lo lanza ('sub'), espera a morir y si no, sigue con el de verdad.
        private static void PonerHeadQueMataAlScript(Entorno entorno, string senal, string aQuien) =>
            _ = entorno.Root("""
                real=$(command -v head) || exit 3
                printf '#!/bin/sh\ncase " $* " in *datos.txt*) a=$PPID; [ %s = script ] && a=$(awk "{print \\$4}" /proc/$PPID/stat); kill -%s $a; sleep 2;; esac\nexec %s "$@"\n' "$2" "$1" "$real" > /usr/local/bin/head
                chmod 755 /usr/local/bin/head
                """, senal, aQuien);

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "TERM", "script")]
        [InlineData(ContenedorSudo.Debian, "TERM", "sub")]
        [InlineData(ContenedorSudo.Debian, "KILL", "script")]
        [InlineData(ContenedorSudo.Debian, "KILL", "sub")]
        [InlineData(ContenedorSudo.Alpine, "TERM", "script")]
        [InlineData(ContenedorSudo.Alpine, "TERM", "sub")]
        [InlineData(ContenedorSudo.Alpine, "KILL", "script")]
        [InlineData(ContenedorSudo.Alpine, "KILL", "sub")]
        public async Task Lectura_ElScriptMuerePorUnaSenalAntesDelPlazo_ElErrorDiceLaSenalSinElTextoInterno(string distro, string senal, string aQuien)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string archivo = $"{entorno.DirectorioUsuario}/datos.txt";
            _ = entorno.Servidor.ComoUsuario("printf 'linea1\\nlinea2\\n' > \"$1\"", archivo);
            PonerHeadQueMataAlScript(entorno, senal, aQuien);
            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => h.LeerArchivoAsync(entorno.Destino, archivo));

                // Assert
                salida.WriteLine(error?.Message ?? "(sin error)");
                _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain($"SIG{senal}").And.NotContain("tiempo agotado");
                _ = error!.Message.Should().NotContainAny(["timeout -k", "--noprofile", "__NS_", "printf", "sin_acceso"]);
            }
            finally
            {
                _ = entorno.Servidor.RootConCodigo("rm -f /usr/local/bin/head");
            }
        }
    }
}

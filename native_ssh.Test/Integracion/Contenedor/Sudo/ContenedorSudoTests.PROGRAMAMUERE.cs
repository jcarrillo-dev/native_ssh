using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Un programa de un script de lectura que muere en el servidor (SIGKILL: el OOM killer, un 'kill -9'): un falso en
    // /usr/local/bin, delante del de verdad en el PATH, que escribe un poco (o nada) y se mata. La herramienta da error, nunca
    // un resultado parcial como si fuera completo ni «vacío». El falso se quita siempre al terminar.
    public sealed partial class ContenedorSudoTests
    {
        // Como root: pone en /usr/local/bin un 'programa' falso que, si sus argumentos casan con 'patron' (un patrón de
        // 'case'), ejecuta 'antes' y se mata con SIGKILL; si no, ejecuta el de verdad.
        private static void PonerProgramaQueMuere(Entorno entorno, string programa, string patron, string antes) =>
            _ = entorno.Root("""
                real=$(command -v "$1") || exit 3
                printf '#!/bin/sh\ncase " $* " in %s) %s kill -9 $$;; esac\nexec %s "$@"\n' "$2" "$3" "$real" > "/usr/local/bin/$1"
                chmod 755 "/usr/local/bin/$1"
                """, programa, patron, antes);

        private static void QuitarProgramaQueMuere(Entorno entorno, string programa) =>
            _ = entorno.Servidor.RootConCodigo("rm -f \"/usr/local/bin/$1\"", programa);

        // El 'find' de ssh_list_dir muere tras dar un nombre o sin dar ninguno: error, no «a-medias» como listado completo
        // ni «No se encontraron elementos». También con el find de busybox (Alpine).
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, true)]
        [InlineData(ContenedorSudo.Debian, false)]
        [InlineData(ContenedorSudo.Alpine, true)]
        [InlineData(ContenedorSudo.Alpine, false)]
        [InlineData(ContenedorSudo.CentOs, true)]
        [InlineData(ContenedorSudo.Ubi, false)]
        public async Task ListDir_ElFindMuereAMitad_ErrorYNoUnListadoParcialNiVacio(string distro, bool isConUnNombre)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            _ = entorno.Servidor.ComoUsuario("mkdir -p \"$1/b\" \"$1/c\" && : > \"$1/d.txt\"", entorno.DirectorioUsuario);
            PonerProgramaQueMuere(entorno, "find", "*' -print0 '*", isConUnNombre ? "printf './a-medias\\0';" : "");
            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => h.ListarDirectoriosAsync(entorno.Destino, entorno.DirectorioUsuario, incluirArchivos: true));
                QuitarProgramaQueMuere(entorno, "find");
                string listado = await h.ListarDirectoriosAsync(entorno.Destino, entorno.DirectorioUsuario, incluirArchivos: true);

                // Assert
                salida.WriteLine(error?.Message ?? "(sin error)");
                _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("find").And.NotContain("tiempo agotado");
                _ = listado.Should().Be("b/\nc/\nd.txt");
            }
            finally
            {
                QuitarProgramaQueMuere(entorno, "find");
            }
        }

        // B.iii: el 'head' de ssh_read_file o el 'grep' de ssh_search mueren al momento por SIGKILL: el error lo dice, no
        // «La operación no terminó en 60 s (tiempo agotado)».
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "head")]
        [InlineData(ContenedorSudo.Debian, "grep")]
        [InlineData(ContenedorSudo.CentOs, "head")]
        [InlineData(ContenedorSudo.CentOs, "grep")]
        public async Task Lectura_UnProgramaMuerePorSigkill_NoDiceTiempoAgotado(string distro, string programa)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string archivo = $"{entorno.DirectorioUsuario}/datos.txt";
            _ = entorno.Servidor.ComoUsuario("printf 'linea1\\nlinea2\\n' > \"$1\"", archivo);
            PonerProgramaQueMuere(entorno, programa, $"*{entorno.DirectorioUsuario}*", "printf 'linea1\\n';");
            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => programa == "head" ? h.LeerArchivoAsync(entorno.Destino, archivo) : h.BuscarAsync(entorno.Destino, "linea", archivo));

                // Assert
                salida.WriteLine(error?.Message ?? "(sin error)");
                _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("SIGKILL").And.NotContain("tiempo agotado");
            }
            finally
            {
                QuitarProgramaQueMuere(entorno, programa);
            }
        }

        // El grep de busybox (Alpine, sin grep de GNU) que escribe una línea y muere
        // por SIGKILL, buscando en un archivo o en un directorio, también con un patrón sin coincidencias, con contexto o
        // contando: error de SIGKILL,
        // no un resultado (antes daba isError=false con esa línea; busybox find -exec … + da 1 igual que sin coincidencias).
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Alpine, "linea", true, 0, false)]
        [InlineData(ContenedorSudo.Alpine, "linea", false, 0, false)]
        [InlineData(ContenedorSudo.Alpine, "zzz", false, 0, false)]
        [InlineData(ContenedorSudo.Alpine, "linea", true, 1, false)]
        [InlineData(ContenedorSudo.Alpine, "linea", false, 1, false)]
        [InlineData(ContenedorSudo.Alpine, "linea", true, 0, true)]
        [InlineData(ContenedorSudo.Alpine, "linea", false, 0, true)]
        public async Task Busqueda_ElGrepDeBusyboxMuere_ErrorDeSigkill(string distro, string patron, bool isArchivo, int contexto, bool isContar)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string archivo = $"{entorno.DirectorioUsuario}/datos.txt";
            _ = entorno.Servidor.ComoUsuario("printf 'linea1\\nlinea2\\n' > \"$1\"", archivo);
            PonerProgramaQueMuere(entorno, "grep", $"*{entorno.DirectorioUsuario}*", $"printf '%s:1:linea1\\n' '{archivo}';");
            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => h.BuscarAsync(entorno.Destino, patron, isArchivo ? archivo : entorno.DirectorioUsuario, contexto: contexto, contar: isContar));

                // Assert
                salida.WriteLine(error?.Message ?? "(sin error)");
                _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("SIGKILL").And.NotContain("tiempo agotado");
            }
            finally
            {
                QuitarProgramaQueMuere(entorno, "grep");
            }
        }
    }
}

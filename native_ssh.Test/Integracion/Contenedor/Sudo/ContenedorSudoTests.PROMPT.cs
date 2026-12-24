using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Integracion.Entrada;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Las órdenes corrientes que dejan un prompt en el shell de la sesión, en el bash de cada distribución (4.2 a 5.3): activar un
    // entorno virtual de Python en las siete, y volver a cargar los archivos de arranque donde ponen PS1 (~/.bashrc en Debian y
    // Ubuntu, /etc/profile en Alpine). Tras ellas, la salida de ssh_exec es la del comando y las herramientas van
    // (PromptDelUsuarioTests, con el bash de esta máquina).
    public sealed partial class ContenedorSudoTests
    {
        // Un entorno virtual de verdad si la imagen trae python3 con venv; si no, un 'activate' con lo que hace el de CPython con el
        // prompt, el PATH y su función 'deactivate'.
        private const string CrearVenv = """
            if python3 -m venv --without-pip "$1/venv" >/dev/null 2>&1; then echo "venv de $(python3 --version)"; exit 0; fi
            mkdir -p "$1/venv/bin" && cat > "$1/venv/bin/activate" <<'FIN'
            deactivate () {
                if [ -n "${_OLD_VIRTUAL_PATH:-}" ] ; then PATH="${_OLD_VIRTUAL_PATH:-}"; export PATH; unset _OLD_VIRTUAL_PATH; fi
                hash -r 2> /dev/null
                if [ -n "${_OLD_VIRTUAL_PS1:-}" ] ; then PS1="${_OLD_VIRTUAL_PS1:-}"; export PS1; unset _OLD_VIRTUAL_PS1; fi
                unset VIRTUAL_ENV
                if [ ! "${1:-}" = "nondestructive" ] ; then unset -f deactivate; fi
            }
            deactivate nondestructive
            VIRTUAL_ENV="$1"
            export VIRTUAL_ENV
            _OLD_VIRTUAL_PATH="$PATH"
            PATH="$VIRTUAL_ENV/bin:$PATH"
            export PATH
            if [ -z "${VIRTUAL_ENV_DISABLE_PROMPT:-}" ] ; then
                _OLD_VIRTUAL_PS1="${PS1:-}"
                PS1="(venv) ${PS1:-}"
                export PS1
            fi
            hash -r 2> /dev/null
            FIN
            echo 'activate escrito'
            """;

        public static TheoryData<string, string> OrdenesQueDejanUnPrompt()
        {
            TheoryData<string, string> datos = [];
            foreach (string distro in new[] { ContenedorSudo.Debian, ContenedorSudo.Alpine, ContenedorSudo.CentOs, ContenedorSudo.Ubi, Rocky8, Ubuntu2004, CentOs7 })
            {
                datos.Add(distro, ". @D@/venv/bin/activate");
                datos.Add(distro, "PS1='(venv) ' PS0='[cero] '; set -e");
            }

            datos.Add(ContenedorSudo.Debian, ". ~/.bashrc");
            datos.Add(Ubuntu2004, ". ~/.bashrc");
            datos.Add(ContenedorSudo.Alpine, ". /etc/profile");
            return datos;
        }

        [TheoryContenedor]
        [MemberData(nameof(OrdenesQueDejanUnPrompt))]
        public async Task OrdenQueDejaUnPrompt_LaSalidaNoLoLlevaYLasHerramientasVan(string distro, string orden)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string destino = entorno.Destino;
            string d = entorno.DirectorioUsuario;
            salida.WriteLine($"{distro}: {entorno.Servidor.ComoUsuario(CrearVenv, d)}");
            _ = entorno.Servidor.ComoUsuario("mkdir \"$1/sub\" && printf 'valor=VIEJO\\n' > \"$1/reemplazado.txt\"", d);
            string completa = orden.Replace("@D@", d, StringComparison.Ordinal);
            string? directorio = null;

            // Act: la orden, justo antes de cada herramienta.
            ResultadoComando deja = await h.EjecutarAsync(destino, $"{completa}; declare -p PS1", 30, 30).ComoComando();
            ResultadoComando primera = await h.EjecutarAsync(destino, "echo limpio", 30, 30).ComoComando();
            _ = await h.EjecutarAsync(destino, completa, 30, 30).ComoComando();
            Exception? cwd = await Record.ExceptionAsync(async () => directorio = (await h.FijarDirectorioAsync(destino, $"{d}/sub")).Directorio);
            _ = await h.EjecutarAsync(destino, completa, 30, 30).ComoComando();
            Exception? reemplazo = await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync(destino, $"{d}/reemplazado.txt", "VIEJO", "NUEVO"));
            _ = await h.EjecutarAsync(destino, completa, 30, 30).ComoComando();
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(destino, $"{d}/nuevo.txt", "contenido\n"));
            _ = await h.EjecutarAsync(destino, completa, 30, 30).ComoComando();
            ResultadoComando ultima = await h.EjecutarAsync(destino, "echo limpio", 30, 30).ComoComando();

            // Assert
            salida.WriteLine($"{completa}: {deja.Estado} [{deja.Salida}] {deja.Aviso}\nprimera [{primera.Salida}]\ncwd {cwd?.Message}\nreemplazo {reemplazo?.Message}\nescritura {escritura?.Message}\núltima [{ultima.Salida}]");
            _ = deja.Salida.Should().MatchRegex("PS1=\".+\"", "la orden deja un prompt: si no, la prueba no mide nada");
            _ = primera.Salida.Should().Be("limpio\n");
            _ = cwd.Should().BeNull();
            _ = directorio.Should().Be($"{d}/sub");
            _ = reemplazo.Should().BeNull();
            _ = escritura.Should().BeNull();
            _ = entorno.Servidor.ComoUsuario("cat -- \"$1/reemplazado.txt\" \"$1/nuevo.txt\"", d).Should().Be("valor=NUEVO\ncontenido\n");
            _ = ultima.Salida.Should().Be("limpio\n");
        }

        public static TheoryData<string> LasSiete() => [ContenedorSudo.Debian, ContenedorSudo.Alpine, ContenedorSudo.CentOs, ContenedorSudo.Ubi, Rocky8, Ubuntu2004, CentOs7];

        // Un comando dejó un alias por cada palabra reservada de bash, y otro abandona su línea sin leer lo que se le tecleó: ni una
        // orden se ejecuta ni una contraseña llega como argumento a otro programa, por 'command_not_found_handle' (MatrizColaTests, con
        // el bash de esta máquina).
        [TheoryContenedor]
        [MemberData(nameof(LasSiete))]
        public async Task AliasDeLasPalabrasReservadas_LoQueElComandoNoLeeNoSeEjecuta(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string destino = entorno.Destino;
            string d = entorno.DirectorioUsuario;
            _ = await h.EjecutarAsync(destino, $"command_not_found_handle() {{ printf '%s\\n' \"$@\" >>'{d}/argumentos'; return 127; }}; {MatrizColaTests.AliasReservadas}", 30, 30).ComoComando();

            // Act
            ResultadoComando lanzado = await h.EjecutarAsync(destino, "echo CLAVE:; sleep 2; declare -i __n_ns; __n_ns=08", 8, 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(entorno.Gestor, lanzado.Id, "CLAVE:");
            _ = await h.EnviarEntradaAsync(lanzado.Id, "Ejemplo-9f3kQ7", esperarSegundos: 0, secreto: true).ComoComando();
            _ = await h.EnviarEntradaAsync(lanzado.Id, $">'{d}/tecleado'", esperarSegundos: 0).ComoComando();
            ResultadoComando comando = await h.LeerSalidaAsync(lanzado.Id, esperarSegundos: 40).ComoComando();
            ResultadoComando siguiente = await h.EjecutarAsync(destino, "ns_no_existe", 30, 30).ComoComando();

            // Assert
            salida.WriteLine($"{distro}: {comando.Estado} [{comando.Salida}] {comando.Aviso}\nsiguiente [{siguiente.Salida}] {siguiente.Aviso}");
            _ = entorno.Servidor.ComoUsuario("cat -- \"$1/argumentos\"; ls -- \"$1\"", d).Should().Be("ns_no_existe\nargumentos\n");
            _ = comando.Aviso.Should().StartWith("El comando empezó, pero bash abandonó su línea antes de terminarla");
        }
    }
}

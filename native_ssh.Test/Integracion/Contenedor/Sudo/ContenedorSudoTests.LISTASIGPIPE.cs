using System.Globalization;
using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // ssh_find y ssh_list_dir con más nombres de los que se devuelven y de los que caben en la tubería, en un servidor donde SIGPIPE
    // llega ignorada a lo que lanza el shell de la cuenta (un perfil con «trap '' PIPE»; un bash que la hereda así no puede
    // devolverle su valor): 'sort' no moría al irse quien recorta la lista, sino que fallaba al escribir, y las dos herramientas
    // daban un error en lugar de la lista. La respuesta es la misma con la señal ignorada que sin ella.
    public sealed partial class ContenedorSudoTests
    {
        private const string EnvoltorioSigpipe = "/usr/local/bin/ns_sigpipe_ignorada";

        private static readonly (string Herramienta, int Maximo, bool IsConTamano)[] Listas =
            [("ssh_find", 5, false), ("ssh_find", 200, false), ("ssh_find", 5, true), ("ssh_list_dir", 5, false), ("ssh_list_dir", 200, false), ("ssh_list_dir con archivos", 5, false), ("ssh_list_dir con archivos", 200, false)];

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(CentOs7)]
        [InlineData(ContenedorSudo.Alpine)]
        public async Task ListaQueNoCabeEnLaTuberia_ConSigpipeIgnorada_LaMismaRespuestaQueSinIgnorarla(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string archivos = $"{entorno.DirectorioUsuario}/archivos";
            string carpetas = $"{entorno.DirectorioUsuario}/carpetas";
            string bytes = entorno.Servidor.ComoUsuario("""
                mkdir "$1" "$2"
                i=0
                while [ "$i" -lt 6000 ]; do printf 'un_nombre_bastante_largo_para_llenar_la_tuberia_%06d\n' "$i"; i=$((i + 1)); done > "$1.nombres"
                cd "$1" && xargs touch < "$1.nombres" && cd "$2" && xargs mkdir < "$1.nombres" && wc -c < "$1.nombres"
                """, archivos, carpetas);

            // Act
            (string senalPorDefecto, string[] porDefecto) = await ListarTodoAsync(entorno, archivos, carpetas);
            string senalIgnorada;
            string[] ignorada;
            try
            {
                IgnorarSigpipe(entorno);
                (senalIgnorada, ignorada) = await ListarTodoAsync(entorno, archivos, carpetas);
            }
            finally
            {
                DejarDeIgnorarSigpipe(entorno);
            }

            // Assert: la señal (el bit 13) llega como se quiere medir a lo que ejecuta el script, y la lista no cabe en 64 KiB.
            for (int i = 0; i < Listas.Length; i++)
                salida.WriteLine($"{Listas[i]}\n  por defecto: {Final(porDefecto[i])}\n  ignorada: {Final(ignorada[i])}");
            using AssertionScope condiciones = new();
            _ = int.Parse(bytes, CultureInfo.InvariantCulture).Should().BeGreaterThan(4 * 65536);
            _ = senalPorDefecto.Should().Be("0000000000000000");
            _ = senalIgnorada.Should().Be("0000000000001000");
            for (int i = 0; i < Listas.Length; i++)
            {
                (string _, int maximo, bool isConTamano) = Listas[i];
                _ = porDefecto[i].Split('\n').Take(maximo).Should().Equal(Enumerable.Range(0, maximo).Select(n => $"{(isConTamano ? "0 B\t" : "")}un_nombre_bastante_largo_para_llenar_la_tuberia_{n:000000}"));
                _ = porDefecto[i].Should().Contain($"[Límite alcanzado: se muestran {maximo} ");
                _ = ignorada[i].Should().Be(porDefecto[i], "{0}", Listas[i]);
            }

            static string Final(string respuesta) => respuesta[^Math.Min(260, respuesta.Length)..].Replace("\n", "\\n", StringComparison.Ordinal);
        }

        // Las señales ignoradas (SigIgn) por un programa del script de ssh_read_file y las respuestas de Listas, por una conexión
        // nueva. La de los tamaños, solo con los 2000 primeros nombres: el find de busybox no tiene -printf y se lanza un stat por
        // cada uno.
        private static async Task<(string Senal, string[] Respuestas)> ListarTodoAsync(Entorno entorno, string archivos, string carpetas)
        {
            await using GestorSesiones gestor = entorno.Servidor.Gestor();
            HerramientasSsh h = entorno.Servidor.Herramientas(gestor);
            string estado = await h.LeerArchivoAsync(entorno.Destino, "/proc/self/status");
            string senal = estado.Split('\n').Single(static l => l.StartsWith("SigIgn:\t", StringComparison.Ordinal))["SigIgn:\t".Length..];
            string[] respuestas = new string[Listas.Length];
            for (int i = 0; i < Listas.Length; i++)
            {
                (string herramienta, int maximo, bool isConTamano) = Listas[i];
                respuestas[i] = await IntentoAsync(() => isConTamano ? h.BuscarPorNombreAsync(entorno.Destino, "*_00[01]???", archivos, maxResultados: maximo, tamanoMax: "0")
                    : herramienta == "ssh_find" ? h.BuscarPorNombreAsync(entorno.Destino, "un_*", archivos, maxResultados: maximo)
                    : h.ListarDirectoriosAsync(entorno.Destino, herramienta == "ssh_list_dir" ? carpetas : archivos, maxResultados: maximo, incluirArchivos: herramienta != "ssh_list_dir"));
            }

            return (senal, respuestas);
        }

        // En Debian y CentOS 7, con «trap '' PIPE» en ~/.bashrc. El bash de Alpine no lo ejecuta en un canal sin terminal (medido):
        // allí la ignora un envoltorio puesto de shell de la cuenta, que vale para las conexiones siguientes.
        private static void IgnorarSigpipe(Entorno entorno)
        {
            if (entorno.Servidor.Distro != ContenedorSudo.Alpine)
            {
                RomperBashrc(entorno, "trap '' PIPE");
                return;
            }

            _ = entorno.Root("""
                printf '#!/bin/bash\ntrap "" PIPE\nexec /bin/bash "$@"\n' > "$2"
                chmod 755 "$2"
                cp -p /etc/passwd /root/ns_passwd
                sed "s|^\($1:.*:\)/bin/bash\$|\1$2|" /root/ns_passwd > /etc/passwd
                """, entorno.Servidor.Usuario, EnvoltorioSigpipe);
        }

        private static void DejarDeIgnorarSigpipe(Entorno entorno)
        {
            if (entorno.Servidor.Distro != ContenedorSudo.Alpine)
                RestaurarBashrc(entorno);
            else
                _ = entorno.Root("[ ! -e /root/ns_passwd ] || { cat /root/ns_passwd > /etc/passwd && rm -f /root/ns_passwd; }; rm -f \"$1\"", EnvoltorioSigpipe);
        }
    }
}

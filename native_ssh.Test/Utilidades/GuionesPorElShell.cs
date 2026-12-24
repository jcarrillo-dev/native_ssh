using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Utilidades
{
    // Las herramientas cuyo guion corre por el shell de la sesión (el lanzador y su cargador): lo que responde cada una, para
    // compararlo entre dos estados de ese shell, y el límite de CPU que ve 'ssh_exec' después de cada una.
    internal static class GuionesPorElShell
    {
        // El de cada proceso de un guion: el plazo mayor de una petición, blando y duro.
        internal static string LimiteDelGuion { get; } = $"{(int)GestorSesiones.TimeoutMaximo.TotalSeconds} {(int)GestorSesiones.TimeoutMaximo.TotalSeconds}";

        // Lo que pone un programa delante del de verdad para anotar en 'registro' el límite de CPU con que lo lanzan.
        internal static string AnotarLimite(string registro) => $"while read -r a b c d e f; do [ \"$a $b $c\" != 'Max cpu time' ] || printf '%s %s\\n' \"$d\" \"$e\" >> '{registro}'; done < /proc/self/limits";

        // El blando y el duro del shell de la sesión.
        internal static async Task<string> LimiteDelShellAsync(HerramientasSsh herramientas, string destino)
        {
            ResultadoComando r = await herramientas.EjecutarAsync(destino, "ulimit -St; ulimit -Ht", esperarSegundos: 30).ComoComando();
            _ = r.CodigoSalida.Should().Be(0, r.Salida);
            return r.Salida.TrimEnd('\n').Replace('\n', ' ');
        }

        // ssh_write_file (nuevo y encima), ssh_replace_file_content, la colocación de ssh_upload_file (nuevo y encima) y
        // ssh_set_cwd, sobre dos archivos de 'directorio' que no existen, y detrás Errores que el guion da por su salida: lo que
        // escriba el cargador saldría en ellos. bandeja: con 'subida.txt' en su 'send'.
        internal static async Task<(List<string> Respuestas, List<string> Limites)> UsarAsync(HerramientasSsh herramientas, string destino, string directorio, bool isSudo)
        {
            string escrito = $"{directorio}/escrito.txt";
            string subido = $"{directorio}/subido.txt";
            List<string> respuestas = [];
            List<string> limites = [];
            await AnotarAsync(async () => (await herramientas.EscribirArchivoAsync(destino, escrito, "uno\ndos\n", sudo: isSudo)).ToString());
            await AnotarAsync(async () => (await herramientas.EscribirArchivoAsync(destino, escrito, "uno\ntres\n", overwrite: true, sudo: isSudo)).ToString());
            await AnotarAsync(async () => (await herramientas.ReemplazarContenidoArchivoAsync(destino, escrito, "tres", "cuatro", sudo: isSudo)).ToString());
            await AnotarAsync(() => SubirAsync(isEncima: false));
            await AnotarAsync(() => SubirAsync(isEncima: true));
            await AnotarAsync(async () => (await herramientas.FijarDirectorioAsync(destino, directorio)).ToString());
            await AnotarAsync(async () => (await herramientas.EscribirArchivoAsync(destino, escrito, "uno\n", sudo: isSudo)).ToString());
            await AnotarAsync(async () => (await herramientas.ReemplazarContenidoArchivoAsync(destino, $"{directorio}/no_esta.txt", "tres", "cuatro", sudo: isSudo)).ToString());
            await AnotarAsync(async () => (await herramientas.FijarDirectorioAsync(destino, $"{directorio}/no_esta")).ToString());
            return (respuestas, limites);

            // Un error también es una respuesta: se compara igual, y la prueba dice cuál.
            async Task AnotarAsync(Func<Task<string>> usar)
            {
                try
                {
                    respuestas.Add(await usar());
                }
                catch (NativeSshException e)
                {
                    respuestas.Add($"ERROR: {e.Message}");
                }

                limites.Add(await LimiteDelShellAsync(herramientas, destino));
            }

            async Task<string> SubirAsync(bool isEncima)
            {
                ResultadoComando r = await herramientas.SubirArchivoAsync(destino, NombreSubida, subido, isEncima, isSudo, esperarSegundos: 120).ComoComando();
                return $"{r.Estado} {r.CodigoSalida} {r.Salida} {r.Aviso}";
            }
        }

        // Las últimas respuestas de UsarAsync son errores, y las demás no.
        internal const int Errores = 3;

        // El archivo local que sube UsarAsync.
        internal const string NombreSubida = "subida.txt";
    }
}

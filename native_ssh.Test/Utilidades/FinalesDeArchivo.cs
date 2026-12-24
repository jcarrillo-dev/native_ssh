using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Utilidades
{
    // Cómo puede acabar un archivo, y las líneas que tiene para ssh_read_file: la última cuenta aunque no acabe en salto, sean
    // cuales sean sus bytes. Un log cortado por un apagón acaba en ceros, y '$(…)' del shell descarta los NUL: quien mire con él el
    // último byte lo ve vacío y toma esa línea por acabada.
    internal static partial class FinalesDeArchivo
    {
        private const string Cortada = "ULTIMA a medias\0\0\0\0\0\0\0\0";

        internal static IReadOnlyDictionary<string, (string Contenido, int Total)> Casos { get; } = new Dictionary<string, (string, int)>
        {
            ["1 línea y otra cortada en ceros"] = (Lineas(1) + Cortada, 2),
            ["1500 líneas y otra cortada en ceros"] = (Lineas(1500) + Cortada, 1501),
            ["1600 líneas y otra cortada en ceros"] = (Lineas(1600) + Cortada, 1601),
            ["ceros justo detrás de un salto"] = (Lineas(1600) + "\0\0\0\0", 1601),
            ["acaba en salto"] = (Lineas(1600), 1600),
            ["sin salto final"] = (Lineas(1600) + "ULTIMA", 1601),
            ["un cero delante del salto final"] = (Lineas(3) + "ULTIMA\0\n", 4),
            ["solo un cero"] = ("\0", 1),
            ["solo un salto"] = ("\n", 1),
            ["vacío"] = (string.Empty, 0),
        };

        private static string Lineas(int cuantas) => string.Concat(Enumerable.Range(1, cuantas).Select(i => $"linea {i:D4}\n"));

        // Quien sigue las páginas que da la herramienta hasta el total de la cabecera lee el archivo entero; y la última línea es la
        // del total, tanto pidiéndola por su número como con las últimas.
        internal static async Task ComprobarAsync(HerramientasSsh herramientas, string destino, string ruta, string caso)
        {
            (string contenido, int esperado) = Casos[caso];
            StringBuilder leido = new();
            (int Fin, int Total) cabecera;
            long inicio = 1;
            int vueltas = 0;
            do
            {
                cabecera = Separar(await herramientas.LeerArchivoAsync(destino, ruta, (int)inicio), out string pagina);
                _ = leido.Append(pagina);
                _ = cabecera.Total.Should().Be(esperado, "es el número de líneas de «{0}»", caso);
                inicio = cabecera.Fin < cabecera.Total ? PaginasPrueba.Avanza(inicio, cabecera.Fin + 1, ++vueltas) : inicio;
            }
            while (cabecera.Fin < cabecera.Total);
            _ = leido.ToString().Should().Be(contenido, "las páginas de «{0}» son el archivo entero", caso);
            if (esperado == 0)
                return;

            string ultima = contenido[(contenido.AsSpan(0, contenido.Length - 1).LastIndexOf('\n') + 1)..];
            string porSuNumero = await herramientas.LeerArchivoAsync(destino, ruta, esperado, esperado);
            string porElFinal = await herramientas.LeerArchivoAsync(destino, ruta, -1);
            _ = porSuNumero.Should().Be($"[Líneas {esperado}-{esperado} de {esperado}]\n{ultima}", "es la última línea de «{0}»", caso);
            _ = porElFinal.Should().Be(porSuNumero, "la última línea de «{0}» es la del total", caso);
        }

        // Un archivo de /proc dice que ocupa 0 bytes, y solo leyéndolo se sabe lo que tiene. El cmdline de un proceso acaba en un NUL y
        // no lleva ningún salto.
        internal static async Task ComprobarUnoDeProcAsync(HerramientasSsh herramientas, string destino)
        {
            string leido = await herramientas.LeerArchivoAsync(destino, "/proc/1/cmdline");
            _ = leido.Should().MatchRegex(@"\A\[Líneas 1-1 de 1\]\n[^\n]+\0\z");
        }

        private static (int Fin, int Total) Separar(string respuesta, out string contenido)
        {
            Match cabecera = Cabecera().Match(respuesta);
            _ = cabecera.Success.Should().BeTrue("la respuesta empieza por su cabecera: {0}", respuesta);
            contenido = respuesta[cabecera.Length..];
            return (int.Parse(cabecera.Groups[1].ValueSpan, CultureInfo.InvariantCulture), int.Parse(cabecera.Groups[2].ValueSpan, CultureInfo.InvariantCulture));
        }

        [GeneratedRegex(@"\A\[Líneas \d+-(\d+) de (\d+)\]\n")]
        private static partial Regex Cabecera();
    }
}

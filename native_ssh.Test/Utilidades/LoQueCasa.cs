using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace NativeSsh.Test.Utilidades
{
    // El oráculo de ssh_search: los archivos en los que un grep o un rg calla líneas que casan, y la comprobación de que cada línea que
    // casa sale en la respuesta o su archivo se nombra. Cuenta las líneas en los bytes que escribe la prueba, no con otro grep.
    internal static class LoQueCasa
    {
        public const string ModoLineas = "líneas";
        public const string ModoContexto = "contexto";
        public const string ModoContar = "contar";

        // Lo que dice la respuesta si no se acabó de buscar los binarios que casan.
        public const string PuedeHaberOtros = "archivos binarios que casan con el patrón y no se nombran";

        // Cada archivo, por su nombre. Los de bytes que no son UTF-8: exportaciones en ISO-8859-1 y un log en UTF-8 con un mensaje
        // cortado en mitad de un carácter. Los de NUL (escritos, no huecos: el grep de GNU reconoce un hueco sin leerlo): un tramo de
        // ceros lejos del principio, con coincidencias antes y después o solo después; un único NUL; y uno en las primeras líneas.
        public static readonly Dictionary<string, byte[]> ArchivosRaros = new()
        {
            ["solo.csv"] = Encoding.Latin1.GetBytes("id;nombre\n1;aguja;José\n2;otra;Ana\n"),
            ["primera.csv"] = Encoding.Latin1.GetBytes("1;aguja;José\n2;aguja;Ana\n3;aguja;Luis\n"),
            ["despues.csv"] = Encoding.Latin1.GetBytes("1;aguja;Ana\n2;aguja;José\n3;aguja;Luis\n"),
            ["otra_linea.csv"] = Encoding.Latin1.GetBytes("1;nada;José\n2;aguja;Ana\n3;aguja;Luis\n"),
            ["utf8.csv"] = Encoding.UTF8.GetBytes("1;aguja;José\n2;aguja;Ana\n"),
            ["cortado.log"] = [.. "aguja uno\naguja de Jos"u8, 0xC3, .. "\naguja tres\n"u8],
            ["apagon.log"] = [.. Relleno(1), .. "aguja uno\n"u8, .. Relleno(200), .. new byte[4096], .. "\naguja dos\naguja tres\n"u8],
            ["un_nul.log"] = [.. "aguja uno\n"u8, .. Relleno(200), 0, .. " cola\naguja dos\n"u8],
            ["detras.log"] = [.. Relleno(200), .. new byte[4096], .. "\naguja uno\naguja dos\n"u8],
            ["pronto.log"] = [.. "aguja uno\n"u8, .. new byte[4096], .. "\naguja dos\n"u8],
            ["ambos.log"] = [.. "aguja uno\naguja de Jos"u8, 0xE9, (byte)'\n', .. Relleno(200), 0, .. "\naguja dos\n"u8],
            ["limpio.log"] = [.. Relleno(1), .. "aguja uno\n"u8],
            ["nada.log"] = Relleno(1)
        };

        // rg escribe el aviso de que se paró en un NUL sin separarlo de la ruta siguiente: la primera línea de ese otro archivo sale con los dos
        // juntos por nombre, entre comillas y con el salto escapado.
        private const string AvisoDeRgPegado = @"(?:""[^\n]*: WARNING: stopped searching binary file after match [^\n]*\\n)?";

        // Un patrón literal y uno con '.', que no se busca igual en bytes que en caracteres. Los dos casan en las mismas líneas.
        public static readonly string[] PatronesAguja = ["aguja", "aguja."];

        // Líneas de log corrientes, sin el patrón.
        public static byte[] Relleno(int kib)
        {
            StringBuilder texto = new();
            for (int i = 0; texto.Length < kib * 1024; i++)
                _ = texto.Append(CultureInfo.InvariantCulture, $"2026-12-21 03:{i / 60 % 60:D2}:{i % 60:D2} app[17]: petición atendida sin novedad {i:D6}\n");
            return Encoding.UTF8.GetBytes(texto.ToString());
        }

        // De cada archivo: las líneas que casan salen todas, con su número y su texto (o su recuento) y, con contexto (de una línea), las de al
        // lado, lleven los bytes que lleven. Solo a uno con un NUL le pueden faltar, y
        // entonces la respuesta lo nombra (IsNombrado) o dice que no se acabó de buscar los binarios. Uno que no casa no sale ni se
        // menciona. Con 'isGrepParado' (grep se para al escribir un lote ya contado), a cualquiera le basta con que se le nombre.
        public static void ComprobarQueSaleOSeNombra(string respuesta, string patron, string modo, Dictionary<string, byte[]> archivos, bool isGrepParado = false)
        {
            string[] lineas = respuesta.Split('\n');
            bool isSinAcabar = respuesta.Contains(PuedeHaberOtros, StringComparison.Ordinal);
            bool isAlgunaCasa = false;
            foreach ((string ruta, byte[] datos) in archivos)
            {
                Dictionary<int, string> todas = Lineas(datos);
                Dictionary<int, string> casan = todas.Where(linea => linea.Value.Contains("aguja", StringComparison.Ordinal)).ToDictionary();
                Dictionary<int, string> salen = [];
                isAlgunaCasa |= casan.Count > 0;
                Regex suya = new("^" + AvisoDeRgPegado + Regex.Escape(ruta) + (modo == ModoContar ? ":(?<n>[0-9]+)$" : "\"?(?<s>[:-])(?<n>[0-9]+)[:-](?<t>.*)$"));
                int vistas = 0;
                bool isMencionado = false, isNombrado = false;
                foreach (string linea in lineas)
                    if (suya.Match(linea) is { Success: true } registro)
                    {
                        int numero = int.Parse(registro.Groups["n"].Value, CultureInfo.InvariantCulture);
                        if (modo == ModoContar)
                            vistas = numero;
                        else
                            salen[numero] = registro.Groups["t"].Value;
                        if (registro.Groups["s"].Value == ":")
                        {
                            vistas++;
                            _ = casan.Should().ContainKey(numero, $"{ruta}, «{patron}», {modo}: la línea {numero} sale como coincidencia").WhoseValue.Should().Be(registro.Groups["t"].Value);
                        }
                    }
                    else
                    {
                        isMencionado |= !linea.StartsWith("No se encontraron coincidencias", StringComparison.Ordinal) && linea.Contains(ruta, StringComparison.Ordinal);
                        isNombrado |= IsNombrado(linea, ruta);
                    }

                string caso = $"{ruta}, «{patron}», {modo}: casan {casan.Count} líneas y salen {vistas}. Respuesta:\n{respuesta}";
                if (casan.Count == 0)
                    _ = (vistas, isMencionado).Should().Be((0, false), caso);
                else if (!isGrepParado && !datos.Contains((byte)0))
                {
                    _ = vistas.Should().Be(casan.Count, caso);
                    if (modo == ModoContexto)
                        _ = salen.Should().BeEquivalentTo(todas.Where(linea => Enumerable.Range(linea.Key - 1, 3).Any(casan.ContainsKey)).ToDictionary(), caso);
                }
                else if (vistas != casan.Count && !isSinAcabar)
                    _ = isNombrado.Should().BeTrue(caso);
            }

            _ = isAlgunaCasa
                ? respuesta.Should().NotContain("No se encontraron coincidencias").And.NotStartWith("ERROR: ")
                : respuesta.Should().StartWith("No se encontraron coincidencias");
        }

        // Nombrar un archivo es decir que casa: en la lista de los que casan o con el aviso del motor («<ruta>: binary file matches»; el de rg de
        // que se paró en el NUL, que en un directorio puede salir pegado a la ruta siguiente). Que su ruta salga en otra línea no lo es:
        // «Ninguna línea que mostrar … en '<ruta>'», un error o un «Binary file <ruta> matches» de grep.
        private static bool IsNombrado(string linea, string ruta) =>
            linea.StartsWith($"{ruta}: binary file matches", StringComparison.Ordinal)
            || linea.Contains($"{ruta}: WARNING: stopped searching binary file after match", StringComparison.Ordinal)
            || (linea.Contains("con el patrón y pueden faltarle", StringComparison.Ordinal) && linea.Contains(ruta, StringComparison.Ordinal));

        // El número y el texto (como llega al cliente) de cada línea.
        private static Dictionary<int, string> Lineas(byte[] datos)
        {
            Dictionary<int, string> lineas = [];
            int numero = 0;
            ReadOnlySpan<byte> resto = datos;
            while (!resto.IsEmpty)
            {
                int salto = resto.IndexOf((byte)'\n');
                ReadOnlySpan<byte> linea = salto < 0 ? resto : resto[..salto];
                lineas.Add(++numero, Encoding.UTF8.GetString(linea));
                resto = salto < 0 ? [] : resto[(salto + 1)..];
            }

            return lineas;
        }
    }
}

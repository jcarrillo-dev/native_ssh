using System.Text;
using System.Text.RegularExpressions;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Utilidades.Falsos
{
    // Responde al script de ssh_stat (HerramientasSsh.ConstruirComandoMetadatos) como el real: la salida de cada ruta entre
    // sus marcas, con su código. En lo que da 'porRuta', «{DESTINO}» y «{SINDESTINO}» son las marcas de la petición que el
    // script pone delante del destino de un enlace o del error de su readlink (con su id, que un nombre no puede imitar). 'porRuta' da, para cada ruta del script (sin comillas: la pedida, el segundo argumento de
    // 'metadatos'; el primero es el operando, con './' delante si es relativa), lo que imprimiría 'metadatos' y su código. Los bytes van tal cual (Bytes): el falso pasaría a stderr las líneas que empiezan por "Error:".
    public static partial class MetadatosFalsos
    {
        [GeneratedRegex(@"printf '__NS_STAT_%s_INI_(\d+)__\\n' ([0-9a-f]{32}); metadatos '(?:[^']|'\\'')*' '((?:[^']|'\\'')*)' 2>&1")]
        private static partial Regex Llamada();

        public static bool IsScript(string script) => script.Contains("metadatos() {", StringComparison.Ordinal);

        public static RespuestaFalsa Responder(string script, Func<string, (string Salida, int Codigo)> porRuta)
        {
            StringBuilder salida = new();
            foreach (Match m in Llamada().Matches(script))
            {
                string indice = m.Groups[1].Value;
                string id = m.Groups[2].Value;
                string ruta = m.Groups[3].Value.Replace("'\\''", "'", StringComparison.Ordinal);
                (string texto, int codigo) = porRuta(ruta);
                texto = texto.Replace("{DESTINO}", $"__NS_STAT_{id}_DESTINO__", StringComparison.Ordinal).Replace("{SINDESTINO}", $"__NS_STAT_{id}_SINDESTINO__", StringComparison.Ordinal);
                _ = salida.Append("__NS_STAT_").Append(id).Append("_INI_").Append(indice).Append("__\n").Append(texto)
                    .Append("\n__NS_STAT_").Append(id).Append("_FIN_").Append(indice).Append("__ ").Append(codigo.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            }

            return new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Normal, Encoding.UTF8.GetBytes(salida.ToString()));
        }
    }
}

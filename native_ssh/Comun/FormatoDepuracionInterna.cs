using System.Globalization;
using System.Text;

namespace NativeSsh.Comun
{
    // La línea de la traza interna: '[DEBUG-INTERNAL] <Archivo.cs>:<línea> <Método> [p=<id> d=<destino>] <mensaje>' (el
    // corchete, solo en una petición: ContextoDepuracionInterna; un id de texto va entre comillas), con los saltos de línea y
    // los caracteres de control del mensaje y del contexto escapados (\n, \r, \t, \uXXXX, también LS y PS) y la barra
    // invertida doblada (\\, para que un '\n' literal del dato no se confunda con un salto escapado), así que un dato del
    // servidor o del cliente no parte ni imita una línea. Sin el salto final (lo pone el destino).
    internal static class FormatoDepuracionInterna
    {
        public static string Linea(string mensaje, string metodo, string archivo, int linea, string? contexto = null)
        {
            StringBuilder texto = new(DepuracionInterna.Prefijo.Length + mensaje.Length + (contexto?.Length ?? 0) + 64);
            _ = texto.Append(DepuracionInterna.Prefijo).Append(' ').Append(Path.GetFileName(archivo)).Append(':').Append(linea.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(metodo).Append(' ');
            if (contexto is not null)
                _ = Escapar(texto.Append('['), contexto).Append("] ");
            return Escapar(texto, mensaje).ToString();
        }

        private static StringBuilder Escapar(StringBuilder texto, string valor)
        {
            foreach (char c in valor)
                _ = c switch
                {
                    '\n' => texto.Append("\\n"),
                    '\r' => texto.Append("\\r"),
                    '\t' => texto.Append("\\t"),
                    '\\' => texto.Append("\\\\"),
                    _ when char.IsControl(c) || c is '\u2028' or '\u2029' => texto.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture)),
                    _ => texto.Append(c)
                };
            return texto;
        }
    }
}

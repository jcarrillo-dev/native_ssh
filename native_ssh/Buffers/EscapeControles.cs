using System.Globalization;
using System.Text;

namespace NativeSsh.Buffers
{
    // Los caracteres de control (categoría Cc: C0, DEL y C1) y los separadores de línea y de párrafo de Unicode de un texto ajeno
    // (del servidor, de una excepción), escapados como en una cadena JSON (\n, \r, \t, \uXXXX): no parte la línea en que va, no
    // la rehace en un terminal (un retorno de carro, una secuencia ANSI) ni imita otra. Es el escape del texto del servidor en
    // los errores de las herramientas (Escapar, por HerramientasSsh.EscaparTextoServidor) y el de cada línea de log
    // (EscaparLineaDeLog, por ProveedorLogsTapado): uno solo, con el mismo formato. Cuáles son lo dice CaracteresQuitados, el
    // mismo conjunto a través del que se busca un secreto al taparlo antes.
    // Un texto sin nada que cambiar sale igual, el mismo string. No tapa: quien lo llama tapa antes, con los secretos de su sesión
    // y los de todas las abiertas (FiltroTapado.TaparCon y sus hermanos; escapado, un secreto con un control o una comilla ya no es
    // ninguna de sus formas y nada lo reconocería, tampoco el log).
    internal static class EscapeControles
    {
        // El texto del servidor en un error. Con isCorchete, también ']' (\u005D), para que no cierre el '[Aviso: …]' que lo
        // contiene, salvo el que cierra la marca de un secreto tapado (TapadoSecretos.IsCierreDeMarca: la marca abre y cierra lo
        // suyo).
        internal static string Escapar(string texto, bool isCorchete = false)
        {
            int primero = PrimeroAEscapar(texto, isCorchete);
            if (primero < 0)
                return texto;

            StringBuilder escapado = new(texto.Length + 16);
            _ = escapado.Append(texto, 0, primero);
            for (int i = primero; i < texto.Length; i++)
                _ = IsAEscapar(texto, i, isCorchete) ? AnadirEscape(escapado, texto[i]) : escapado.Append(texto[i]);
            return escapado.ToString();
        }

        // Una línea de log, con el salto de línea de la plataforma (el único que la consola de .NET sangra en las líneas
        // siguientes de un mensaje): cada salto sale como ese, así que un '\n' suelto (en Windows, uno que no es parte de
        // '\r\n') pasa a ser el de la plataforma y su línea sale sangrada, como en Linux, sin imitar una línea de log; el
        // tabulador se queda; los demás controles se escapan, también un '\r' que no forme parte del salto de la plataforma (en
        // Linux, el de un CRLF).
        internal static string EscaparLineaDeLog(string texto, string saltoPlataforma)
        {
            int primero = PrimeroACambiarEnLog(texto, saltoPlataforma);
            if (primero < 0)
                return texto;

            StringBuilder linea = new(texto.Length + 16);
            _ = linea.Append(texto, 0, primero);
            int i = primero;
            while (i < texto.Length)
            {
                if (texto.AsSpan(i).StartsWith(saltoPlataforma, StringComparison.Ordinal))
                {
                    _ = linea.Append(saltoPlataforma);
                    i += saltoPlataforma.Length;
                    continue;
                }

                char c = texto[i];
                _ = c switch
                {
                    '\n' => linea.Append(saltoPlataforma),
                    '\t' => linea.Append(c),
                    _ when IsControlOSeparador(c) => AnadirEscape(linea, c),
                    _ => linea.Append(c)
                };
                i++;
            }

            return linea.ToString();
        }

        // La posición del primero que hay que escapar, o -1. Un texto limpio se reconoce con búsquedas vectorizadas (el de los
        // errores pasa por aquí con cada línea de ssh_search).
        private static int PrimeroAEscapar(string texto, bool isCorchete)
        {
            ReadOnlySpan<char> caracteres = texto;
            bool isLimpio = !caracteres.ContainsAny(CaracteresQuitados.QuitadosAlLimpiar) && (!isCorchete || !caracteres.Contains(']'));
            if (isLimpio)
                return -1;

            for (int i = 0; i < texto.Length; i++)
                if (IsAEscapar(texto, i, isCorchete))
                    return i;
            return -1;
        }

        // La posición del primero que cambia en una línea de log, o -1.
        private static int PrimeroACambiarEnLog(string texto, string saltoPlataforma)
        {
            int i = 0;
            while (i < texto.Length)
            {
                if (texto.AsSpan(i).StartsWith(saltoPlataforma, StringComparison.Ordinal))
                {
                    i += saltoPlataforma.Length;
                    continue;
                }

                if (texto[i] == '\n' || (texto[i] != '\t' && IsControlOSeparador(texto[i])))
                    return i;
                i++;
            }

            return -1;
        }

        private static bool IsAEscapar(string texto, int i, bool isCorchete) =>
            texto[i] == ']' ? isCorchete && !TapadoSecretos.IsCierreDeMarca(texto, i) : IsControlOSeparador(texto[i]);

        private static bool IsControlOSeparador(char c) => CaracteresQuitados.QuitadosAlLimpiar.Contains(c);

        private static StringBuilder AnadirEscape(StringBuilder destino, char c) => c switch
        {
            '\n' => destino.Append("\\n"),
            '\r' => destino.Append("\\r"),
            '\t' => destino.Append("\\t"),
            _ => destino.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture))
        };
    }
}

// Tarea de MSBuild (compilada en un ensamblado por el target NativeSshCompilarTareaGuia de native_ssh.csproj): genera el
// fuente C# con los temas de ssh_guide a partir de los archivos de skill/native-ssh/temas/*.md, que son también los temas
// de la skill. Así hay una sola fuente: la skill y ssh_guide no pueden divergir, y el binario no lee nada en tiempo de
// ejecución (ni recursos incrustados ni reflexión). No es parte de ningún proyecto: no está bajo la carpeta de ninguno.
//
// Cada archivo es un tema:
// - el nombre del tema es el del archivo sin '.md': minúsculas ASCII, dígitos y '-', empezando por una letra;
// - la primera línea es '# <resumen>': el resumen es la línea del tema en la lista de ssh_guide, no vacío y sin espacios
//   al principio ni al final;
// - el texto del tema es el archivo entero, en UTF-8 válido, sin BOM y con los saltos CRLF pasados a LF (un clon de
//   Windows con autocrlf da el mismo binario).
// Caracteres admitidos: '\n' y todo lo visible. Es un error del build cualquier otro carácter que no se ve o que cambia
// cómo se ve el texto, porque el modelo lo lee y una persona que revisa el archivo no: los de control (categoría Cc,
// también '\t', '\r' suelto, DEL y los C1 como NEL U+0085), los de formato (Cf: marcas de dirección como U+202E, espacios
// de anchura cero, U+FEFF dentro del texto, etiquetas U+E00xx) y los separadores de línea y de párrafo U+2028 y U+2029 (Zl,
// Zp). Los caracteres fuera del plano básico se miran por su punto de código, no por sus mitades.
// Los temas van ordenados por nombre (ordinal), sin rutas ni fechas: el fuente generado es el mismo en cualquier carpeta
// y sistema. Todo lo que no es ASCII imprimible se escribe con \uXXXX, así que el fuente generado es ASCII puro. Solo se
// reescribe si cambia, para no forzar la recompilación.
// Escrita con las reglas de MSBuild (sin las del proyecto, que no se aplican aquí).

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

public sealed class NativeSshGenerarTemasGuia : Task
{
    [Required]
    public ITaskItem[] Temas { get; set; } = Array.Empty<ITaskItem>();

    [Required]
    public string Salida { get; set; } = "";

    public override bool Execute()
    {
        if (Temas.Length == 0)
        {
            Log.LogError(null, "NSGUIA", null, null, 0, 0, 0, 0, "No hay ningún tema de ssh_guide (skill/native-ssh/temas/*.md).");
            return false;
        }

        UTF8Encoding utf8Estricto = new UTF8Encoding(false, true);
        List<KeyValuePair<string, string>> temas = new List<KeyValuePair<string, string>>();
        HashSet<string> nombres = new HashSet<string>(StringComparer.Ordinal);
        foreach (ITaskItem tema in Temas)
        {
            string ruta = tema.GetMetadata("FullPath");
            string nombre = tema.GetMetadata("Filename");
            if (!IsNombreValido(nombre))
            {
                Log.LogError(null, "NSGUIA", null, ruta, 0, 0, 0, 0, "Nombre de tema no válido: '{0}' (minúsculas ASCII, dígitos y '-', empezando por una letra).", nombre);
                continue;
            }

            if (!nombres.Add(nombre))
            {
                Log.LogError(null, "NSGUIA", null, ruta, 0, 0, 0, 0, "Tema repetido: '{0}'.", nombre);
                continue;
            }

            string texto;
            try
            {
                byte[] bytes = File.ReadAllBytes(ruta);
                int inicio = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
                texto = utf8Estricto.GetString(bytes, inicio, bytes.Length - inicio).Replace("\r\n", "\n");
            }
            catch (Exception excepcion) when (excepcion is IOException || excepcion is UnauthorizedAccessException || excepcion is DecoderFallbackException)
            {
                Log.LogError(null, "NSGUIA", null, ruta, 0, 0, 0, 0, "No se pudo leer el tema como UTF-8: {0}", excepcion.Message);
                continue;
            }

            if (PrimerInvisible(texto) is int punto)
                // El punto de código se formatea aquí: con un '{1:X4}' en el mensaje, el build mostraba «U+13» para U+000D
                // (medido en la revisión): el formato no llegaba a aplicarse.
                Log.LogError(null, "NSGUIA", null, ruta, 0, 0, 0, 0, "El tema '{0}' lleva un carácter invisible o de control (U+{1}): solo se admiten '\\n' y caracteres visibles.", nombre, punto.ToString("X4", CultureInfo.InvariantCulture));

            int finLinea = texto.IndexOf('\n');
            if (!texto.StartsWith("# ", StringComparison.Ordinal) || finLinea < 0 || finLinea == texto.Length - 1)
                Log.LogError(null, "NSGUIA", null, ruta, 0, 0, 0, 0, "La primera línea del tema '{0}' debe ser '# <resumen>' y seguir más texto.", nombre);
            else
            {
                string resumen = texto.Substring(2, finLinea - 2);
                if (resumen.Trim().Length == 0 || resumen.Trim().Length != resumen.Length)
                    Log.LogError(null, "NSGUIA", null, ruta, 0, 0, 0, 0, "El resumen del tema '{0}' (la primera línea, tras '# ') está vacío o lleva espacios al principio o al final.", nombre);
            }

            temas.Add(new KeyValuePair<string, string>(nombre, texto));
        }

        if (Log.HasLoggedErrors)
            return false;

        temas.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

        StringBuilder fuente = new StringBuilder();
        fuente.Append("// <auto-generated/>\n");
        fuente.Append("// Generado al compilar por msbuild/GenerarTemasGuia.cs a partir de skill/native-ssh/temas/*.md. No se edita a mano.\n");
        fuente.Append("namespace NativeSsh.Herramientas.Guide\n{\n    internal static partial class TemasGuia\n    {\n");
        fuente.Append("        internal static readonly TemaGuia[] Todos =\n        [\n");
        foreach (KeyValuePair<string, string> tema in temas)
        {
            string resumen = tema.Value.Substring(2, tema.Value.IndexOf('\n') - 2);
            fuente.Append("            new(");
            Literal(fuente, tema.Key);
            fuente.Append(", ");
            Literal(fuente, resumen);
            fuente.Append(", ");
            Literal(fuente, tema.Value);
            fuente.Append("),\n");
        }

        fuente.Append("        ];\n    }\n}\n");

        string generado = fuente.ToString();
        try
        {
            if (File.Exists(Salida) && string.Equals(File.ReadAllText(Salida, Encoding.ASCII), generado, StringComparison.Ordinal))
                return true;

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(Salida))!);
            File.WriteAllText(Salida, generado, Encoding.ASCII);
        }
        catch (Exception excepcion) when (excepcion is IOException || excepcion is UnauthorizedAccessException)
        {
            Log.LogError(null, "NSGUIA", null, Salida, 0, 0, 0, 0, "No se pudo escribir el fuente de los temas: {0}", excepcion.Message);
        }

        return !Log.HasLoggedErrors;
    }

    // El primer punto de código no admitido (ver la cabecera), o null.
    private static int? PrimerInvisible(string texto)
    {
        for (int i = 0; i < texto.Length; i += char.IsSurrogatePair(texto, i) ? 2 : 1)
        {
            if (texto[i] == '\n')
                continue;
            UnicodeCategory categoria = CharUnicodeInfo.GetUnicodeCategory(texto, i);
            if (categoria == UnicodeCategory.Control || categoria == UnicodeCategory.Format || categoria == UnicodeCategory.LineSeparator || categoria == UnicodeCategory.ParagraphSeparator)
                return char.ConvertToUtf32(texto, i);
        }

        return null;
    }

    private static bool IsNombreValido(string nombre)
    {
        if (nombre.Length == 0 || nombre[0] < 'a' || nombre[0] > 'z' || nombre[nombre.Length - 1] == '-')
            return false;
        foreach (char caracter in nombre)
            if (!(caracter >= 'a' && caracter <= 'z' || caracter >= '0' && caracter <= '9' || caracter == '-'))
                return false;
        return true;
    }

    // Literal de C# entre comillas, en ASCII puro.
    private static void Literal(StringBuilder fuente, string texto)
    {
        fuente.Append('"');
        foreach (char caracter in texto)
            if (caracter == '"')
                fuente.Append("\\\"");
            else if (caracter == '\\')
                fuente.Append("\\\\");
            else if (caracter == '\n')
                fuente.Append("\\n");
            else if (caracter >= ' ' && caracter < '\u007F')
                fuente.Append(caracter);
            else
                fuente.Append("\\u").Append(((int)caracter).ToString("X4", CultureInfo.InvariantCulture));
        fuente.Append('"');
    }
}

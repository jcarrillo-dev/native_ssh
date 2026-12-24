using System.Globalization;
using System.Text;
using System.Text.Json;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // Segunda capa frente al sudo del anfitrión, detrás del confinamiento de los sshd de las pruebas (SshdConfinados): el
    // binario NativeSsh que las pruebas lanzan como subproceso (por stdio o por HTTP) no lleva el arnés de programas
    // (ArnesProgramas vive en el proceso de las pruebas), y un mensaje que pida un programa privilegiado no se escribe, salvo
    // que el cliente se creara para un contenedor (isServidorAjeno), donde el programa es el del contenedor. Mira el mensaje
    // dos veces: el texto tal cual va a salir, con los escapes de JSON deshechos (vale para los mensajes mal formados que
    // algunas pruebas mandan a propósito, que el servidor puede leer igual), y, si es JSON, cada nombre y cada cadena por
    // separado; las claves son las del JSON leído, no un "sudo": del texto. Es una lista de grafías: lo que no está en ella (un
    // programa que no se nombra, una orden partida o construida por el shell, como «s''udo», «LANG=C su», «env -i su»,
    // «$(printf s)u» o «x=su; $x») no lo ve, ni un "sudo": false dentro de un valor de un mensaje que no es JSON; eso lo para
    // el confinamiento, no esta guarda, que no es un analizador de shell.
    internal static class GuardaSudoBinario
    {
        // Privilegiados que se paran nombrados como palabra en cualquier sitio.
        private static readonly string[] Privilegiados = ["sudo", "sudoedit", "pkexec", "doas", "run0"];

        // Los que llevan un guion en el nombre (las palabras de la guarda lo parten): se paran nombrados enteros, sin una letra,
        // cifra, '_' ni '-' pegados.
        private static readonly string[] PrivilegiadosConGuion = ["systemd-run"];

        // Órdenes que lanzan la que va detrás: «exec su», «env su», «command su», «if su»…
        private static readonly string[] Lanzadores = ["exec", "env", "command", "builtin", "nohup", "time", "nice", "setsid", "stdbuf", "timeout", "xargs", "eval", "then", "do", "else", "if", "elif", "while", "until", "coproc"];

        internal static void Exigir(ReadOnlySpan<char> mensaje, bool isServidorAjeno)
        {
            if (isServidorAjeno)
                return;

            if (Motivo(mensaje) is { } motivo)
                throw new InvalidOperationException($"Arnés de pruebas cerrado: el mensaje para el binario NativeSsh {motivo}, y ese subproceso corre sin stubs contra un shell de esta máquina: lanzaría el programa real. No se ha enviado. Solo un cliente creado para un contenedor (isServidorAjeno) puede pedirlo.");
        }

        internal static string? Motivo(ReadOnlySpan<char> mensaje)
        {
            if (MotivoEnTexto(DeshacerEscapes(mensaje), isTextoCrudo: true) is { } enTexto)
                return enTexto;

            // JsonDocument y no JsonNode: los mensajes hostiles de las pruebas (un nombre repetido en un objeto, un sustituto
            // suelto) tienen que pasar por la guarda tal cual; JsonObject no admite nombres repetidos.
            JsonDocument documento;
            try
            {
                documento = JsonDocument.Parse(mensaje.ToString());
            }
            catch (JsonException ex)
            {
                // Flujo normal: un mensaje mal formado a propósito; ya se miró su texto con los escapes deshechos.
                NativeSsh.Comun.DepuracionInterna.Escribir($"guarda de sudo: mensaje que no es JSON ({ex.Message})");
                return null;
            }

            using (documento)
                return MotivoEnElemento(documento.RootElement);
        }

        // Cada nombre y cada cadena de un JSON ya leído (sin escapes): un argumento "sudo" (en cualquier caja) que no sea false,
        // y lo que MotivoEnTexto vea en cada cadena, cuyo principio es posición de orden. Las claves son las del JSON leído: en
        // una cadena no hay ninguna, así que un "sudo": dentro de un valor nombra sudo.
        private static string? MotivoEnElemento(JsonElement elemento)
        {
            switch (elemento.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (JsonProperty propiedad in elemento.EnumerateObject())
                    {
                        string nombre = Nombre(propiedad);
                        // El argumento sudo: solo vale false (su nombre no cuenta como nombrar el programa).
                        if (nombre.Equals("sudo", StringComparison.OrdinalIgnoreCase))
                        {
                            if (propiedad.Value.ValueKind != JsonValueKind.False)
                                return "lleva el argumento sudo con un valor que no es false";
                            continue;
                        }

                        if (MotivoEnTexto(nombre, isTextoCrudo: false) is { } enNombre)
                            return enNombre;
                        if (MotivoEnElemento(propiedad.Value) is { } enValor)
                            return enValor;
                    }

                    return null;
                case JsonValueKind.Array:
                    foreach (JsonElement hijo in elemento.EnumerateArray())
                        if (MotivoEnElemento(hijo) is { } enHijo)
                            return enHijo;
                    return null;
                case JsonValueKind.String:
                    return MotivoEnTexto(Texto(elemento), isTextoCrudo: false);
                case JsonValueKind.Undefined:
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                case JsonValueKind.Null:
                default:
                    return null;
            }
        }

        // La cadena de un elemento; si no es UTF-16 válido (un sustituto suelto, que GetString no admite), su texto crudo con
        // los escapes deshechos por la guarda, que no lo rechaza.
        private static string Texto(JsonElement cadena)
        {
            try
            {
                return cadena.GetString() ?? string.Empty;
            }
            catch (InvalidOperationException)
            {
                return DeshacerEscapes(cadena.GetRawText());
            }
        }

        // El nombre de una propiedad; si no es UTF-16 válido (JsonProperty.Name también lanza con un sustituto suelto), vacío:
        // no es «sudo», y lo que nombre ya lo vio la mirada al texto entero con los escapes deshechos, al principio.
        private static string Nombre(JsonProperty propiedad)
        {
            try
            {
                return propiedad.Name;
            }
            catch (InvalidOperationException)
            {
                return string.Empty;
            }
        }

        // En un texto: un privilegiado nombrado como palabra, o entero si lleva guion; 'su' en posición de orden (el principio
        // del texto, que en una cadena es el principio de una orden, lo es). En el mensaje entero (isTextoCrudo), que lleva las
        // claves del JSON en el texto, además la clave "sudo" con un valor que no es false, y un "sudo" seguido de ':' se toma
        // por esa clave y no por el programa. En una cadena ya leída no hay claves: ese "sudo" nombra el programa.
        private static string? MotivoEnTexto(string texto, bool isTextoCrudo)
        {
            int desde = 0;
            while (isTextoCrudo && desde < texto.Length && texto.IndexOf("\"sudo\"", desde, StringComparison.OrdinalIgnoreCase) is >= 0 and int en)
            {
                int fin = en + 6;
                ReadOnlySpan<char> tras = texto.AsSpan(fin).TrimStart();
                if (tras.StartsWith(":", StringComparison.Ordinal) && !tras[1..].TrimStart().StartsWith("false", StringComparison.Ordinal))
                    return "lleva el argumento sudo con un valor que no es false";
                desde = fin;
            }

            foreach (string programa in PrivilegiadosConGuion)
                for (int en = texto.IndexOf(programa, StringComparison.OrdinalIgnoreCase); en >= 0; en = texto.IndexOf(programa, en + 1, StringComparison.OrdinalIgnoreCase))
                    if ((en == 0 || !IsDeNombre(texto[en - 1])) && (en + programa.Length == texto.Length || !IsDeNombre(texto[en + programa.Length])))
                        return $"nombra {programa}";

            foreach ((int inicio, int fin) in Palabras(texto))
            {
                string palabra = texto[inicio..fin];
                bool isClaveSudo = isTextoCrudo && palabra.Equals("sudo", StringComparison.OrdinalIgnoreCase) && inicio > 0 && texto[inicio - 1] == '"' && fin < texto.Length && texto[fin] == '"' && texto.AsSpan(fin + 1).TrimStart().StartsWith(":", StringComparison.Ordinal);
                foreach (string programa in Privilegiados)
                    if (palabra.Equals(programa, StringComparison.OrdinalIgnoreCase) && !isClaveSudo)
                        return $"nombra {programa}";

                if (palabra == "su" && (IsEnPosicionDeOrden(texto, inicio) || IsEntreComillasSimples(texto, inicio, fin)) && IsFinDeOrden(texto, fin))
                    return "lanza su";
            }

            return null;
        }

        // Las palabras del texto: tramos de letras, cifras y '_' (como las ve la guarda: «sudoku» no es «sudo»).
        private static IEnumerable<(int Inicio, int Fin)> Palabras(string texto)
        {
            int i = 0;
            while (i < texto.Length)
            {
                if (!IsDePalabra(texto[i]))
                {
                    i++;
                    continue;
                }

                int inicio = i;
                while (i < texto.Length && IsDePalabra(texto[i]))
                    i++;
                yield return (inicio, i);
            }
        }

        // Donde un shell toma una palabra por orden: al principio del texto (o tras blancos), tras un separador de
        // órdenes (';', '&', '|', '(', ')', '{', '`', un salto de línea), tras «$(», tras una comilla de JSON, como nombre de una
        // ruta ('/bin/su', './su') o tras una orden que lanza otra (exec, env, command, if, while…).
        private static bool IsEnPosicionDeOrden(string texto, int inicio)
        {
            if (inicio > 0 && texto[inicio - 1] == '/')
                return true;

            int j = inicio - 1;
            while (j >= 0 && texto[j] is ' ' or '\t')
                j--;
            if (j < 0)
                return true;

            if (texto[j] is ';' or '&' or '|' or '(' or ')' or '{' or '`' or '\n' or '\r' or '"' or '!')
                return true;

            // Una orden que lanza otra, a su vez en cualquier sitio: «exec su», «sudo -u x env su».
            int finPrevia = j + 1;
            while (j >= 0 && IsDePalabra(texto[j]))
                j--;
            string previa = texto[(j + 1)..finPrevia];
            return Array.Exists(Lanzadores, l => l.Equals(previa, StringComparison.Ordinal));
        }

        // La palabra entera entre comillas simples ('su'), con la comilla que la abre en posición de orden: «'su' -». La comilla
        // simple no separa órdenes: en «echo 'su casa'» no hay ninguna.
        private static bool IsEntreComillasSimples(string texto, int inicio, int fin) =>
            inicio > 0 && texto[inicio - 1] == '\'' && fin < texto.Length && texto[fin] == '\'' && IsEnPosicionDeOrden(texto, inicio - 1);

        // Tras 'su' en posición de orden: el final, un blanco, un salto, una comilla, un separador o una redirección.
        private static bool IsFinDeOrden(string texto, int fin) =>
            fin == texto.Length || texto[fin] is ' ' or '\t' or '\n' or '\r' or '"' or '\'' or ';' or '&' or '|' or ')' or '`' or '}' or '<' or '>';

        // El texto con los escapes de JSON deshechos (\uXXXX, \n, \r, \t, \b, \f, \/, \\ y \"); lo que no es un escape válido
        // se deja como está.
        private static string DeshacerEscapes(ReadOnlySpan<char> mensaje)
        {
            StringBuilder texto = new(mensaje.Length);
            for (int i = 0; i < mensaje.Length; i++)
            {
                char c = mensaje[i];
                if (c != '\\' || i + 1 >= mensaje.Length)
                {
                    _ = texto.Append(c);
                    continue;
                }

                char siguiente = mensaje[i + 1];
                if (siguiente == 'u' && i + 5 < mensaje.Length && int.TryParse(mensaje[(i + 2)..(i + 6)], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int codigo))
                {
                    _ = texto.Append((char)codigo);
                    i += 5;
                    continue;
                }

                char? simple = siguiente switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    'b' => '\b',
                    'f' => '\f',
                    '/' => '/',
                    '\\' => '\\',
                    '"' => '"',
                    _ => null
                };
                if (simple is { } valor)
                {
                    _ = texto.Append(valor);
                    i++;
                }
                else
                    _ = texto.Append(c);
            }

            return texto.ToString();
        }

        private static bool IsDePalabra(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

        private static bool IsDeNombre(char c) => IsDePalabra(c) || c == '-';
    }
}

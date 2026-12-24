using System.Linq;
using System.Text;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Las órdenes que el shell de la sesión busca por su nombre en lo que C# le manda a analizar y ejecutar: las que una
    // función con ese nombre (una que exporte el perfil, BASH_FUNC_*) sustituiría. Las que van tras 'command' o 'builtin', por
    // una ruta o desde una expansión no se buscan como funciones; lo que va entre comillas simples es dato (el script de un
    // proceso limpio), salvo el argumento de 'eval', que el shell analiza. En modo POSIX (tras una asignación a
    // POSIXLY_CORRECT, hasta su 'unset') las órdenes especiales van antes que una función con su nombre: no cuentan. Lo justo de
    // bash para las líneas de la apertura y de la cola: listas, subshells, '{ }', 'if', 'for', 'case', '[[ ]]', '(( ))',
    // asignaciones, redirecciones y sustituciones.
    internal static class OrdenesDelShell
    {
        private static readonly HashSet<string> Reservadas = ["if", "then", "else", "elif", "fi", "for", "while", "until", "do", "done", "case", "esac", "in", "function", "select", "time", "{", "}", "!", "coproc"];

        private static readonly HashSet<string> Especiales = ["break", ":", ".", "continue", "eval", "exec", "exit", "export", "readonly", "return", "set", "shift", "times", "trap", "unset"];

        // excluido: el texto del cliente (el argumento de "eval" que es exactamente él), que no es del protocolo.
        // isPosix: el texto empieza en modo POSIX (lo dejó así una línea anterior).
        internal static SortedSet<string> Buscadas(string texto, string? excluido = null, bool isPosix = false)
        {
            SortedSet<string> nombres = new(StringComparer.Ordinal);
            new Analizador(texto, nombres, excluido).Lista(isPosix);
            return nombres;
        }

        private sealed class Analizador(string texto, SortedSet<string> nombres, string? excluido)
        {
            private int _i;

            private bool IsFin => _i >= texto.Length;

            private bool Empieza(string prefijo) => string.CompareOrdinal(texto, _i, prefijo, 0, prefijo.Length) == 0;

            // Hasta el final o hasta el ')' que cierra el subshell en que se entró (que deja sin consumir).
            public void Lista(bool isPosix)
            {
                bool isComando = true;
                bool isPatron = false;
                while (!IsFin)
                {
                    char c = texto[_i];
                    if (c is ' ' or '\t')
                    {
                        _i++;
                        continue;
                    }

                    if (c == '\\' && _i + 1 < texto.Length && texto[_i + 1] == '\n')
                    {
                        _i += 2;
                        continue;
                    }

                    if (isPatron && !(c is '\n' or ';'))
                    {
                        // Un patrón de 'case' (hasta su ')') o el 'esac' que cierra.
                        if (Empieza("esac") && (_i + 4 >= texto.Length || texto[_i + 4] is ' ' or ';' or '\n' or ')'))
                        {
                            _i += 4;
                            isPatron = false;
                            isComando = false;
                            continue;
                        }

                        SaltarHasta(')');
                        _i++;
                        isPatron = false;
                        isComando = true;
                        continue;
                    }

                    if (Empieza(";;"))
                    {
                        _i += 2;
                        isPatron = true;
                        continue;
                    }

                    if (c is '\n' or ';')
                    {
                        _i++;
                        isComando = true;
                        continue;
                    }

                    if (Empieza("&&") || Empieza("||"))
                    {
                        _i += 2;
                        isComando = true;
                        continue;
                    }

                    if (c is '|' or '&')
                    {
                        _i++;
                        isComando = true;
                        continue;
                    }

                    if (c == '#')
                    {
                        while (!IsFin && texto[_i] != '\n')
                            _i++;
                        continue;
                    }

                    if (c == ')')
                        return;

                    if (isComando && Empieza("(("))
                    {
                        _i += 2;
                        SaltarHasta("))");
                        _i += 2;
                        isComando = false;
                        continue;
                    }

                    if (c == '(')
                    {
                        _i++;
                        Lista(isPosix);
                        if (IsFin)
                            throw new FormatException("subshell sin cerrar");
                        _i++;
                        isComando = false;
                        continue;
                    }

                    if (IsInicioRedireccion())
                    {
                        SaltarRedireccion();
                        continue;
                    }

                    if (isComando && Empieza("[[") && _i + 2 < texto.Length && texto[_i + 2] is ' ')
                    {
                        SaltarCondicion();
                        isComando = false;
                        continue;
                    }

                    (string crudo, string? literal) = LeerPalabra();
                    if (!isComando)
                        continue;

                    // 'nombre() { … }': una definición de función; su nombre no es una orden y su cuerpo empieza otra.
                    if (Empieza("()"))
                    {
                        _i += 2;
                        continue;
                    }

                    if (Reservadas.Contains(crudo))
                    {
                        if (crudo == "for")
                            SaltarPalabrasHastaSeparador();
                        else if (crudo == "case")
                        {
                            _ = SaltarBlancosYLeer();
                            _ = SaltarBlancosYLeer();
                            isPatron = true;
                        }

                        isComando = crudo is not ("fi" or "done" or "esac" or "}");
                        continue;
                    }

                    int igual = crudo.IndexOf('=', StringComparison.Ordinal);
                    if (igual > 0 && IsNombre(crudo[..igual]))
                    {
                        if (crudo[..igual] == "POSIXLY_CORRECT")
                            isPosix = true;
                        continue;
                    }

                    isComando = false;
                    if (literal is null || literal.Contains('/', StringComparison.Ordinal))
                        continue;
                    if (!(isPosix && Especiales.Contains(literal)))
                        _ = nombres.Add(literal);

                    string orden = literal;
                    if (orden is "command" or "builtin")
                    {
                        // Lo que va detrás no se busca como función; si es 'eval', su argumento sí se analiza.
                        string? siguiente;
                        do
                            siguiente = SaltarBlancosYLeer()?.Literal;
                        while (siguiente is { } s && s.StartsWith('-'));
                        if (siguiente != "eval")
                            continue;
                        orden = "eval";
                    }

                    if (orden == "eval")
                        AnalizarArgumentosDeEval(isPosix);
                    else if (orden == "unset")
                        isPosix &= !RestoDeLaOrdenNombra("POSIXLY_CORRECT");
                }
            }

            private static bool IsNombre(string texto) => texto.Length > 0 && (char.IsAsciiLetter(texto[0]) || texto[0] == '_') && texto.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

            private void AnalizarArgumentosDeEval(bool isPosix)
            {
                while (SaltarBlancosYLeer() is { } argumento)
                    if (argumento.Literal is { } l && l != excluido)
                        new Analizador(l, nombres, excluido).Lista(isPosix);
            }

            // Sin consumirlo: si alguna palabra de lo que queda de la orden simple es 'nombre'.
            private bool RestoDeLaOrdenNombra(string nombre)
            {
                int guardado = _i;
                bool isNombrada = false;
                while (SaltarBlancosYLeer() is { } palabra)
                    isNombrada |= palabra.Literal == nombre;
                _i = guardado;
                return isNombrada;
            }

            // La siguiente palabra de la misma orden simple, o null al llegar a un operador o al final.
            private (string Crudo, string? Literal)? SaltarBlancosYLeer()
            {
                while (!IsFin && texto[_i] is ' ' or '\t')
                    _i++;
                while (!IsFin && IsInicioRedireccion())
                {
                    SaltarRedireccion();
                    while (!IsFin && texto[_i] is ' ' or '\t')
                        _i++;
                }

                return IsFin || texto[_i] is '\n' or ';' or '&' or '|' or '(' or ')' or '#' ? null : LeerPalabra();
            }

            private void SaltarPalabrasHastaSeparador()
            {
                while (SaltarBlancosYLeer() is not null)
                {
                }
            }

            private bool IsInicioRedireccion()
            {
                int j = _i;
                while (j < texto.Length && char.IsAsciiDigit(texto[j]))
                    j++;
                return j < texto.Length && texto[j] is '<' or '>' && !(j + 1 < texto.Length && texto[j + 1] == '(');
            }

            private void SaltarRedireccion()
            {
                while (char.IsAsciiDigit(texto[_i]))
                    _i++;
                while (!IsFin && texto[_i] is '<' or '>' or '&')
                    _i++;
                while (!IsFin && texto[_i] is ' ' or '\t')
                    _i++;
                _ = LeerPalabra();
            }

            // '[[ … ]]': nada de dentro es una orden (salvo sustituciones, que se analizan).
            private void SaltarCondicion()
            {
                _i += 2;
                while (!IsFin)
                {
                    if (texto[_i] is ' ' or '\t' or '(' or ')' or '|' or '&' or '<' or '>' or '!')
                    {
                        _i++;
                        continue;
                    }

                    if (Empieza("]]") && (_i + 2 >= texto.Length || texto[_i + 2] is ' ' or ';' or '\n' or ')'))
                    {
                        _i += 2;
                        return;
                    }

                    _ = LeerPalabra();
                }

                throw new FormatException("'[[' sin cerrar");
            }

            // Hasta 'fin' (sin consumirlo), saltando comillas y sustituciones.
            private void SaltarHasta(string fin)
            {
                while (!IsFin && !Empieza(fin))
                {
                    char c = texto[_i];
                    if (c == '\'')
                        _i = texto.IndexOf('\'', _i + 1) + 1;
                    else if (c == '"')
                        _ = LeerDobles(new StringBuilder());
                    else if (c == '\\')
                        _i += 2;
                    else if (Empieza("$("))
                        Sustitucion();
                    else
                        _i++;
                    if (_i <= 0)
                        throw new FormatException("comilla sin cerrar");
                }

                if (IsFin)
                    throw new FormatException($"falta '{fin}'");
            }

            private void SaltarHasta(char fin) => SaltarHasta(fin.ToString());

            // Una palabra: su texto crudo y, si no lleva expansiones, su valor (sin comillas). Las sustituciones de dentro se
            // analizan.
            private (string Crudo, string? Literal) LeerPalabra()
            {
                int inicio = _i;
                StringBuilder valor = new();
                bool isLiteral = true;
                while (!IsFin && texto[_i] is not (' ' or '\t' or '\n' or ';' or '&' or '|' or '(' or ')' or '<' or '>'))
                {
                    char c = texto[_i];
                    if (c == '\'')
                    {
                        int fin = texto.IndexOf('\'', _i + 1);
                        if (fin < 0)
                            throw new FormatException("comilla simple sin cerrar");
                        _ = valor.Append(texto, _i + 1, fin - _i - 1);
                        _i = fin + 1;
                    }
                    else if (c == '"')
                        isLiteral &= LeerDobles(valor);
                    else if (c == '\\' && _i + 1 < texto.Length)
                    {
                        _ = valor.Append(texto[_i + 1]);
                        _i += 2;
                    }
                    else if (c == '$' && _i + 1 < texto.Length && texto[_i + 1] == '(')
                    {
                        Sustitucion();
                        isLiteral = false;
                    }
                    else if (c == '$' && _i + 1 < texto.Length && texto[_i + 1] == '{')
                    {
                        SaltarLlaves();
                        isLiteral = false;
                    }
                    else if (c == '$' && _i + 1 < texto.Length && (char.IsAsciiLetterOrDigit(texto[_i + 1]) || texto[_i + 1] is '_' or '?' or '$' or '#' or '@' or '*' or '!' or '-'))
                    {
                        SaltarVariable();
                        isLiteral = false;
                    }
                    else
                    {
                        _ = valor.Append(c);
                        _i++;
                    }
                }

                // '[[' pegado a un '(' no ocurre; un '(' tras '=' es una asignación de array: hasta su ')'.
                if (!IsFin && texto[_i] == '(' && _i > inicio && texto[_i - 1] == '=')
                {
                    _i++;
                    SaltarHasta(')');
                    _i++;
                    isLiteral = false;
                }

                return (texto[inicio.._i], isLiteral ? valor.ToString() : null);
            }

            // "…": añade el valor a 'valor'; false si lleva expansiones.
            private bool LeerDobles(StringBuilder valor)
            {
                _i++;
                bool isLiteral = true;
                while (true)
                {
                    if (IsFin)
                        throw new FormatException("comilla doble sin cerrar");
                    char c = texto[_i];
                    if (c == '"')
                    {
                        _i++;
                        return isLiteral;
                    }

                    if (c == '\\' && _i + 1 < texto.Length)
                    {
                        char siguiente = texto[_i + 1];
                        if (siguiente is not ('"' or '\\' or '$' or '`'))
                            _ = valor.Append(c);
                        _ = valor.Append(siguiente);
                        _i += 2;
                        continue;
                    }

                    if (Empieza("$("))
                    {
                        Sustitucion();
                        isLiteral = false;
                        continue;
                    }

                    if (Empieza("${"))
                    {
                        SaltarLlaves();
                        isLiteral = false;
                        continue;
                    }

                    if (c == '$' && _i + 1 < texto.Length && (char.IsAsciiLetterOrDigit(texto[_i + 1]) || texto[_i + 1] is '_' or '?' or '$' or '#' or '@' or '*' or '!' or '-'))
                    {
                        SaltarVariable();
                        isLiteral = false;
                        continue;
                    }

                    _ = valor.Append(c);
                    _i++;
                }
            }

            // '$nombre' o '$?', '$$', '$1'…
            private void SaltarVariable()
            {
                _i++;
                if (char.IsAsciiLetter(texto[_i]) || texto[_i] == '_')
                    while (!IsFin && (char.IsAsciiLetterOrDigit(texto[_i]) || texto[_i] == '_'))
                        _i++;
                else
                    _i++;
            }

            private void SaltarLlaves()
            {
                _i += 2;
                int nivel = 1;
                while (!IsFin && nivel > 0)
                {
                    char c = texto[_i];
                    if (c == '\'')
                        _i = texto.IndexOf('\'', _i + 1) + 1;
                    else if (c == '"')
                        _ = LeerDobles(new StringBuilder());
                    else if (c == '\\')
                        _i += 2;
                    else
                    {
                        nivel += c == '{' ? 1 : c == '}' ? -1 : 0;
                        _i++;
                    }

                    if (_i <= 0)
                        throw new FormatException("comilla sin cerrar en ${ }");
                }
            }

            // "$( … )": su texto se analiza como el de un subshell.
            private void Sustitucion()
            {
                _i += 2;
                if (!IsFin && texto[_i] == '(')
                {
                    // "$(( … ))": aritmética, sin órdenes.
                    SaltarHasta("))");
                    _i += 2;
                    return;
                }

                Lista(isPosix: false);
                if (IsFin)
                    throw new FormatException("'$(' sin cerrar");
                _i++;
            }
        }
    }
}

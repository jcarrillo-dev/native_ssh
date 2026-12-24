using System.Linq;
using System.Text;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    internal static partial class GramaticaPty
    {
        // Un analizador de lo justo de bash para GramaticaPty: palabras con comillas simples, dobles y $'…', expansiones
        // ($x, ${…}, $( ), $(( )), acentos), '~' al principio, patrones sin comillas, operadores y redirecciones. Lo que no
        // entiende lo dice con FormatException (la gramática lo anota como «no analizable»).
        private sealed class Lector(string texto)
        {
            private int _i;

            public bool IsFin => _i >= texto.Length;

            public char Actual => texto[_i];

            public string Resto => texto[_i..];

            public bool Empieza(string prefijo) => string.CompareOrdinal(texto, _i, prefijo, 0, prefijo.Length) == 0;

            public void Avanzar(int n) => _i += n;

            public void SaltarBlancos()
            {
                while (!IsFin && (Actual is ' ' or '\t' || (Actual == '\\' && _i + 1 < texto.Length && texto[_i + 1] == '\n')))
                    _i += Actual == '\\' ? 2 : 1;
            }

            public void SaltarComentario()
            {
                while (!IsFin && Actual != '\n')
                    _i++;
            }

            // Lo de dentro de 'abre … cierra', contando el anidamiento de paréntesis y saltando las comillas.
            public string LeerHasta(string abre, string cierra)
            {
                _i += abre.Length;
                int inicio = _i;
                int nivel = 0;
                while (!IsFin)
                {
                    char c = Actual;
                    if (c == '\'')
                    {
                        SaltarSimples();
                        continue;
                    }

                    if (c == '"')
                    {
                        SaltarDobles();
                        continue;
                    }

                    if (c == '\\')
                    {
                        _i += 2;
                        continue;
                    }

                    if (nivel == 0 && Empieza(cierra))
                    {
                        string dentro = texto[inicio.._i];
                        _i += cierra.Length;
                        return dentro;
                    }

                    if (c == '(')
                        nivel++;
                    else if (c == ')')
                        nivel--;
                    _i++;
                }

                throw new FormatException($"falta '{cierra}'");
            }

            private void SaltarSimples()
            {
                int fin = texto.IndexOf('\'', _i + 1);
                _i = fin < 0 ? throw new FormatException("comilla simple sin cerrar") : fin + 1;
            }

            private void SaltarDobles()
            {
                _i++;
                while (!IsFin && Actual != '"')
                {
                    if (Actual == '\\')
                        _i++;
                    else if (Empieza("$("))
                    {
                        _ = LeerHasta("$(", ")");
                        continue;
                    }

                    _i++;
                }

                if (IsFin)
                    throw new FormatException("comilla doble sin cerrar");
                _i++;
            }

            // Las redirecciones que siguen a un subshell o a una aritmética: ') 3>&1 >/dev/null'.
            public void LeerRedireccionesDetras(Contexto contexto)
            {
                while (true)
                {
                    int guardado = _i;
                    SaltarBlancos();
                    if (IsFin || !IsInicioRedireccion())
                    {
                        _i = guardado;
                        return;
                    }

                    LeerRedireccion(contexto);
                }
            }

            private bool IsInicioRedireccion()
            {
                int j = _i;
                while (j < texto.Length && char.IsAsciiDigit(texto[j]))
                    j++;
                return j < texto.Length && texto[j] is '<' or '>';
            }

            private void LeerRedireccion(Contexto contexto)
            {
                int inicio = _i;
                while (char.IsAsciiDigit(Actual))
                    _i++;
                if (Empieza("<<"))
                {
                    contexto.Violar("here-document o here-string", Resto);
                    throw new FormatException("here-document");
                }

                _i += Empieza(">>") ? 2 : 1;
                if (!IsFin && Actual == '&')
                    _i++;
                // El operador sin el destino (antes se tomaba con él y la redirección de guardarSalida nunca se reconocía).
                string operador = texto[inicio.._i];
                SaltarBlancos();
                Palabra destino = LeerPalabra();
                bool isPermitida = destino.Literal is { } d && (d == "/dev/null" || d == "-" || d.All(char.IsAsciiDigit));
                // La de guardarSalida: '>>' a su archivo, literal y entre comillas simples; que vaya tras el "eval"
                // del cliente lo mira RevisarOrden.
                if (!isPermitida && operador == ">>" && destino.IsCitada && destino.Literal is { } archivo && ArchivoGuardado().IsMatch(archivo))
                {
                    isPermitida = true;
                    contexto.IsRedireccionGuardado = true;
                }

                if (!isPermitida)
                    contexto.Violar("redirección a algo que no es /dev/null ni un descriptor", operador);
            }

            // Palabras hasta un operador de control. Las redirecciones se revisan y no cuentan como palabras.
            public List<Palabra> LeerOrdenSimple(Contexto contexto)
            {
                List<Palabra> palabras = [];
                while (true)
                {
                    SaltarBlancos();
                    if (IsFin || Actual is '\n' or ';' or '&' or '|' or '(' or ')')
                        return palabras;
                    // '#' al principio de una palabra empieza un comentario (el centinela detrás de la recuperación).
                    if (Actual == '#')
                        return palabras;
                    if (IsInicioRedireccion())
                    {
                        LeerRedireccion(contexto);
                        continue;
                    }

                    palabras.Add(LeerPalabra());
                }
            }

            private Palabra LeerPalabra()
            {
                Palabra palabra = new();
                int inicio = _i;
                StringBuilder suelto = new();
                void Soltar()
                {
                    if (suelto.Length > 0)
                    {
                        palabra.Partes.Add(new Parte(TipoParteEnum.Texto, suelto.ToString(), false));
                        _ = suelto.Clear();
                    }
                }

                if (!IsFin && Actual == '~')
                {
                    palabra.Partes.Add(new Parte(TipoParteEnum.Tilde, "~", false));
                    _i++;
                }

                while (!IsFin && Actual is not (' ' or '\t' or '\n' or ';' or '&' or '|' or '(' or ')' or '<' or '>'))
                {
                    char c = Actual;
                    if (c == '\'')
                    {
                        Soltar();
                        int fin = texto.IndexOf('\'', _i + 1);
                        if (fin < 0)
                            throw new FormatException("comilla simple sin cerrar");
                        palabra.Partes.Add(new Parte(TipoParteEnum.Texto, texto[(_i + 1)..fin], true));
                        palabra.IsCitada = true;
                        _i = fin + 1;
                    }
                    else if (c == '"')
                    {
                        Soltar();
                        palabra.IsCitada = true;
                        LeerDobles(palabra);
                    }
                    else if (c == '$' && Empieza("$'"))
                    {
                        Soltar();
                        palabra.IsCitada = true;
                        int fin = _i + 2;
                        while (fin < texto.Length && texto[fin] != '\'')
                            fin += texto[fin] == '\\' ? 2 : 1;
                        palabra.Partes.Add(new Parte(TipoParteEnum.Texto, texto[(_i + 2)..Math.Min(fin, texto.Length)], true));
                        _i = fin + 1;
                    }
                    else if (c == '$')
                    {
                        Soltar();
                        palabra.Partes.Add(LeerDolar(false));
                    }
                    else if (c == '`')
                    {
                        Soltar();
                        int fin = texto.IndexOf('`', _i + 1);
                        palabra.Partes.Add(new Parte(TipoParteEnum.Acentos, texto[_i..(fin < 0 ? texto.Length : fin + 1)], false));
                        _i = fin < 0 ? texto.Length : fin + 1;
                    }
                    else if (c == '\\' && _i + 1 < texto.Length)
                    {
                        _ = suelto.Append(texto[_i + 1]);
                        palabra.IsCitada = true;
                        _i += 2;
                    }
                    else
                    {
                        if (c is '*' or '?' or '[')
                        {
                            Soltar();
                            palabra.Partes.Add(new Parte(TipoParteEnum.Patron, c.ToString(), false));
                        }
                        else
                            _ = suelto.Append(c);
                        _i++;
                    }
                }

                // '()' pegado al nombre: una definición de función (lo ve RevisarOrden en la palabra siguiente).
                Soltar();
                palabra.Crudo = texto[inicio.._i];
                if (Empieza("()"))
                {
                    palabra.Crudo += "()";
                    _i += 2;
                    palabra.Partes.Add(new Parte(TipoParteEnum.Patron, "()", false));
                }

                return palabra;
            }

            private void LeerDobles(Palabra palabra)
            {
                _i++;
                StringBuilder suelto = new();
                while (true)
                {
                    if (IsFin)
                        throw new FormatException("comilla doble sin cerrar");
                    char c = Actual;
                    if (c == '"')
                    {
                        _i++;
                        break;
                    }

                    if (c == '\\' && _i + 1 < texto.Length)
                    {
                        _ = suelto.Append(texto[_i + 1]);
                        _i += 2;
                        continue;
                    }

                    if (c == '$' && _i + 1 < texto.Length && (char.IsAsciiLetter(texto[_i + 1]) || texto[_i + 1] is '_' or '{' or '(' or '?' or '$' or '!' or '#' or '@' or '*' or '-' || char.IsAsciiDigit(texto[_i + 1])))
                    {
                        if (suelto.Length > 0)
                        {
                            palabra.Partes.Add(new Parte(TipoParteEnum.Texto, suelto.ToString(), true));
                            _ = suelto.Clear();
                        }

                        palabra.Partes.Add(LeerDolar(true));
                        continue;
                    }

                    if (c == '`')
                    {
                        int fin = texto.IndexOf('`', _i + 1);
                        palabra.Partes.Add(new Parte(TipoParteEnum.Acentos, texto[_i..(fin < 0 ? texto.Length : fin + 1)], true));
                        _i = fin < 0 ? texto.Length : fin + 1;
                        continue;
                    }

                    _ = suelto.Append(c);
                    _i++;
                }

                if (suelto.Length > 0 || palabra.Partes.Count == 0)
                    palabra.Partes.Add(new Parte(TipoParteEnum.Texto, suelto.ToString(), true));
            }

            private Parte LeerDolar(bool isEnComillas)
            {
                if (Empieza("$(("))
                    return new Parte(TipoParteEnum.Aritmetica, "$((" + LeerHasta("$((", "))") + "))", isEnComillas);
                if (Empieza("$("))
                    return new Parte(TipoParteEnum.Sustitucion, LeerHasta("$(", ")"), isEnComillas);
                int inicio = _i;
                if (Empieza("${"))
                {
                    int fin = texto.IndexOf('}', _i);
                    _i = fin < 0 ? throw new FormatException("${ sin cerrar") : fin + 1;
                }
                else
                {
                    _i++;
                    if (!IsFin && (Actual is '?' or '$' or '!' or '#' or '@' or '*' or '-' || char.IsAsciiDigit(Actual)))
                        _i++;
                    else
                        while (!IsFin && (char.IsAsciiLetterOrDigit(Actual) || Actual == '_'))
                            _i++;
                }

                return new Parte(TipoParteEnum.Expansion, texto[inicio.._i], isEnComillas);
            }
        }
    }
}

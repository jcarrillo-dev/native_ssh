namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Las órdenes de un script con más de una sustitución ($(…), `…`, <(…) o >(…)) que expande el mismo bash. Con bash 5.2, una señal con
    // trampa que llega durante la primera se atiende mientras bash analiza la segunda: la trampa no corre, la orden que se estaba
    // ejecutando se abandona entera y el script sigue con la siguiente. Una orden es aquí lo que bash expande de una vez: una simple con sus
    // asignaciones y sus redirecciones, un '[[ … ]]', un '(( … ))' o la cabecera de un 'case' o de un 'for'. Lo de dentro de una
    // sustitución no cuenta: corre en otro proceso, sin las trampas. Lo justo de bash para los scripts de native_ssh.
    internal static class SustitucionesPorOrden
    {
        internal static List<string> Dobles(string texto)
        {
            List<string> dobles = [];
            Lector lector = new(texto, 0, dobles);
            lector.Lista(isDentro: false);
            return dobles;
        }

        private sealed class Lector(string texto, int desde, List<string> dobles)
        {
            private int _inicio = desde;
            private int _cuantas;

            private int Posicion { get; set; } = desde;

            private bool IsFin => Posicion >= texto.Length;

            private bool Empieza(string prefijo) => string.CompareOrdinal(texto, Posicion, prefijo, 0, prefijo.Length) == 0;

            private bool IsPalabra(string palabra) => Empieza(palabra) && (Posicion + palabra.Length >= texto.Length || texto[Posicion + palabra.Length] is ' ' or '\t' or '\n' or ';' or ')');

            private void CerrarOrden()
            {
                if (_cuantas > 1)
                    dobles.Add(texto[_inicio..Posicion].Trim());
                _cuantas = 0;
                _inicio = Posicion;
            }

            // Hasta el final o, dentro de una sustitución, hasta el ')' que la cierra (que deja sin consumir).
            public void Lista(bool isDentro)
            {
                Stack<bool> abiertos = [];
                bool isCondicion = false;
                bool isEsperandoIn = false;
                bool isPatron = false;
                bool isPalabraNueva = true;
                while (!IsFin)
                {
                    char c = texto[Posicion];
                    if (isPalabraNueva && c == '#')
                    {
                        while (!IsFin && texto[Posicion] != '\n')
                            Posicion++;
                        continue;
                    }

                    if (isPalabraNueva)
                    {
                        isEsperandoIn |= IsPalabra("case");
                        isPatron |= isEsperandoIn && IsPalabra("in");
                        isEsperandoIn &= !IsPalabra("in");
                        isPatron &= !IsPalabra("esac");
                        isCondicion = (isCondicion || IsPalabra("[[")) && !IsPalabra("]]");
                    }

                    bool isNueva = c is ' ' or '\t' or '\n' or ';' or '&' or '|' or '(' or ')';
                    if (c is '\\')
                        Posicion += 2;
                    else if (c is '\'')
                        Posicion = texto.IndexOf('\'', Posicion + 1) + 1;
                    else if (c is '"')
                        Comillas();
                    else if (c is '$' or '`')
                        Expansion();
                    else if (Empieza("<(") || Empieza(">("))
                        Sustitucion(2);
                    else if (Empieza("<<") && !Empieza("<<<"))
                        throw new FormatException("un documento en línea (<<): este lector no lo entiende");
                    else if (isPalabraNueva && !isCondicion && Empieza("(("))
                        Aritmetica(2);
                    else if (isCondicion)
                        Posicion++;
                    else if (Empieza(">&") || Empieza("<&") || Empieza("&>"))
                        Posicion += 2;
                    else if (c is '\n' or ';' or '&' or '|')
                    {
                        isPatron |= Empieza(";;");
                        if (!isPatron || c is not '|')
                            CerrarOrden();
                        Posicion += Empieza(";;") || Empieza("&&") || Empieza("||") ? 2 : 1;
                    }
                    else if (c is '(')
                    {
                        // 'a=( … )' es parte de su orden; un subshell o el '()' de una función, no.
                        abiertos.Push(Posicion > 0 && texto[Posicion - 1] == '=');
                        if (!abiertos.Peek())
                            CerrarOrden();
                        Posicion++;
                    }
                    else if (c is ')')
                    {
                        if (abiertos.Count == 0 && !isPatron && isDentro)
                            return;
                        if (abiertos.Count == 0 || !abiertos.Pop())
                            CerrarOrden();
                        isPatron = false;
                        Posicion++;
                    }
                    else
                        Posicion++;
                    isPalabraNueva = isNueva;
                }

                if (isDentro)
                    throw new FormatException("una sustitución sin cerrar");
                CerrarOrden();
            }

            private void Comillas()
            {
                for (Posicion++; texto[Posicion] != '"';)
                    if (texto[Posicion] is '\\')
                        Posicion += 2;
                    else if (texto[Posicion] is '$' or '`')
                        Expansion();
                    else
                        Posicion++;
                Posicion++;
            }

            // Lo que empieza con '$' o con '`'.
            private void Expansion()
            {
                if (texto[Posicion] == '`')
                {
                    _cuantas++;
                    for (Posicion++; texto[Posicion] != '`';)
                        Posicion += texto[Posicion] is '\\' ? 2 : 1;
                    Posicion++;
                }
                else if (Empieza("$(("))
                    Aritmetica(3);
                else if (Empieza("$("))
                    Sustitucion(2);
                else if (Empieza("${"))
                    HastaCerrar(2, '{', '}');
                else if (Empieza("$'"))
                {
                    for (Posicion += 2; texto[Posicion] != '\'';)
                        Posicion += texto[Posicion] is '\\' ? 2 : 1;
                    Posicion++;
                }
                else
                    Posicion++;
            }

            private void Sustitucion(int largo)
            {
                _cuantas++;
                Lector dentro = new(texto, Posicion + largo, []);
                dentro.Lista(isDentro: true);
                Posicion = dentro.Posicion + 1;
            }

            private void Aritmetica(int largo)
            {
                HastaCerrar(largo, '(', ')');
                Posicion++;
            }

            private void HastaCerrar(int largo, char abre, char cierra)
            {
                int abiertos = 1;
                for (Posicion += largo; abiertos > 0;)
                {
                    char c = texto[Posicion];
                    if (c is '\\')
                        Posicion += 2;
                    else if (c is '\'' && abre == '{')
                        Posicion = texto.IndexOf('\'', Posicion + 1) + 1;
                    else if (c is '"')
                        Comillas();
                    else if (c is '$' or '`')
                        Expansion();
                    else
                    {
                        abiertos += c == abre ? 1 : c == cierra ? -1 : 0;
                        Posicion++;
                    }
                }
            }
        }
    }
}

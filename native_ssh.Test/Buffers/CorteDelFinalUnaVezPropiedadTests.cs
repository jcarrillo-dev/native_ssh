using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Configuracion;

namespace NativeSsh.Test.Buffers
{
    // El corte de un texto del servidor que llegó sin su final (un stderr cortado, la cola del login: ATextoSinTrozo con
    // isFinalIncompleto) quita el trozo final más largo que puede ser el principio de un secreto, y lo quita una sola vez. Lo que
    // va detrás de un corte de native_ssh se recibió, así que lo de delante no es un secreto a medias aunque se parezca al
    // principio de uno: solo el final de verdad puede llevarlo. Repetido sobre lo que queda, un texto que se repite (una barra de
    // progreso, una regla de guiones, unos puntos) se iba casi entero, y con un coste que crecía con el cuadrado de su largo.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class CorteDelFinalUnaVezPropiedadTests
    {
        // Lo que una limpieza quita de un texto y puede partir un secreto: un control, uno C1, un separador, una comilla latina, un
        // ESC suelto, un color y una CSI a medias. Y, al final, medio carácter: el principio de uno de dos bytes o de tres.
        private static readonly string[] Quitados = ["\t", "\u0085", "\u2028", "«", "\u001b", "\u001b[0m", "\u001b["];
        private static readonly byte[][] MediosCaracteres = [[0xC2], [0xE2], [0xE2, 0x80]];

        // De qué se componen los secretos y el texto: muy pocas letras, para que un secreto se solape consigo mismo, con los otros
        // y con el texto. Las que lleva un color ('0', 'm') y las que una limpieza quita ('«', U+2028), solo con controles.
        private static readonly string[][] LetrasSinQuitados = [["a", "b"], ["a", "b", "c"], ["a"]];
        private static readonly string[][] LetrasConQuitados = [["a", "b"], ["a", "b", "0", "m"], ["0", "m", "a"], ["a", "b", "«"], ["a", "\u2028", "b"]];

        private sealed record Caso(string[][] Secretos, byte[] Datos, int FinEntero, int Corte);

        private static string Tirada(Random azar, string[] letras, int minimo, int maximo)
        {
            StringBuilder tirada = new();
            int largo = azar.Next(minimo, maximo + 1);
            for (int i = 0; i < largo; i++)
                _ = tirada.Append(letras[azar.Next(letras.Length)]);
            return tirada.ToString();
        }

        // 'texto' tal cual o, con isConQuitados y la mitad de las veces, partido por algo que una limpieza quita.
        private static string Partido(Random azar, string texto, bool isConQuitados)
        {
            if (!isConQuitados || texto.Length < 2 || azar.Next(2) == 0)
                return texto;
            int corte = azar.Next(1, texto.Length);
            return texto[..corte] + Quitados[azar.Next(Quitados.Length)] + texto[corte..];
        }

        private static Caso Generar(Random azar, string[][] secretos, string[] letras, bool isConQuitados)
        {
            string[] todos = [.. secretos.SelectMany(static x => x)];
            StringBuilder texto = new();
            int fichas = azar.Next(0, 7);
            for (int i = 0; i < fichas; i++)
                _ = azar.Next(5) switch
                {
                    0 => texto.Append(Partido(azar, todos[azar.Next(todos.Length)], isConQuitados)),
                    1 when isConQuitados => texto.Append(Quitados[azar.Next(Quitados.Length)]),
                    2 => texto.Insert(texto.Length, letras[azar.Next(letras.Length)], azar.Next(1, 10)),
                    _ => texto.Append(Tirada(azar, letras, 1, 6))
                };

            // El final: la mitad de las veces, el principio de un secreto (partido o no).
            if (azar.Next(2) == 0)
            {
                string secreto = todos[azar.Next(todos.Length)];
                _ = texto.Append(Partido(azar, secreto[..azar.Next(1, secreto.Length)], isConQuitados));
            }

            byte[] entero = Encoding.UTF8.GetBytes(texto.ToString());
            byte[] datos = azar.Next(4) == 0 ? [.. entero, .. MediosCaracteres[azar.Next(MediosCaracteres.Length)]] : entero;
            return new Caso(secretos, datos, entero.Length, azar.Next(4) == 0 ? azar.Next(datos.Length + 1) : datos.Length);
        }

        // Lo que promete el corte, por fuerza bruta y escrito aparte: no usa nada de TapadoSecretos, de SecretosSesion ni de la
        // gramática de las secuencias de native_ssh. Los cortes se prueban de mayor a menor y vale el primero que lo cumple todo:
        // - no parte una aparición entera de un secreto (en el texto, o en lo que queda al quitarle algo; una de estas cuenta si
        //   tapa algo que las del texto no tapan ya y que no se va con su trozo final dudoso);
        // - de cada trozo final que es el principio de un secreto (también sin contar medio carácter del final), no deja delante
        //   ningún byte que no sea ya de una aparición entera, que sale como la marca;
        // - y si uno del texto tal cual no empieza dentro de una aparición entera, se va entero, con lo que lleve detrás.
        private static class Oraculo
        {
            private static readonly Func<int, bool>[] Limpiezas = [IsControl, IsQuitadoAlLimpiar, IsQuitadoAlSanear];

            private static bool IsControl(int codigo) => codigo is (>= 0 and < 0x20) or (>= 0x7F and < 0xA0);

            private static bool IsQuitadoAlLimpiar(int codigo) => IsControl(codigo) || codigo is 0x2028 or 0x2029;

            private static bool IsQuitadoAlSanear(int codigo) => IsQuitadoAlLimpiar(codigo) || codigo is '«' or '»';

            internal static string Texto(Caso caso)
            {
                byte[] datos = caso.Datos;
                List<List<(byte Byte, int Sitio)>> limpios = [];
                foreach (Func<int, bool> limpieza in Limpiezas)
                    foreach (bool isSecuencias in (bool[])[false, true])
                        if (Sin(datos, limpieza, isSecuencias) is var quedan && quedan.Count < datos.Length)
                            limpios.Add(quedan);

                List<(byte Byte, int Sitio)> crudo = [.. datos.Select(static (b, i) => (b, i))];
                List<byte[]> enCrudo = [.. caso.Secretos.SelectMany(static s => s).Select(Encoding.UTF8.GetBytes)];
                List<byte[]> enLimpio = [.. enCrudo, .. enCrudo.SelectMany(Quitadas)];

                bool[] enCrudoCubierto = new bool[datos.Length];
                foreach (byte[] forma in enCrudo)
                    for (int i = 0; i + forma.Length <= crudo.Count; i++)
                        if (IsEn(crudo, i, forma, forma.Length))
                            Array.Fill(enCrudoCubierto, true, i, forma.Length);

                // Una aparición de lo limpio cuenta si añade a las del texto tal cual algún byte de delante de su trozo final dudoso (el
                // más largo), y ocupa también lo de en medio.
                int dudoso = datos.Length - PrincipiosAlFinal(crudo, enCrudo).DefaultIfEmpty(0).Max();
                bool[] cubierto = [.. enCrudoCubierto];
                foreach (List<(byte Byte, int Sitio)> limpio in limpios)
                    foreach (byte[] forma in enLimpio)
                        for (int i = 0; i + forma.Length <= limpio.Count; i++)
                            if (IsEn(limpio, i, forma, forma.Length) && limpio.GetRange(i, forma.Length).Exists(x => x.Sitio < dudoso && !enCrudoCubierto[x.Sitio]))
                                Array.Fill(cubierto, true, limpio[i].Sitio, limpio[i + forma.Length - 1].Sitio + 1 - limpio[i].Sitio);

                // Los sitios de cada trozo dudoso del final, y si su principio manda (el del texto tal cual, fuera de una aparición).
                List<int[]> dudosos = [];
                int seVaDesde = datos.Length;
                foreach (int k in PrincipiosAlFinal(crudo, enCrudo))
                {
                    int inicio = datos.Length - k;
                    dudosos.Add([.. Enumerable.Range(inicio, k)]);
                    if (!IsDentro(cubierto, inicio))
                        seVaDesde = Math.Min(seVaDesde, inicio);
                }

                foreach ((List<(byte Byte, int Sitio)> donde, List<byte[]> formas) in new[] { (crudo, enCrudo) }.Concat(limpios.Select(l => (l, enLimpio))))
                    foreach (int fin in (int[])[datos.Length, caso.FinEntero])
                    {
                        List<(byte Byte, int Sitio)> hasta = donde.FindAll(x => x.Sitio < fin);
                        foreach (int k in PrincipiosAlFinal(hasta, formas))
                            dudosos.Add([.. hasta.GetRange(hasta.Count - k, k).Select(static x => x.Sitio)]);
                    }

                int corte = caso.Corte;
                while (corte > seVaDesde || IsDentro(cubierto, corte) || dudosos.Exists(d => Array.Exists(d, sitio => sitio < corte && !cubierto[sitio])))
                    corte--;
                return Componer(datos, cubierto, corte);
            }

            // Entre dos bytes de la misma marca (las apariciones que se tocan son una sola).
            private static bool IsDentro(bool[] cubierto, int sitio) => sitio > 0 && sitio < cubierto.Length && cubierto[sitio - 1] && cubierto[sitio];

            // Cuántos bytes del final de 'texto' son el principio de una de 'formas', sin llegar a ser ella.
            private static IEnumerable<int> PrincipiosAlFinal(List<(byte Byte, int Sitio)> texto, List<byte[]> formas) =>
                formas.SelectMany(forma => Enumerable.Range(1, forma.Length - 1).Where(k => k <= texto.Count && IsEn(texto, texto.Count - k, forma, k)));

            private static bool IsEn(List<(byte Byte, int Sitio)> texto, int desde, byte[] forma, int cuantos)
            {
                for (int k = 0; k < cuantos; k++)
                    if (texto[desde + k].Byte != forma[k])
                        return false;
                return true;
            }

            // El secreto sin lo que quitan las dos limpiezas que quitan algo más que controles, si es otro y tiene 4 bytes o más.
            private static IEnumerable<byte[]> Quitadas(byte[] secreto)
            {
                foreach (Func<int, bool> limpieza in (Func<int, bool>[])[IsQuitadoAlLimpiar, IsQuitadoAlSanear])
                    if (Sin(secreto, limpieza, isSecuencias: false) is { Count: >= 4 } quedan && quedan.Count < secreto.Length)
                        yield return [.. quedan.Select(static x => x.Byte)];
            }

            // Lo que queda de 'datos', con su sitio, al quitarle lo de 'quita' y, de un ESC, solo él o la secuencia que empieza en él.
            private static List<(byte Byte, int Sitio)> Sin(byte[] datos, Func<int, bool> quita, bool isSecuencias)
            {
                List<(byte Byte, int Sitio)> quedan = [];
                for (int i = 0; i < datos.Length;)
                {
                    if (isSecuencias && datos[i] == 0x1B)
                    {
                        i = TrasLaSecuencia(datos, i);
                        continue;
                    }

                    int largo = LargoDelCaracter(datos, i, out int codigo);
                    if (!quita(codigo))
                        for (int k = 0; k < largo; k++)
                            quedan.Add((datos[i + k], i + k));
                    i += largo;
                }

                return quedan;
            }

            // Una CSI, hasta su byte final (de '@' a '~') o hasta el final del texto; cualquier otra, el ESC y un byte.
            private static int TrasLaSecuencia(byte[] datos, int esc)
            {
                if (esc + 1 == datos.Length || datos[esc + 1] != (byte)'[')
                    return Math.Min(esc + 2, datos.Length);
                int fin = Array.FindIndex(datos, esc + 2, static b => b is >= 0x40 and <= 0x7E);
                return fin < 0 ? datos.Length : fin + 1;
            }

            // Los bytes del carácter que empieza en 'i' y su código; de uno a medias o de una continuación suelta, ese byte y -1.
            private static int LargoDelCaracter(byte[] datos, int i, out int codigo)
            {
                byte primero = datos[i];
                int largo = primero < 0x80 ? 1 : primero is >= 0xC2 and < 0xE0 ? 2 : primero is >= 0xE0 and < 0xF0 ? 3 : 0;
                codigo = largo switch { 1 => primero, 2 => primero & 0x1F, _ => primero & 0x0F };
                for (int k = 1; k < largo; k++)
                    if (i + k < datos.Length && (datos[i + k] & 0xC0) == 0x80)
                        codigo = (codigo << 6) | (datos[i + k] & 0x3F);
                    else
                        largo = 0;
                if (largo > 0)
                    return largo;
                codigo = -1;
                return 1;
            }

            private static string Componer(byte[] datos, bool[] cubierto, int corte)
            {
                StringBuilder texto = new();
                int desde = 0;
                for (int i = 0; i < corte; i++)
                    if (cubierto[i])
                    {
                        if (i == 0 || !cubierto[i - 1])
                            _ = texto.Append(Encoding.UTF8.GetString(datos, desde, i - desde)).Append(TapadoSecretos.Marca);
                        desde = i + 1;
                    }

                return texto.Append(Encoding.UTF8.GetString(datos, desde, corte - desde)).ToString();
            }
        }

        private static string Visible(byte[] datos) =>
            string.Concat(datos.Select(static b => b is >= 0x20 and < 0x7F ? ((char)b).ToString() : $"<{b:X2}>"));

        // Texto al azar con muy pocas letras, con y sin lo que quita una limpieza, con secretos de una a tres sesiones abiertas,
        // acabado o no en medio carácter: sale exactamente lo que dice el oráculo.
        [Theory]
        [InlineData(27101, false)]
        [InlineData(27102, false)]
        [InlineData(27103, false)]
        [InlineData(27111, true)]
        [InlineData(27112, true)]
        [InlineData(27113, true)]
        [InlineData(27114, true)]
        public void ATextoSinTrozo_TextoSinSuFinal_LoQueDiceElOraculo(int semilla, bool isConQuitados)
        {
            Random azar = new(semilla);
            List<string> fallos = [];
            int iteraciones = 0;
            int recortados = 0;
            int conMarca = 0;
            for (int grupo = 0; grupo < 60; grupo++)
            {
                string[][] deLetras = isConQuitados ? LetrasConQuitados : LetrasSinQuitados;
                string[] letras = deLetras[azar.Next(deLetras.Length)];
                string[][] secretos = [.. Enumerable.Range(0, azar.Next(1, 4)).Select(_ => Enumerable.Range(0, azar.Next(1, 3)).Select(_ => Tirada(azar, letras, 4, 7)).ToArray())];
                SecretosSesion[] sesiones = [.. secretos.Select(static _ => new SecretosSesion())];
                try
                {
                    for (int s = 0; s < sesiones.Length; s++)
                        foreach (string secreto in secretos[s])
                            _ = sesiones[s].Registrar(Encoding.UTF8.GetBytes(secreto));

                    for (int i = 0; i < 100; i++)
                    {
                        iteraciones++;
                        Caso caso = Generar(azar, secretos, letras, isConQuitados);
                        string esperado = Oraculo.Texto(caso);
                        string obtenido;
                        try
                        {
                            obtenido = TapadoSecretos.ATextoSinTrozo(caso.Datos, caso.Corte, isFinalIncompleto: true, sesiones[0]);
                        }
                        catch (ArgumentException ex)
                        {
                            obtenido = $"{ex.GetType().Name}: {ex.Message}";
                        }

                        recortados += esperado.Length > 0 && !esperado.EndsWith(TapadoSecretos.Marca, StringComparison.Ordinal) && caso.Corte == caso.Datos.Length ? 1 : 0;
                        conMarca += esperado.Contains(TapadoSecretos.Marca, StringComparison.Ordinal) ? 1 : 0;
                        if (!string.Equals(obtenido, esperado, StringComparison.Ordinal))
                            fallos.Add($"[{string.Join(" | ", secretos.Select(static x => string.Join(" ", x.Select(static y => Visible(Encoding.UTF8.GetBytes(y))))))}] {Visible(caso.Datos)} hasta {caso.Corte}: «{Visible(Encoding.UTF8.GetBytes(obtenido))}», y no «{Visible(Encoding.UTF8.GetBytes(esperado))}»");
                    }
                }
                finally
                {
                    foreach (SecretosSesion sesion in sesiones)
                        sesion.Liberar();
                }
            }

            using AssertionScope condiciones = new();
            _ = fallos.Should().BeEmpty($"de {iteraciones} textos, {fallos.Count} no salieron como dice el oráculo; los primeros:\n{string.Join("\n", fallos.Take(6))}");
            _ = recortados.Should().BeGreaterThan(iteraciones / 5, "el texto tiene que acabar muchas veces en algo que no es una marca");
            _ = conMarca.Should().BeGreaterThan(iteraciones / 5, "y llevar muchas veces un secreto entero");
        }

        // Lo que se cita de un error corriente que llegó sin su final, con un secreto que empieza por el carácter que se repite: falta
        // solo lo que ese secreto tendría ahí ('quitados'), no la barra, la regla ni el volcado entero.
        [Theory]
        [InlineData("#Hola2024", "curl: progreso\n", '#', 72, 1)]
        [InlineData("-Clave-", "error en la tabla\n", '-', 80, 1)]
        [InlineData("=x=y=z", "paquetes\n", '=', 79, 1)]
        [InlineData("..Pa55", "tests: ", '.', 300, 2)]
        [InlineData("0000abc", "dump: ", '0', 1024, 4)]
        [InlineData("aaaaZ", "\t", 'a', 16383, 4)]
        public void DepurarErrores_TextoCorrienteQueSeRepite_PierdeSoloElPrincipioDelSecreto(string secreto, string delante, char repetido, int veces, int quitados)
        {
            // Arrange
            string texto = delante + new string(repetido, veces);

            // Act
            string citado = Depurado(texto, [secreto]);

            // Assert
            _ = citado.Should().Be(texto[..^quitados].Trim());
        }

        // Lo mismo sin una sola letra repetida: se quita el trozo del final, y el que queda delante, que se le parece, no. Y una
        // aparición entera partida por un color, con otro secreto que empieza por lo que el color lleva dentro («0mve9…» en
        // «Cla\e[0mve»): la aparición se queda entera, como la marca, y se quita solo lo de detrás. En el último, la 'a' que cierra
        // la CSI es la primera del trozo del final: lo que se recompone al quitar la CSI solo tapa de más ese trozo, que se va, así
        // que no cuenta, y lo que la CSI lleva dentro no se pierde.
        [Theory]
        [InlineData("mensaje aababab", "abZ9", null, "mensaje aabab")]
        [InlineData("bash: Permiso denegado Cla", "Clave123", null, "bash: Permiso denegado")]
        [InlineData("bash: ClaClaCla", "Clave123", null, "bash: ClaCla")]
        [InlineData("tok=Cla\u001b[0mve", "Clave", "0mve9X", "tok=" + TapadoSecretos.Marca)]
        [InlineData("tok=Cla\u001b[0mve9", "Clave", "0mve9X", "tok=" + TapadoSecretos.Marca)]
        [InlineData("tok=Cla\u001b[0mve9 fin", "Clave", "0mve9X", "tok=" + TapadoSecretos.Marca + "9 fin")]
        [InlineData("babababa\u001b[##,,ababab", "abababab", "bababa", TapadoSecretos.Marca + "\u001b[##,,")]
        public void DepurarErrores_FinalQueSeParece_QuitaUnaVezYSinPartirUnaAparicion(string texto, string secreto, string? otro, string esperado)
        {
            // Act
            string citado = Depurado(texto, otro is null ? [secreto] : [secreto, otro]);

            // Assert
            _ = citado.Should().Be(esperado);
        }

        // El servidor escribe el secreto de otra forma (bash en su traza, con «'\''» en lugar de cada comilla o como $'…'; una respuesta
        // en JSON; la traza dentro de un JSON): cortado en cualquier punto, también partido por un color, se quita el trozo que
        // quedó, y entero pero partido por un color sale como la marca.
        [Theory]
        [InlineData("it's-Kq7-it", @"it'\''s-Kq7-it")]
        [InlineData("it's-Kq7-it", @"it\'s-Kq7-it")]
        [InlineData(@"a\b\Kq7", @"a\\b\\Kq7")]
        [InlineData("ñandú-Kq7", @"\303\261and\303\272-Kq7")]
        [InlineData("a\"b-Kq7", @"a\""b-Kq7")]
        [InlineData("it's-Kq7-it", @"it'\\''s-Kq7-it")]
        [InlineData("ñandú-Kq7", @"\\303\\261and\\303\\272-Kq7")]
        public void DepurarErrores_SecretoEscritoDeOtraForma_QuitaSuPrincipioYTapaElPartido(string secreto, string escrito)
        {
            // Arrange
            const string Delante = "+ echo '";
            const string Color = "\u001b[0m";
            List<string> distintos = [];

            // Act
            for (int corte = 1; corte < escrito.Length; corte++)
            {
                Mirar(Delante + escrito[..corte], Delante);
                Mirar(Delante + escrito[..corte] + Color + escrito[corte..], Delante + TapadoSecretos.Marca);
                if (corte > 1)
                    Mirar(Delante + escrito[..(corte / 2)] + Color + escrito[(corte / 2)..corte], Delante);
            }

            // Assert
            _ = distintos.Should().BeEmpty($"los primeros:\n{string.Join("\n", distintos.Take(6))}");

            void Mirar(string texto, string esperado)
            {
                string citado = Depurado(texto, [secreto]);
                if (citado != esperado)
                    distintos.Add($"{Visible(Encoding.UTF8.GetBytes(texto))}: «{Visible(Encoding.UTF8.GetBytes(citado))}», y no «{esperado}»");
            }
        }

        // Un texto que llegó entero no pierde su final, aunque se parezca al principio de un secreto. Y una aparición que sigue detrás
        // de un color se tapa hasta su último byte, también si lo de detrás del color podría ser el principio de otra.
        [Theory]
        [InlineData("bash: Permiso denegado Cla", "Clave123", "bash: Permiso denegado Cla")]
        [InlineData(@"+ echo 'it'\''s-K", "it's-Kq7-it", @"+ echo 'it'\''s-K")]
        [InlineData("clave 1212121212\u001b[0m1212", "1212121212", "clave " + TapadoSecretos.Marca)]
        public void DepurarErrores_TextoQueLlegoEntero_NoPierdeSuFinal(string texto, string secreto, string esperado)
        {
            // Act
            string citado = Depurado(texto, [secreto], isIncompleto: false);

            // Assert
            _ = citado.Should().Be(esperado);
        }

        private static string Depurado(string texto, string[] secretos, bool isIncompleto = true)
        {
            SecretosSesion sesion = new();
            try
            {
                foreach (string secreto in secretos)
                    _ = sesion.Registrar(Encoding.UTF8.GetBytes(secreto));
                return HerramientasSsh.DepurarErrores(new ResultadoCanalExec(1, null, ReadOnlyMemory<byte>.Empty, Encoding.UTF8.GetBytes(texto), false) { IsErroresIncompletos = isIncompleto }, sesion).Texto;
            }
            finally
            {
                sesion.Liberar();
            }
        }

        // Cuántas veces se busca no depende del largo de un texto que se repite: el trozo se quita una vez.
        [Fact]
        public void ATextoSinTrozo_TextoQueSeRepite_BuscaLasMismasVecesSeaCualSeaSuLargo()
        {
            // Act
            int enElCorto = Busquedas(64);
            int enElLargo = Busquedas(4096);

            // Assert
            _ = enElLargo.Should().Be(enElCorto);
        }

        private static int Busquedas(int veces)
        {
            SecretosSesion sesion = new();
            int busquedas = 0;
            try
            {
                _ = sesion.Registrar("aaaaZ"u8);
                sesion.ConsultaPrueba = _ => busquedas++;
                byte[] texto = Encoding.UTF8.GetBytes("\t" + new string('a', veces));
                _ = TapadoSecretos.ATextoSinTrozo(texto, texto.Length, isFinalIncompleto: true, sesion);
                return busquedas;
            }
            finally
            {
                sesion.ConsultaPrueba = null;
                sesion.Liberar();
            }
        }
    }
}

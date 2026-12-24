using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Buffers
{
    // Propiedades del tapado de la salida de un comando (BufferSalida y PaginadorSalida reales), con un fuzz determinista: cada
    // semilla genera una salida con 1 a 3 secretos de la sesión (que se solapan consigo mismos, uno principio, final o parte de
    // otro), enteros o partidos por secuencias de terminal y BEL (hasta 3000 bytes en medio), en sus formas de la traza, escritos
    // en trozos de cualquier tamaño, registrados antes o a mitad de la salida, con interrupciones de native_ssh (el Ctrl+C) y
    // principios de secreto al final, y la lee por páginas de 8, 16 y 64 KiB (o de 200 a 4096 bytes con secuencias cortas) en
    // orden, desde un punto suelto y en cadena. Los alfabetos no se cruzan: los secretos solo llevan mayúsculas (a veces ' o \)
    // y el ruido y las secuencias, nunca. Así:
    // - A: ninguna página lleva una mayúscula (ni un trozo de un secreto);
    // - B: leyendo desde lo dado, cada ficha del ruido sale una vez y en orden, cada señuelo (el principio de un secreto seguido
    //   de algo que no lo sigue) sale, y ningún secreto sale entero;
    // - C: con la salida terminada, la lectura en orden llega al final sin atascarse ni dejar huecos sin decir que se descartó;
    // - D: sellada la salida y liberados los secretos (lo que hace el cierre de la sesión), leída entera otra vez no deja ver
    //   ningún secreto (en A, ninguna mayúscula; en B, ningún secreto entero: sus señuelos llevan trozos a propósito), ni como
    //   la lee el modelo ni sin tratar el CR, y da las mismas fichas, señuelos y marcas, en el mismo orden, que con la sesión
    //   abierta (las marcas seguidas, como una). No se compara el texto entero: sin secretos que buscar, las páginas se cortan
    //   en otros sitios, y el trozo de una secuencia partida por un corte sale como texto en una lectura y no en la otra.
    // La semilla y el escenario van en el mensaje de cada fallo, con lo que se reproduce.
    public sealed partial class PaginadorSecretosFuzzTests
    {
        private static readonly string[] SecuenciasCortas =
        [
            "\u0007", "\u001b[31m", "\u001b[0m", "\u001b[01;31m\u001b[k", "\u001b[38;5;196m", "\u001b]0;tt\u0007", "\u001b]0;tt\u001b\\", "\u001b(0", "\u001b=",
        ];

        [GeneratedRegex(@"<n(\d+)>")]
        private static partial Regex Ficha();

        [GeneratedRegex(@"<n\d+>|<d\d+:[^>]*>|\[native_ssh: secreto oculto\]")]
        private static partial Regex Pieza();

        // modo: 'A' (sin señuelos, con interrupción y principios al final) o 'B' (con señuelos, sin interrupción). secuenciasMax:
        // el tope de lo que va en medio de un secreto partido. maxBytes: -1, páginas de 8, 16 o 64 KiB (y ruido largo); -2, de
        // 200 a 4096 bytes. isSeparado: cada pieza con ruido detrás (sin dos apariciones pegadas).
        // isRuidoLargo: el ruido lleva a veces tiradas de hasta 30 000 bytes (si no, de 300).
        // isConEscSuelto: un secreto entero partido lleva a veces solo ESC sueltos entre sus trozos. No los mezcla con otras
        // secuencias ni con un BEL en el mismo secreto, ni los pone en un principio al final o en lo que una interrupción deja a
        // medias: eso no se reconoce (el límite escrito en docs/seguridad.md).
        private sealed record Configuracion(char Modo, int SecuenciasMax, int MaxBytes, bool IsSeparado, bool IsRuidoLargo, bool IsConEscSuelto = false)
        {
            public bool IsGrande => MaxBytes == -1;
        }

        private sealed class Escenario
        {
            public List<byte[]> Secretos { get; } = [];
            public MemoryStream Flujo { get; } = new();
            public long? Interrupcion { get; set; }
            public int Fichas { get; set; }
            public List<string> Senuelos { get; } = [];
            public StringBuilder Descripcion { get; } = new();
            public bool IsConCr { get; set; }
        }

        [Theory]
        [InlineData('A', 3000, -1, false, 0, 1500)]
        [InlineData('A', 3000, -1, true, 0, 1500)]
        [InlineData('A', 60, -2, true, 0, 1500)]
        [InlineData('B', 3000, -1, false, 0, 1500)]
        [InlineData('B', 60, -2, false, 0, 1500)]
        public void Semillas_NingunaPaginaDejaUnTrozoNiPierdeNada(char modo, int secuenciasMax, int maxBytes, bool isSeparado, int desde, int hasta)
        {
            // Arrange
            Configuracion configuracion = new(modo, secuenciasMax, maxBytes, isSeparado, IsRuidoLargo: maxBytes == -1);
            Dictionary<string, int> porTipo = [];
            List<string> fallos = [];

            // Act
            for (int semilla = desde; semilla < hasta; semilla++)
            {
                string? fallo;
                try
                {
                    fallo = Probar(semilla, configuracion);
                }
                catch (Exception ex)
                {
                    fallo = $"EXCEPCION {ex.GetType().Name}: {ex.Message} en {ex.StackTrace?.Split('\n')[0].Trim()} :: semilla={semilla}";
                }

                if (fallo is null)
                    continue;
                string tipo = fallo.Split(' ')[0];
                porTipo[tipo] = porTipo.GetValueOrDefault(tipo) + 1;
                if (porTipo[tipo] <= 8)
                    fallos.Add(fallo);
            }

            // Assert
            string recuento = string.Join(", ", porTipo.Select(p => $"{p.Key}: {p.Value}"));
            _ = porTipo.Should().BeEmpty($"fallan {recuento} de las semillas [{desde},{hasta}) en {configuracion}:\n{string.Join("\n", fallos)}");
        }

        // Lo mismo con ESC sueltos entre los trozos de un secreto entero: la limpieza toma el ESC y la letra de detrás por una
        // secuencia de dos bytes y se come esa letra, y las páginas buscan también sin los ESC sueltos (TramosSinEscSueltos). En
        // el modo B: el A da por fuga cualquier mayúscula, también la del principio de un secreto al final de lo que lleva escrito
        // la salida con un ESC dentro, que no se reconoce (el límite escrito).
        [Theory]
        [InlineData('B', 3000, -1, false, 0, 1000)]
        [InlineData('B', 60, -2, false, 0, 1000)]
        [InlineData('B', 60, -2, true, 0, 1000)]
        public void Semillas_ConUnEscSueltoDentroDeUnSecreto_NingunaPaginaDejaUnTrozo(char modo, int secuenciasMax, int maxBytes, bool isSeparado, int desde, int hasta)
        {
            // Arrange
            Configuracion configuracion = new(modo, secuenciasMax, maxBytes, isSeparado, IsRuidoLargo: maxBytes == -1, IsConEscSuelto: true);
            Dictionary<string, int> porTipo = [];
            List<string> fallos = [];

            // Act
            for (int semilla = desde; semilla < hasta; semilla++)
            {
                string? fallo;
                try
                {
                    fallo = Probar(semilla, configuracion);
                }
                catch (Exception ex)
                {
                    fallo = $"EXCEPCION {ex.GetType().Name}: {ex.Message} en {ex.StackTrace?.Split('\n')[0].Trim()} :: semilla={semilla}";
                }

                if (fallo is null)
                    continue;
                string tipo = fallo.Split(' ')[0];
                porTipo[tipo] = porTipo.GetValueOrDefault(tipo) + 1;
                if (porTipo[tipo] <= 8)
                    fallos.Add(fallo);
            }

            // Assert
            string recuento = string.Join(", ", porTipo.Select(p => $"{p.Key}: {p.Value}"));
            _ = porTipo.Should().BeEmpty($"fallan {recuento} de las semillas [{desde},{hasta}) en {configuracion}:\n{string.Join("\n", fallos)}");
        }

        // Casos fijos que el fuzz encontró, uno por mecanismo.
        // - Un secreto dentro de otro (una contraseña y su variante) y el largo con un color en medio, como lo pinta grep --color:
        //   el corto se reconoce en crudo y el largo solo en lo limpio, y los dos tienen que salir como una sola marca.
        [Fact]
        public void SecretoDentroDeOtro_ElLargoConUnColorEnMedio_SaleEnteroComoLaMarca()
        {
            // Arrange
            (BufferSalida salida, SecretosSesion _) = Salida("Base2024", "Base2024!db");
            salida.Escribir(U("password=Base2024\u001b[01;31m\u001b[K!db\u001b[m\u001b[K\nmas\n"));

            // Act
            string enCurso = PaginadorSalida.Leer(salida, 0, 65536, isFinalizada: false, isComoTerminal: true).Texto;
            salida.Cerrar();
            string terminada = PaginadorSalida.Leer(salida, 0, 65536, isFinalizada: true, isComoTerminal: true).Texto;

            // Assert
            _ = enCurso.Should().Be("password=[native_ssh: secreto oculto]\nmas\n");
            _ = terminada.Should().Be("password=[native_ssh: secreto oculto]\nmas\n");
        }

        // - Un secreto que acaba como empieza, con un color en medio, al final de una salida terminada: lo del final que podía
        //   ser su principio se retiene y, al terminar, sale como la marca junto con el resto del secreto.
        [Fact]
        public void SecretoQueAcabaComoEmpieza_ConUnColorEnMedio_AlFinalDeLaSalida_SaleEnteroComoLaMarca()
        {
            // Arrange
            (BufferSalida salida, SecretosSesion _) = Salida("aXYZ12a");
            salida.Escribir(U("token=aXYZ\u001b[31m12a"));

            // Act
            string enCurso = PaginadorSalida.Leer(salida, 0, 65536, isFinalizada: false, isComoTerminal: true).Texto;
            salida.Cerrar();
            string terminada = PaginadorSalida.Leer(salida, 0, 65536, isFinalizada: true, isComoTerminal: true).Texto;

            // Assert
            _ = enCurso.Should().Be("token=");
            _ = terminada.Should().Be("token=[native_ssh: secreto oculto]");
        }

        // - El principio de un secreto partido por un color al final de una salida terminada, leído en páginas de 5 y de 64 bytes:
        //   ninguna da su principio.
        [Fact]
        public void PrincipioPartidoAlFinal_PaginasCortas_NingunaDaSuPrincipio()
        {
            // Arrange
            (BufferSalida salida, SecretosSesion _) = Salida("ABABBBAB'A", "BBAAAABAAB");
            salida.Escribir(U("ABABBBAB'A<n0><n1>\nBB\u001b[31mA"));
            salida.Cerrar();

            // Act
            string[] paginas =
            [
                PaginadorSalida.Leer(salida, 17, 5, isFinalizada: true, isComoTerminal: true).Texto,
                PaginadorSalida.Leer(salida, 17, 64, isFinalizada: true, isComoTerminal: true).Texto,
                PaginadorSalida.Leer(salida, 0, 65536, isFinalizada: true, isComoTerminal: true).Texto,
            ];

            // Assert
            foreach (string pagina in paginas)
                _ = HasMayuscula(pagina.Replace(TapadoSecretos.Marca, string.Empty, StringComparison.Ordinal)).Should().BeFalse($"«{pagina}»");
        }

        // - Dos apariciones pegadas ('BBBBB' y, detrás, 'BABAAABBAB' partido por colores) y la salida en curso parada dentro de
        //   la segunda: el punto que una página retiene no lo da la siguiente (semilla 457, ruido corto y páginas de 16 KiB).
        [Fact]
        public void Semilla457_AparicionesPegadasEnCurso_LaPaginaSiguienteNoDaLoRetenido() =>
            Probar(457, new Configuracion('A', 3000, -1, IsSeparado: false, IsRuidoLargo: false)).Should().BeNull();

        // - Tras una interrupción de native_ssh, el principio de un secreto que el programa escribe al recibir la señal, con más
        //   saltos de línea detrás de los que caben en la ventana de la página (lo que ocupa el secreto menos uno): la primera
        //   página no lo da aunque su ventana no llegue al final (65 529 bytes delante y 15 saltos; y un secreto de 4 bytes con 4).
        [Theory]
        [InlineData("Zq8mK3vR7tLp", 6, 15)]
        [InlineData("Zq8m", 3, 4)]
        public void PrincipioTrasInterrupcion_ConMasSaltosQueLaVentana_NoSaleEnLaPrimeraPagina(string secreto, int principio, int saltos)
        {
            // Arrange: la primera página (64 KiB) acaba justo detrás del principio.
            (BufferSalida salida, SecretosSesion _) = Salida(secreto);
            int delante = 65536 - principio;
            salida.Escribir(U(new string('x', delante)));
            salida.MarcarInterrupcion();
            salida.Escribir(U(secreto[..principio] + new string('\n', saltos)));
            salida.Cerrar();

            // Act
            PaginaSalida primera = PaginadorSalida.Leer(salida, 0, 65536, isFinalizada: true, isComoTerminal: true);
            PaginaSalida segunda = PaginadorSalida.Leer(salida, primera.Siguiente, 65536, isFinalizada: true, isComoTerminal: true);

            // Assert
            _ = (primera.Texto + segunda.Texto).Should().NotContain(secreto[..2]).And.Contain(TapadoSecretos.Marca);
        }

        private static (BufferSalida Salida, SecretosSesion Sesion) Salida(params string[] secretos)
        {
            SecretosSesion sesion = new();
            foreach (string secreto in secretos)
                _ = sesion.Registrar(U(secreto));
            BufferSalida salida = new(64 * 1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            return (salida, sesion);
        }

        private static byte[] U(string s) => Encoding.UTF8.GetBytes(s);

        private static bool HasMayuscula(string texto)
        {
            foreach (char c in texto)
                if (c is >= 'A' and <= 'Z')
                    return true;
            return false;
        }

        private static string Secuencia(Random azar, int largo)
        {
            if (largo <= 0)
                return SecuenciasCortas[azar.Next(SecuenciasCortas.Length)];
            if (azar.Next(2) == 0)
            {
                StringBuilder csi = new("\u001b[");
                while (csi.Length < largo)
                    _ = csi.Append(azar.Next(10)).Append(';');
                return csi.Append('m').ToString();
            }

            return "\u001b]0;" + new string('t', largo) + (azar.Next(2) == 0 ? "\u0007" : "\u001b\\");
        }

        private static string NuevoSecreto(Random azar, List<string> ya)
        {
            if (ya.Count > 0 && azar.Next(4) == 0)
            {
                string otro = ya[azar.Next(ya.Count)];
                return azar.Next(3) switch
                {
                    0 => otro[..Math.Max(4, otro.Length / 2)] + "QX",
                    1 => otro[^Math.Min(otro.Length, 4)..] + "ZKW",
                    _ => "HJ" + otro + "VY"
                };
            }

            int largo = azar.Next(4, azar.Next(4) == 0 ? 40 : 12);
            string alfabeto = azar.Next(3) == 0 ? "AB" : "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            StringBuilder s = new();
            for (int i = 0; i < largo; i++)
                _ = s.Append(alfabeto[azar.Next(alfabeto.Length)]);
            if (azar.Next(6) == 0)
                _ = s.Insert(azar.Next(1, s.Length), azar.Next(2) == 0 ? '\'' : '\\');
            return s.ToString();
        }

        // Una de las formas en que native_ssh reconoce el secreto: tal cual, entre comillas o como $'…'.
        private static string Forma(Random azar, string secreto) =>
            !secreto.Contains('\'', StringComparison.Ordinal) && !secreto.Contains('\\', StringComparison.Ordinal)
                ? secreto
                : azar.Next(3) switch
                {
                    0 => secreto,
                    1 => secreto.Contains('\'', StringComparison.Ordinal) ? secreto.Replace("'", "'\\''", StringComparison.Ordinal) : secreto,
                    _ => secreto.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal)
                };

        private static Escenario Generar(Random azar, Configuracion configuracion)
        {
            Escenario e = new();
            List<string> secretos = [];
            int n = azar.Next(1, 4);
            for (int i = 0; i < n; i++)
                secretos.Add(NuevoSecreto(azar, secretos));
            foreach (string s in secretos)
                e.Secretos.Add(U(s));
            e.IsConCr = azar.Next(5) == 0;

            void Escribir(string t) => e.Flujo.Write(U(t));
            void Ruido()
            {
                Escribir($"<n{e.Fichas++}>");
                int r = azar.Next(8);
                if (r == 0)
                    Escribir("\n");
                else if (r == 1)
                    Escribir("ñ€\U0001F600");
                else if (r == 2)
                    Escribir("\r\n");
                else if (r == 3 && e.IsConCr)
                    Escribir("\r");
                else if (r == 4)
                    Escribir(new string('x', azar.Next(1, azar.Next(3) == 0 ? (configuracion.IsRuidoLargo ? 30000 : 300) : 20)));
            }

            string Partido(string forma, bool isConEsc = false)
            {
                if (forma.Length < 2)
                    return forma;
                int cortes = azar.Next(1, 4);
                SortedSet<int> puntos = [];
                for (int c = 0; c < cortes; c++)
                    _ = puntos.Add(azar.Next(1, forma.Length));
                StringBuilder s = new();
                int previo = 0;
                int resto = configuracion.SecuenciasMax;
                foreach (int p in puntos)
                {
                    _ = s.Append(forma, previo, p - previo);
                    int largo = azar.Next(3) == 0 && resto > 16 ? azar.Next(1, resto - 8) : 0;
                    string secuencia = isConEsc ? "\u001b" : Secuencia(azar, largo);
                    if (secuencia.Length > resto)
                        secuencia = "\u0007";
                    resto -= secuencia.Length;
                    _ = s.Append(secuencia);
                    previo = p;
                }

                return s.Append(forma, previo, forma.Length - previo).ToString();
            }

            int piezas = azar.Next(3, 30);
            int piezaInterrupcion = configuracion.Modo == 'A' && azar.Next(3) == 0 ? azar.Next(piezas) : -1;
            for (int i = 0; i < piezas; i++)
            {
                if (i == piezaInterrupcion)
                {
                    string forma = Forma(azar, secretos[azar.Next(secretos.Count)]);
                    int variante = azar.Next(6);
                    _ = e.Descripcion.Append(CultureInfo.InvariantCulture, $"[int v{variante} en {e.Flujo.Length}]");
                    if (variante == 5)
                    {
                        // Sin nada a medias: la interrupción entre dos piezas.
                        e.Interrupcion = e.Flujo.Length;
                        continue;
                    }

                    int p1 = azar.Next(0, forma.Length);
                    string antes = forma[..p1];
                    if (p1 >= 2 && azar.Next(3) == 0)
                        antes = Partido(antes);
                    Escribir(antes);
                    e.Interrupcion = e.Flujo.Length;
                    if (variante == 0)
                    {
                        // El programa ignora la señal y acaba el secreto.
                        Escribir(forma[p1..]);
                        if (configuracion.IsSeparado)
                            Ruido();
                    }
                    else if (variante is 1 or 2)
                    {
                        // Sigue un poco (o nada) y solo llegan saltos: fin del flujo.
                        int p2 = azar.Next(p1, forma.Length);
                        Escribir(forma[p1..p2]);
                        if (variante == 1 || p2 > p1)
                            Escribir(azar.Next(2) == 0 ? "\r\n" : "\n");
                        return e;
                    }

                    // Variantes 3 y 4: detrás, ruido corriente (lo de delante de la interrupción se tapa).
                    if (configuracion.IsSeparado)
                        Ruido();
                    continue;
                }

                switch (azar.Next(10))
                {
                    case 0 or 1 or 2 or 3:
                        Ruido();
                        break;
                    case 4:
                        Escribir(Secuencia(azar, azar.Next(4) == 0 ? azar.Next(1, 600) : 0));
                        break;
                    case 5 or 6:
                        Escribir(Forma(azar, secretos[azar.Next(secretos.Count)]));
                        if (configuracion.IsSeparado)
                            Ruido();
                        break;
                    case 7 or 8:
                        Escribir(Partido(Forma(azar, secretos[azar.Next(secretos.Count)]), configuracion.IsConEscSuelto));
                        if (configuracion.IsSeparado)
                            Ruido();
                        break;
                    default:
                        if (configuracion.Modo == 'B')
                        {
                            // Un principio propio de un secreto seguido de '>' (que no es de ningún secreto): no es un secreto y
                            // tiene que salir. Solo letras, para que no sea además el principio de otra forma.
                            string s = secretos[azar.Next(secretos.Count)];
                            string principio = s[..azar.Next(1, s.Length)];
                            string senuelo = $"<d{e.Senuelos.Count}:{principio}>";
                            bool isConSecreto = false;
                            foreach (string otro in secretos)
                                isConSecreto |= senuelo.Contains(otro, StringComparison.Ordinal);
                            if (!isConSecreto && !principio.Contains('\'', StringComparison.Ordinal) && !principio.Contains('\\', StringComparison.Ordinal))
                            {
                                e.Senuelos.Add(senuelo);
                                Escribir(senuelo);
                            }
                        }
                        else
                            Ruido();
                        break;
                }
            }

            if (configuracion.Modo == 'A' && azar.Next(4) == 0)
            {
                if (configuracion.IsSeparado)
                    Ruido();
                // Un principio de secreto al final de la salida (a veces partido por una secuencia): terminada, sale como la marca.
                string forma = Forma(azar, secretos[azar.Next(secretos.Count)]);
                string principio = forma[..azar.Next(1, forma.Length)];
                Escribir(principio.Length >= 2 && azar.Next(2) == 0 ? Partido(principio) : principio);
                _ = e.Descripcion.Append("[principio al final]");
            }

            return e;
        }

        // Una semilla: null si cumple las propiedades, o lo que falló con su escenario.
        private static string? Probar(int semilla, Configuracion configuracion)
        {
            Random azar = new(semilla);
            Escenario e = Generar(azar, configuracion);
            byte[] flujo = e.Flujo.ToArray();
            int[] tamanos = configuracion.IsGrande ? [8192, 16384, 65536] : [200, 300, 1000, 4096];
            int maxBytes = tamanos[azar.Next(tamanos.Length)];
            int troceado = azar.Next(5);
            bool isTarde = azar.Next(4) == 0;
            bool isPropio = azar.Next(3) == 0;
            bool isDescarte = azar.Next(6) == 0;
            int probLectura = azar.Next(4);
            bool isComoTerminal = azar.Next(4) != 0;
            long registroEn = isTarde ? azar.Next(0, flujo.Length + 1) : 0;
            string cabecera = string.Create(CultureInfo.InvariantCulture, $"semilla={semilla} {configuracion} maxBytes={maxBytes} troceado={troceado} tarde={isTarde}@{registroEn} propio={isPropio} descarte={isDescarte} probLectura={probLectura} terminal={isComoTerminal} cr={e.IsConCr} flujo={flujo.Length} int={e.Interrupcion} {e.Descripcion} secretos=[{string.Join("|", e.Secretos.ConvertAll(s => Encoding.UTF8.GetString(s)))}]");

            SecretosSesion sesion = new();
            BufferSalida salida = new(isDescarte ? 1 : 64 * 1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            bool isRegistrado = false;
            void Registrar()
            {
                if (isRegistrado)
                    return;
                isRegistrado = true;
                foreach (byte[] s in e.Secretos)
                {
                    _ = sesion.Registrar(s);
                    if (isPropio)
                        _ = salida.RegistrarSecreto(s);
                }
            }

            long dado = 0;
            StringBuilder texto = new();
            bool hasDescartados = false;
            string? fallo = null;
            void Fuga(string donde, PaginaSalida p, long desde)
            {
                if (fallo is null && configuracion.Modo == 'A' && HasMayuscula(p.Texto))
                    fallo = string.Create(CultureInfo.InvariantCulture, $"FUGA {donde} desde={desde} pagina=[{p.Desde},{p.Siguiente}) fin={p.Fin} texto=«{Recorte(p.Texto)}» :: {cabecera}");
            }

            void LeerEnOrden(bool isFinal)
            {
                PaginaSalida p = PaginadorSalida.Leer(salida, dado, maxBytes, isFinal, isComoTerminal);
                Fuga(isFinal ? "orden-final" : "orden", p, dado);
                hasDescartados |= p.HasDatosDescartados;
                if (p.Siguiente < p.Desde || p.Siguiente > p.Fin)
                    fallo ??= string.Create(CultureInfo.InvariantCulture, $"RANGO pagina=[{p.Desde},{p.Siguiente}) fin={p.Fin} :: {cabecera}");
                if (p.Desde > dado && !p.HasDatosDescartados)
                    fallo ??= string.Create(CultureInfo.InvariantCulture, $"HUECO desde lo dado {dado}: la página empieza en {p.Desde} sin decir descarte :: {cabecera}");
                _ = texto.Append(p.Texto);
                if (p.Siguiente > dado)
                    dado = p.Siguiente;
            }

            void LeerSuelta(bool isFinal)
            {
                long fin = salida.Longitud;
                long desde = azar.Next(3) == 0 ? fin + azar.Next(0, 50) : azar.NextInt64(0, Math.Max(1, fin + 1));
                int mb = azar.Next(3) == 0 ? tamanos[azar.Next(tamanos.Length)] : maxBytes;
                PaginaSalida p = PaginadorSalida.Leer(salida, desde, mb, isFinal, isComoTerminal);
                Fuga("suelta", p, desde);
                // Una cadena desde ahí: cada página siguiente empieza en el siguienteByte de la anterior.
                for (int i = 0; i < 3 && p.HasMas && p.Siguiente > desde; i++)
                {
                    desde = p.Siguiente;
                    p = PaginadorSalida.Leer(salida, desde, mb, isFinal, isComoTerminal);
                    Fuga("cadena", p, desde);
                }
            }

            int escrito = 0;
            if (!isTarde)
                Registrar();
            bool isInterrumpido = false;
            while (escrito < flujo.Length || (e.Interrupcion == escrito && !isInterrumpido))
            {
                if (e.Interrupcion == escrito && !isInterrumpido)
                {
                    Registrar();
                    salida.MarcarInterrupcion();
                    isInterrumpido = true;
                    continue;
                }

                int trozo = troceado switch
                {
                    0 => flujo.Length,
                    1 => 1,
                    2 => 7,
                    3 => azar.Next(1, 40),
                    _ => azar.Next(1, 5000)
                };
                trozo = Math.Min(trozo, flujo.Length - escrito);
                if (e.Interrupcion is { } punto && !isInterrumpido && escrito < punto)
                    trozo = (int)Math.Min(trozo, punto - escrito);
                if (!isRegistrado && escrito < registroEn)
                    trozo = (int)Math.Min(trozo, registroEn - escrito);
                salida.Escribir(flujo.AsSpan(escrito, trozo));
                escrito += trozo;
                if (!isRegistrado && escrito >= registroEn)
                    Registrar();
                if (isRegistrado && probLectura > 0 && azar.Next(4) < probLectura)
                {
                    LeerEnOrden(false);
                    if (azar.Next(3) == 0)
                        LeerSuelta(false);
                }
            }

            Registrar();
            salida.Cerrar();
            for (int vueltas = 0; ; vueltas++)
            {
                long antes = dado;
                PaginaSalida p = PaginadorSalida.Leer(salida, dado, maxBytes, true, isComoTerminal);
                Fuga("orden-final", p, dado);
                hasDescartados |= p.HasDatosDescartados;
                if (p.Desde > dado && !p.HasDatosDescartados)
                    fallo ??= string.Create(CultureInfo.InvariantCulture, $"HUECO final desde lo dado {dado}: la página empieza en {p.Desde} sin decir descarte :: {cabecera}");
                _ = texto.Append(p.Texto);
                dado = Math.Max(dado, p.Siguiente);
                if (!p.HasMas)
                {
                    if (p.Fin != flujo.Length)
                        fallo ??= string.Create(CultureInfo.InvariantCulture, $"FIN {p.Fin} != {flujo.Length} :: {cabecera}");
                    break;
                }

                if (dado == antes || vueltas > 2_000_000)
                {
                    fallo ??= string.Create(CultureInfo.InvariantCulture, $"ATASCO en {dado} de {p.Fin} (página [{p.Desde},{p.Siguiente}) «{Recorte(p.Texto)}») :: {cabecera}");
                    break;
                }
            }

            for (int i = 0; i < 6; i++)
                LeerSuelta(true);

            string todo = texto.ToString();
            if (fallo is null && !hasDescartados && !isDescarte && !e.IsConCr)
            {
                // Cobertura: las fichas, una vez y en orden.
                int esperada = 0;
                foreach (Match m in Ficha().Matches(todo))
                {
                    int k = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (k != esperada)
                    {
                        fallo = string.Create(CultureInfo.InvariantCulture, $"COBERTURA ficha {k} donde tocaba {esperada} de {e.Fichas} :: {cabecera}");
                        break;
                    }

                    esperada++;
                }

                if (fallo is null && esperada != e.Fichas)
                    fallo = string.Create(CultureInfo.InvariantCulture, $"COBERTURA faltan fichas: {esperada} de {e.Fichas} :: {cabecera}");
                if (fallo is null && todo.Contains('�', StringComparison.Ordinal))
                    fallo = $"UTF8 partido en la lectura en orden :: {cabecera}";
                if (fallo is null)
                    foreach (string senuelo in e.Senuelos)
                        if (!todo.Contains(senuelo, StringComparison.Ordinal))
                        {
                            fallo = $"SENUELO tapado o perdido «{senuelo}» :: {cabecera}";
                            break;
                        }
            }

            if (fallo is null && configuracion.Modo == 'B')
                foreach (byte[] s in e.Secretos)
                    if (todo.Contains(Encoding.UTF8.GetString(s), StringComparison.Ordinal))
                        fallo = $"FUGA-B secreto entero en lo dado en orden :: {cabecera}";

            // D: el cierre de la sesión sella la salida y libera los secretos; lo que se lee después no busca nada.
            if (fallo is null)
            {
                string abierta = LeerEntera(salida, maxBytes, isComoTerminal: false);
                PaginadorSalida.Sellar(salida);
                sesion.Liberar();
                string cerrada = LeerEntera(salida, maxBytes, isComoTerminal: false);
                string? fuga = FugaEnTexto(cerrada, configuracion.Modo, e.Secretos) ?? FugaEnTexto(LeerEntera(salida, maxBytes, isComoTerminal), configuracion.Modo, e.Secretos);
                if (fuga is not null)
                    fallo = $"FUGA-SELLO {fuga} (abierta: {FugaEnTexto(abierta, configuracion.Modo, e.Secretos) ?? "sin fuga"}) :: {cabecera}";
                else if (PrimeraDiferencia(Piezas(abierta), Piezas(cerrada)) is { } diferencia)
                    fallo = $"SELLO distinto {diferencia} :: {cabecera}";
            }

            return fallo;
        }

        // La salida terminada entera, leída en orden desde 0.
        private static string LeerEntera(BufferSalida salida, int maxBytes, bool isComoTerminal)
        {
            StringBuilder texto = new();
            long desde = 0;
            for (int vueltas = 0; vueltas < 100_000; vueltas++)
            {
                PaginaSalida p = PaginadorSalida.Leer(salida, desde, maxBytes, isFinalizada: true, isComoTerminal);
                _ = texto.Append(p.Texto);
                if (!p.HasMas || p.Siguiente <= desde)
                    break;
                desde = p.Siguiente;
            }

            return texto.ToString();
        }

        // Dónde se ve un secreto en 'texto' (con las marcas como '#'), con lo de alrededor, o null: en A, la primera mayúscula; en
        // B, la primera aparición entera de un secreto.
        private static string? FugaEnTexto(string texto, char modo, List<byte[]> secretos)
        {
            string sinMarcas = texto.Replace(TapadoSecretos.Marca, "#", StringComparison.Ordinal);
            int donde = -1;
            if (modo == 'A')
                donde = sinMarcas.AsSpan().IndexOfAnyInRange('A', 'Z');
            else
                foreach (byte[] s in secretos)
                {
                    int i = sinMarcas.IndexOf(Encoding.UTF8.GetString(s), StringComparison.Ordinal);
                    if (i >= 0 && (donde < 0 || i < donde))
                        donde = i;
                }

            return donde < 0 ? null : string.Create(CultureInfo.InvariantCulture, $"en {donde} de {sinMarcas.Length}: «{Alrededor(sinMarcas, donde)}»");
        }

        // Las fichas, los señuelos y las marcas de 'texto', en orden, con cada racha de marcas seguidas como una.
        private static List<string> Piezas(string texto)
        {
            List<string> piezas = [];
            foreach (Match m in Pieza().Matches(texto))
                if (!(m.Value == TapadoSecretos.Marca && piezas.Count > 0 && piezas[^1] == TapadoSecretos.Marca))
                    piezas.Add(m.Value);
            return piezas;
        }

        // La primera pieza en que difieren 'a' y 'b', con las de alrededor en cada una; null si son iguales.
        private static string? PrimeraDiferencia(List<string> a, List<string> b)
        {
            int i = 0;
            while (i < a.Count && i < b.Count && a[i] == b[i])
                i++;
            if (i == a.Count && i == b.Count)
                return null;
            string Entorno(List<string> piezas) => string.Concat(piezas.Skip(Math.Max(0, i - 3)).Take(7));
            return string.Create(CultureInfo.InvariantCulture, $"en la pieza {i} (de {a.Count} y {b.Count}): abierta «{Entorno(a)}», cerrada «{Entorno(b)}»");
        }

        private static string Alrededor(string t, int i)
        {
            int desde = Math.Max(0, i - 70);
            return Recorte(t[desde..Math.Min(t.Length, i + 70)]);
        }



        private static string Recorte(string t) => (t.Length > 160 ? t[..80] + "…" + t[^80..] : t).Replace("\u001b", "\\e", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\u0007", "\\a", StringComparison.Ordinal);
    }
}

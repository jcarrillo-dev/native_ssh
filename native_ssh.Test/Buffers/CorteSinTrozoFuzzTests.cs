using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Buffers
{
    // Ningún corte, recorte ni limpieza de native_ssh deja salir un secreto de ssh_input de la sesión, ni entero ni en trozo:
    // un fuzz determinista (semilla fija en cada prueba) de los sitios que cortan o limpian lo que dio el servidor, con los
    // secretos de los informes (autosolapados, uno principio de otro, encadenados, repetidos de más de 28 bytes, uno dentro de
    // otro y partidos por una secuencia de escape o un control). Solo se insertan secretos enteros entre relleno de un alfabeto
    // que ningún secreto usa: cualquier trozo de 4 o más caracteres de un secreto en lo que sale (quitadas las marcas enteras)
    // lo dejó native_ssh. Ninguno lanza (un comando que terminó con 0 no puede quedar en Error por el tapado), ninguno parte la
    // marca, y cada uno conserva lo que no es secreto: devolver menos de lo que toca no vale como arreglo.
    public sealed class CorteSinTrozoFuzzTests
    {
        private const string Relleno = ".~#=%+,/";

        private static readonly string[][] Familias =
        [
            ["s3cr3ts", "aX9kLm7Qa"],
            ["hunter2", "hunter2-prod-2024"],
            ["ClaveAdminA", "AlphaKey99"],
            ["TOK_SEC_BloqueSecreto00_BloqueSecreto01_BloqueSecreto02_FIN!"],
            ["ClaveAdmin", "AdminRoot99"],
            ["LONGPREFIX_XYZW_tail", "XYZW"],
            ["abababab", "bababa"],
            ["aba123aba"],
            ["clave€ñandú😀Q"],
        ];

        // Entre fichas: lo que ningún sitio que cita sin limpiar convierte en parte de un secreto.
        private static readonly string[] Escapes = ["\u001b[0m", "\u001b[1;31m", "\u001b", "\u001b[", "\u001b[1;", "\u001b]0;t\u0007", "\u001b(", "\u001b(B", "\u0007", "\u001b\\"];

        // Dentro de un secreto (solo para los sitios que limpian): lo que quitan LimpiarAnsi, el quitado de controles de
        // RespuestaSinBash o Sanear, y con lo que el secreto se recompone al limpiar.
        private static readonly string[] Partidores = ["\u001b[0m", "\u001b[1;31m", "\u0007", "\u001b]0;t\u0007"];
        private static readonly string[] PartidoresControl = ["\u0007", "\u001b", "\u0001", "\u007f", "\u0085"];
        private static readonly string[] PartidoresSaneado = ["\u0007", "\u0001", "«", "»", "​", "­"];

        private static SecretosSesion Sesion(string[] secretos)
        {
            SecretosSesion sesion = new();
            foreach (string secreto in secretos)
                _ = sesion.Registrar(Encoding.UTF8.GetBytes(secreto));
            return sesion;
        }

        // 'fichas' piezas al azar: un secreto entero (partido o no por uno de 'partidores', también en las familias con un
        // secreto dentro de otro: partido el largo por algo que la limpieza quita, el corto queda entero dentro, y las dos
        // búsquedas sobre el original los tapan a los dos; antes se tapaba el corto antes de limpiar y el largo ya no se
        // recomponía, y esas familias no se partían), una secuencia de escape, un salto (con isSaltos) o una tirada de relleno.
        private static string Generar(Random azar, string[] secretos, int fichas, bool isSaltos, string[]? partidores = null, string[]? escapes = null)
        {
            StringBuilder texto = new();
            for (int i = 0; i < fichas; i++)
            {
                int tirada = azar.Next(100);
                if (tirada < 20)
                {
                    string secreto = secretos[azar.Next(secretos.Length)];
                    if (partidores is not null && azar.Next(3) == 0)
                    {
                        int corte = 1 + azar.Next(secreto.Length - 1);
                        if (char.IsLowSurrogate(secreto[corte]))
                            corte--;
                        // Con '~' delante (relleno, y byte final de una CSI): una secuencia a medias de delante no se come la primera
                        // letra del secreto partido. Las dos cosas juntas son dos transformaciones del programa (límite escrito); la
                        // secuencia a medias delante de un secreto entero la prueban las fichas sin partir.
                        _ = texto.Append('~').Append(secreto.AsSpan(0, corte)).Append(partidores[azar.Next(partidores.Length)]).Append(secreto.AsSpan(corte));
                    }
                    else
                        _ = texto.Append(secreto);
                }
                else
                    _ = tirada < 40 ? texto.Append((escapes ?? Escapes)[azar.Next((escapes ?? Escapes).Length)])
                        : tirada < 45 && isSaltos ? texto.Append('\n')
                        : texto.Append(Relleno[azar.Next(Relleno.Length)], azar.Next(1, 12));
            }

            return texto.ToString();
        }

        // El trozo más largo (de 4 caracteres o más) de un secreto que queda en 'texto' fuera de las marcas enteras, o null.
        internal static string? Trozo(string texto, string[] secretos)
        {
            string sinMarcas = texto.Replace(TapadoSecretos.Marca, "\u0001", StringComparison.Ordinal);
            string mayor = string.Empty;
            foreach (string secreto in secretos)
                for (int inicio = 0; inicio < secreto.Length; inicio++)
                    for (int largo = secreto.Length - inicio; largo > mayor.Length && largo >= 4; largo--)
                        if (sinMarcas.Contains(secreto.AsSpan(inicio, largo), StringComparison.Ordinal))
                        {
                            mayor = secreto.Substring(inicio, largo);
                            break;
                        }

            return mayor.Length >= 4 ? mayor : null;
        }

        // Un trozo de la marca (6 caracteres o más) fuera de las marcas enteras: la marca no se parte nunca.
        internal static bool IsMarcaPartida(string texto)
        {
            string sinMarcas = texto.Replace(TapadoSecretos.Marca, "\u0001", StringComparison.Ordinal);
            for (int inicio = 0; inicio + 6 <= TapadoSecretos.Marca.Length; inicio++)
                if (sinMarcas.Contains(TapadoSecretos.Marca.AsSpan(inicio, 6), StringComparison.Ordinal))
                    return true;
            return false;
        }

        private static int Rellenos(ReadOnlySpan<char> texto)
        {
            int cuenta = 0;
            foreach (char caracter in texto)
                if (Relleno.Contains(caracter, StringComparison.Ordinal))
                    cuenta++;
            return cuenta;
        }

        private static string Visible(string texto) => texto.Replace("\u001b", "\\e", StringComparison.Ordinal).Replace("\u0007", "\\a", StringComparison.Ordinal);

        private static void SinFallos(List<string> fallos, int iteraciones) =>
            fallos.Should().BeEmpty($"de {iteraciones} iteraciones, {fallos.Count} fallaron; las primeras:\n{string.Join("\n", fallos.Take(6))}");

        // El stderr de un canal cortado por el servidor en cualquier byte (sin su línea de fin: IsErroresIncompletos): lo que se
        // cita no deja ver el principio de un secreto, ni le quita el final a uno entero, y conserva todo lo de antes de la duda.
        [Fact]
        public void DepurarErrores_StderrCortadoEnCualquierByte_SinTrozoNiExcepcion()
        {
            Random azar = new(19001);
            List<string> fallos = [];
            const int Iteraciones = 8000;
            for (int it = 0; it < Iteraciones; it++)
            {
                string[] secretos = Familias[azar.Next(Familias.Length)];
                SecretosSesion sesion = Sesion(secretos);
                byte[] todo = Encoding.UTF8.GetBytes(Generar(azar, secretos, azar.Next(1, 30), isSaltos: true));
                int corte = azar.Next(todo.Length + 1);
                byte[] errores = todo[..corte];
                try
                {
                    ResultadoCanalExec resultado = new(1, null, ReadOnlyMemory<byte>.Empty, errores, false) { IsErroresIncompletos = true };
                    string citado = HerramientasSsh.DepurarErrores(resultado, sesion).Citado;
                    int seguro = Math.Max(0, corte - sesion.MaxBytes);
                    if (Trozo(citado, secretos) is { } trozo)
                        fallos.Add($"it={it} trozo «{trozo}» en «{Visible(citado)}» de «{Visible(Encoding.UTF8.GetString(errores))}»");
                    else if (IsMarcaPartida(citado))
                        fallos.Add($"it={it} marca partida en «{Visible(citado)}»");
                    else if (Rellenos(citado) < Rellenos(Encoding.UTF8.GetString(errores, 0, seguro)))
                        fallos.Add($"it={it} perdió texto que no era secreto: «{Visible(citado)}» de «{Visible(Encoding.UTF8.GetString(errores))}»");
                }
                catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                {
                    fallos.Add($"it={it} {ex.GetType().Name}: {ex.Message} con «{Visible(Encoding.UTF8.GetString(errores))}»");
                }
            }

            SinFallos(fallos, Iteraciones);
        }

        // El guion de la vista previa de guardarSalida (SalidaGuardada.ScriptVistaPrevia), emulado: las 5 primeras líneas, sin lo
        // de antes de su último CR seguido de otro byte, cada una cortada a 513 bytes, y como mucho 2570 bytes.
        private static byte[] GuionVistaPrevia(byte[] archivo, out long lineas, out bool isSinSaltoFinal)
        {
            List<byte[]> todas = [];
            int desde = 0;
            for (int i = 0; i < archivo.Length; i++)
                if (archivo[i] == (byte)'\n')
                {
                    todas.Add(archivo[desde..i]);
                    desde = i + 1;
                }

            isSinSaltoFinal = desde < archivo.Length;
            if (isSinSaltoFinal)
                todas.Add(archivo[desde..]);
            lineas = todas.Count;
            using MemoryStream vista = new();
            foreach (byte[] entera in todas.Take(SalidaGuardada.LineasVistaPrevia))
            {
                byte[] linea = entera;
                for (int i = linea.Length - 2; i >= 0; i--)
                    if (linea[i] == (byte)'\r' && linea[i + 1] != (byte)'\r')
                    {
                        linea = linea[(i + 1)..];
                        break;
                    }

                vista.Write(linea, 0, Math.Min(linea.Length, SalidaGuardada.MaxBytesLineaVistaPrevia + 1));
                vista.WriteByte((byte)'\n');
            }

            byte[] bytes = vista.ToArray();
            return bytes.Length > SalidaGuardada.MaxBytesVistaPrevia ? bytes[..SalidaGuardada.MaxBytesVistaPrevia] : bytes;
        }

        // La vista previa de guardarSalida (líneas alrededor del corte de 512/513 bytes, con secuencias de escape entre las
        // fichas y dentro de los secretos): sin trozo, sin excepción, y cada línea empieza por lo que empezaba.
        [Fact]
        public void VistaPreviaGuardarSalida_LineasAlrededorDelCorte_SinTrozoNiExcepcion()
        {
            Random azar = new(19002);
            List<string> fallos = [];
            const int Iteraciones = 8000;
            for (int it = 0; it < Iteraciones; it++)
            {
                string[] secretos = Familias[azar.Next(Familias.Length)];
                StringBuilder archivo = new();
                int lineasArchivo = azar.Next(1, 7);
                int primerRelleno = 0;
                for (int k = 0; k < lineasArchivo; k++)
                {
                    int relleno = azar.Next(3) == 0 ? azar.Next(1, 60) : azar.Next(430, 530);
                    if (k == 0)
                        primerRelleno = relleno;
                    _ = archivo.Append(Relleno[azar.Next(Relleno.Length)], relleno).Append(Generar(azar, secretos, azar.Next(1, 8), isSaltos: false, Partidores));
                    if (k < lineasArchivo - 1 || azar.Next(2) == 0)
                        _ = archivo.Append('\n');
                }

                byte[] vista = GuionVistaPrevia(Encoding.UTF8.GetBytes(archivo.ToString()), out long lineas, out bool isSinSalto);
                // A veces el guion dice que la última línea llegó cortada por lo que lee (CodigoVistaPreviaCortada).
                bool isCortadaAlFinal = azar.Next(4) == 0;
                try
                {
                    string texto = SalidaGuardada.ComponerVistaPrevia(vista, lineas, isSinSalto, isCortadaAlFinal, Sesion(secretos));
                    string principio = archivo.ToString(0, Math.Min(primerRelleno, 400));
                    if (Trozo(texto, secretos) is { } trozo)
                        fallos.Add($"it={it} trozo «{trozo}» en «{Visible(texto)}» de «{Visible(Encoding.UTF8.GetString(vista))}»");
                    else if (IsMarcaPartida(texto))
                        fallos.Add($"it={it} marca partida en «{Visible(texto)}»");
                    else if (!texto.StartsWith(principio, StringComparison.Ordinal))
                        fallos.Add($"it={it} no empieza por lo que empezaba: «{Visible(texto)}» de «{Visible(Encoding.UTF8.GetString(vista))}»");
                }
                catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                {
                    fallos.Add($"it={it} {ex.GetType().Name}: {ex.Message} con «{Visible(Encoding.UTF8.GetString(vista))}»");
                }
            }

            SinFallos(fallos, Iteraciones);
        }

        // El archivo local de ssh_logs con guardarLocal, escrito por trozos de 1 a 40 bytes (las lecturas del canal): sin tope,
        // es lo mismo que tapar el log entero de una vez (TapadoSecretos.ATexto); con tope, sin trozo y sin la marca partida.
        [Fact]
        public void TopeLogLocal_EscrituraPorTrozos_IgualQueTaparDeUnaVez()
        {
            Random azar = new(19003);
            List<string> fallos = [];
            const int Iteraciones = 8000;
            for (int it = 0; it < Iteraciones; it++)
            {
                string[] secretos = Familias[azar.Next(Familias.Length)];
                SecretosSesion sesion = Sesion(secretos);
                byte[] log = Encoding.UTF8.GetBytes(Generar(azar, secretos, azar.Next(1, 60), isSaltos: true));
                bool isConTope = azar.Next(3) == 0;
                long tope = isConTope ? azar.Next(1, log.Length + 40) : long.MaxValue;
                try
                {
                    using MemoryStream archivo = new();
                    HerramientasSsh.TopeLogLocal flujo = new(archivo, tope, [], string.Empty, sesion);
                    for (int desde = 0; desde < log.Length;)
                    {
                        int trozo = Math.Min(log.Length - desde, azar.Next(1, 41));
                        flujo.Write(log.AsSpan(desde, trozo));
                        desde += trozo;
                    }

                    flujo.Cerrar();
                    string escrito = Encoding.UTF8.GetString(archivo.ToArray());
                    string deUnaVez = TapadoSecretos.ATexto(log, sesion, out _);
                    flujo.Borrar();
                    if (Trozo(escrito, secretos) is { } trozoSecreto)
                        fallos.Add($"it={it} tope={tope} trozo «{trozoSecreto}» en «{Visible(escrito)}»");
                    else if (IsMarcaPartida(escrito))
                        fallos.Add($"it={it} tope={tope} marca partida en «{Visible(escrito)}»");
                    else if (!isConTope && !string.Equals(escrito, deUnaVez, StringComparison.Ordinal))
                        fallos.Add($"it={it} distinto de taparlo de una vez: «{Visible(escrito)}» frente a «{Visible(deUnaVez)}»");
                }
                catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                {
                    fallos.Add($"it={it} {ex.GetType().Name}: {ex.Message} con «{Visible(Encoding.UTF8.GetString(log))}»");
                }
            }

            SinFallos(fallos, Iteraciones);
        }

        // Lo retenido entre escrituras no crece sin tope: 1 MiB de un secreto que se solapa consigo mismo, por trozos, es una
        // sola marca, como tapado de una vez.
        [Fact]
        public void TopeLogLocal_UnSecretoQueSeSolapaRepetidoUnMiB_UnaSolaMarca()
        {
            // Arrange
            SecretosSesion sesion = Sesion(["abababab"]);
            byte[] bloque = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("ab", 500)));
            using MemoryStream archivo = new();
            HerramientasSsh.TopeLogLocal flujo = new(archivo, long.MaxValue, [], string.Empty, sesion);

            // Act
            for (int i = 0; i < 1024; i++)
                flujo.Write(bloque);
            flujo.Cerrar();

            // Assert
            _ = Encoding.UTF8.GetString(archivo.ToArray()).Should().Be(TapadoSecretos.Marca);
            flujo.Borrar();
        }

        // La línea del shell o del canal que dice que falta bash (RespuestaSinBash), con controles dentro de un secreto: al
        // quitarlos, el secreto se recompone y el corte a 300 caracteres no deja un trozo.
        [Fact]
        public void RespuestaSinBash_ControlesDentroDeUnSecreto_SinTrozo()
        {
            Random azar = new(19004);
            List<string> fallos = [];
            const int Iteraciones = 8000;
            ContextoTapado? anterior = ContextoTapado.Actual;
            try
            {
                for (int it = 0; it < Iteraciones; it++)
                {
                    string[] secretos = Familias[azar.Next(Familias.Length)];
                    ContextoTapado.Actual = new ContextoTapado();
                    ContextoTapado.Anotar(Sesion(secretos));
                    string linea = "ash: bash: not found - " + new string(Relleno[azar.Next(Relleno.Length)], azar.Next(230, 300)) + Generar(azar, secretos, azar.Next(1, 10), isSaltos: false, PartidoresControl, PartidoresControl);
                    try
                    {
                        string limpia = RespuestaSinBash.Limpiar(linea);
                        if (Trozo(limpia, secretos) is { } trozo)
                            fallos.Add($"it={it} trozo «{trozo}» en «{Visible(limpia)}»");
                        else if (IsMarcaPartida(limpia))
                            fallos.Add($"it={it} marca partida en «{Visible(limpia)}»");
                        else if (!limpia.StartsWith("ash: bash: not found - ", StringComparison.Ordinal))
                            fallos.Add($"it={it} perdió el principio: «{Visible(limpia)}»");
                    }
                    catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                    {
                        fallos.Add($"it={it} {ex.GetType().Name}: {ex.Message} con «{Visible(linea)}»");
                    }
                }
            }
            finally
            {
                ContextoTapado.Actual = anterior;
            }

            SinFallos(fallos, Iteraciones);
        }

        // Un valor del servidor saneado para citarlo (HerramientasSsh.Sanear: sin controles, sin formatos ni «», acotado a 200
        // caracteres), con lo que quita dentro de un secreto: el recorte no deja un trozo del secreto recompuesto.
        [Fact]
        public void Sanear_LoQueQuitaDentroDeUnSecreto_SinTrozo()
        {
            Random azar = new(19005);
            List<string> fallos = [];
            const int Iteraciones = 8000;
            ContextoTapado? anterior = ContextoTapado.Actual;
            try
            {
                for (int it = 0; it < Iteraciones; it++)
                {
                    string[] secretos = Familias[azar.Next(Familias.Length)];
                    ContextoTapado.Actual = new ContextoTapado();
                    ContextoTapado.Anotar(Sesion(secretos));
                    int relleno = azar.Next(140, 205);
                    string valor = new string(Relleno[azar.Next(Relleno.Length)], relleno) + Generar(azar, secretos, azar.Next(1, 10), isSaltos: false, PartidoresSaneado, PartidoresSaneado);
                    try
                    {
                        string saneado = HerramientasSsh.Sanear(valor);
                        if (Trozo(saneado, secretos) is { } trozo)
                            fallos.Add($"it={it} trozo «{trozo}» en «{Visible(saneado)}»");
                        else if (IsMarcaPartida(saneado))
                            fallos.Add($"it={it} marca partida en «{Visible(saneado)}»");
                        else if (!saneado.StartsWith(valor[..Math.Min(relleno, 120)], StringComparison.Ordinal))
                            fallos.Add($"it={it} perdió el principio: «{Visible(saneado)}»");
                    }
                    catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                    {
                        fallos.Add($"it={it} {ex.GetType().Name}: {ex.Message} con «{Visible(valor)}»");
                    }
                }
            }
            finally
            {
                ContextoTapado.Actual = anterior;
            }

            SinFallos(fallos, Iteraciones);
        }

        // Un texto del servidor que se cita escapado y acotado (HerramientasSsh.CitarTextoCortoServidor, como los textos libres de
        // los errores), con controles sueltos (también un ESC, que con la letra de detrás sería una secuencia de dos bytes) o
        // secuencias de escape enteras dentro de un secreto: el tapado de antes de escapar los ve a través y no queda un trozo.
        [Fact]
        public void TextoCitadoEscapado_ControlesOSecuenciasDentroDeUnSecreto_SinTrozo()
        {
            Random azar = new(19007);
            List<string> fallos = [];
            const int Iteraciones = 8000;
            string[] partidores = [.. PartidoresControl, "\u001b[0m", "\u001b[1;31m", "\u001b]0;t\u0007"];
            ContextoTapado? anterior = ContextoTapado.Actual;
            try
            {
                for (int it = 0; it < Iteraciones; it++)
                {
                    string[] secretos = Familias[azar.Next(Familias.Length)];
                    ContextoTapado.Actual = new ContextoTapado();
                    ContextoTapado.Anotar(Sesion(secretos));
                    string texto = "error: " + new string(Relleno[azar.Next(Relleno.Length)], azar.Next(180, 250)) + Generar(azar, secretos, azar.Next(1, 10), isSaltos: false, partidores, partidores);
                    try
                    {
                        string citado = HerramientasSsh.CitarTextoCortoServidor(texto);
                        if (Trozo(citado, secretos) is { } trozo)
                            fallos.Add($"it={it} trozo «{trozo}» en «{Visible(citado)}»");
                        else if (IsMarcaPartida(citado))
                            fallos.Add($"it={it} marca partida en «{Visible(citado)}»");
                        else if (!citado.StartsWith("error: ", StringComparison.Ordinal))
                            fallos.Add($"it={it} perdió el principio: «{Visible(citado)}»");
                    }
                    catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                    {
                        fallos.Add($"it={it} {ex.GetType().Name}: {ex.Message} con «{Visible(texto)}»");
                    }
                }
            }
            finally
            {
                ContextoTapado.Actual = anterior;
            }

            SinFallos(fallos, Iteraciones);
        }

        // La vista previa del archivo local de guardarLocal (sus últimas líneas, cortadas a 512 caracteres), con los secretos
        // en el archivo tal cual (uno que llegó con ssh_input después de escribirlo): el corte en bytes de antes de taparla no
        // parte ninguno, tampoco con marcas que encogen la línea (secretos de más de 28 bytes repetidos). Por reflexión: es el
        // método que compone la vista previa, sin el resto de ssh_logs.
        [Fact]
        public void VistaPreviaLogLocal_LineasLargasConSecretosRepetidos_SinTrozo()
        {
            MethodInfo vistaPrevia = typeof(HerramientasSsh).GetMethod("VistaPreviaLogLocal", BindingFlags.NonPublic | BindingFlags.Static)!;
            // Con un secreto de 188 bytes además: las marcas de los de más de 28 encogen la línea al taparla.
            string[][] familias = [.. Familias, ["TOK_SEC_" + string.Concat(Enumerable.Range(0, 11).Select(i => $"BloqueSecreto{i:D2}_")) + "FIN!"]];
            Random azar = new(19006);
            List<string> fallos = [];
            const int Iteraciones = 1500;
            string directorio = Directory.CreateTempSubdirectory("ns_vistalocal_").FullName;
            string ruta = Path.Combine(directorio, "log");
            try
            {
                for (int it = 0; it < Iteraciones; it++)
                {
                    string[] secretos = familias[azar.Next(familias.Length)];
                    StringBuilder log = new();
                    bool isLineaUnica = azar.Next(15) == 0;
                    if (isLineaUnica)
                        _ = log.Append(Relleno[0], 70_000);
                    int lineas = isLineaUnica ? 1 : azar.Next(1, 14);
                    for (int k = 0; k < lineas; k++)
                    {
                        _ = log.Append(Relleno[azar.Next(Relleno.Length)], azar.Next(1, 40)).Append(Generar(azar, secretos, azar.Next(1, 200), isSaltos: false));
                        _ = log.Append('\n');
                    }

                    byte[] bytes = Encoding.UTF8.GetBytes(log.ToString());
                    File.WriteAllBytes(ruta, bytes);
                    try
                    {
                        string vista = (string)vistaPrevia.Invoke(null, [ruta, (long)bytes.Length, Sesion(secretos)])!;
                        if (Trozo(vista, secretos) is { } trozo)
                            fallos.Add($"it={it} trozo «{trozo}» en «{Visible(vista)}»");
                        else if (IsMarcaPartida(vista))
                            fallos.Add($"it={it} marca partida en «{Visible(vista)}»");
                        else if (vista.Length == 0)
                            fallos.Add($"it={it} vista previa vacía");
                    }
                    catch (TargetInvocationException ex)
                    {
                        fallos.Add($"it={it} {ex.InnerException?.GetType().Name}: {ex.InnerException?.Message}");
                    }
                }
            }
            finally
            {
                File.Delete(ruta);
                Directory.Delete(directorio);
            }

            SinFallos(fallos, Iteraciones);
        }
    }
}

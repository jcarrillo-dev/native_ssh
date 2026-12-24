using System.Buffers;
using System.Text;
using NativeSsh.Buffers;

namespace NativeSsh.Protocolo.Salida
{
    public static class ConversorTexto
    {
        private static readonly SearchValues<byte> Especiales = SearchValues.Create("\u001B\r\u0007"u8);

        // Bytes de continuación UTF-8 (10xxxxxx) al principio: pertenecen a un carácter cortado por la página anterior.
        public static int ContarContinuacionesIniciales(ReadOnlySpan<byte> datos)
        {
            int cantidad = 0;
            while (cantidad < datos.Length && cantidad < 3 && (datos[cantidad] & 0xC0) == 0x80)
                cantidad++;
            return cantidad;
        }

        // Longitud máxima que no termina en mitad de una secuencia UTF-8.
        public static int AjustarFinUtf8(ReadOnlySpan<byte> datos)
        {
            int limite = Math.Max(0, datos.Length - 4);
            for (int i = datos.Length - 1; i >= limite; i--)
            {
                byte actual = datos[i];
                if ((actual & 0xC0) == 0x80)
                    continue;

                int necesarios = actual < 0x80 ? 1
                    : (actual & 0xE0) == 0xC0 ? 2
                    : (actual & 0xF0) == 0xE0 ? 3
                    : (actual & 0xF8) == 0xF0 ? 4
                    : 1;
                return datos.Length - i >= necesarios ? datos.Length : i;
            }

            return datos.Length;
        }

        // Quita secuencias CSI/OSC/charset, BEL y el CR de los CRLF. Un CR suelto se conserva, salvo con isComoTerminal (RC3,
        // lo que ve el cliente de ssh_exec): entonces se trata como en un terminal, y lo que se escribe tras él en la misma línea
        // sustituye a lo anterior (las barras de progreso de apt, dpkg o curl daban líneas de miles de caracteres). Un CR suelto
        // al final de los datos o seguido del salto de línea no borra nada (se quita): si lo que lo sigue llega en otro trozo,
        // no se puede deshacer lo ya entregado. No es un terminal completo: un texto más corto que el anterior no deja a la
        // vista el resto de este.
        // Una secuencia de escape nunca entra en una marca de un secreto tapado (SaltarEscape): la página lleva ya las marcas.
        public static int LimpiarAnsi(Span<byte> datos, bool isComoTerminal = false) => LimpiarAnsi(datos, isComoTerminal, []);

        // Como LimpiarAnsi, y en 'origen' (si no está vacío, tan largo como 'datos') el índice en 'datos' del que sale cada byte
        // que queda: lo que se encuentra en lo limpio se sabe qué ocupa en crudo (PaginadorSalida, que busca los secretos que
        // recompone la limpieza).
        internal static int LimpiarAnsi(Span<byte> datos, bool isComoTerminal, Span<int> origen)
        {
            int escritura = 0;
            int lectura = 0;
            int inicioLinea = 0;
            // Con isComoTerminal, un CR suelto deja el cursor al principio de la línea: lo siguiente que se escriba en ella la
            // sustituye; si lo siguiente es el salto de línea (p. ej. '\r\r\n'), la línea queda como estaba.
            bool isAlPrincipio = false;
            while (lectura < datos.Length)
            {
                int tramo = datos[lectura..].IndexOfAny(Especiales);
                if (tramo < 0)
                    tramo = datos.Length - lectura;

                if (tramo > 0)
                {
                    if (isAlPrincipio && datos[lectura] != (byte)'\n')
                        escritura = inicioLinea;
                    isAlPrincipio = false;
                    datos.Slice(lectura, tramo).CopyTo(datos[escritura..]);
                    if (!origen.IsEmpty)
                        for (int k = 0; k < tramo; k++)
                            origen[escritura + k] = lectura + k;
                    int salto = datos.Slice(escritura, tramo).LastIndexOf((byte)'\n');
                    if (salto >= 0)
                        inicioLinea = escritura + salto + 1;
                    escritura += tramo;
                    lectura += tramo;
                    continue;
                }

                byte actual = datos[lectura];
                bool isRetornoSuelto = actual == (byte)'\r' && (lectura + 1 >= datos.Length || datos[lectura + 1] != (byte)'\n');
                if (actual == 0x1B)
                    lectura = SaltarEscape(datos, lectura);
                else if (isRetornoSuelto && isComoTerminal)
                {
                    isAlPrincipio = true;
                    lectura++;
                }
                else if (isRetornoSuelto)
                {
                    if (!origen.IsEmpty)
                        origen[escritura] = lectura;
                    datos[escritura++] = datos[lectura++];
                }
                else
                    lectura++;
            }

            return escritura;
        }

        public static string ATexto(ReadOnlySpan<byte> datos) => Encoding.UTF8.GetString(datos);

        // 'crudo' en texto y limpio (LimpiarAnsi), con los secretos de 'secretos' tapados antes de limpiar: los que están en
        // crudo (una secuencia a medias justo delante de uno, como '\e' + su primera letra, se comería ese byte al limpiar y el
        // resto ya no se reconocería) y los que la limpieza recompone (uno con una secuencia en medio), buscados los dos sobre
        // el original (TapadoSecretos.TramosConLimpieza): buscar el segundo en lo ya tapado dejaba el resto de uno que llevaba
        // dentro al otro. Y otra vez en lo limpio, por lo que junta un CR tratado como en un terminal. La limpieza no entra en
        // las marcas (SaltarEscape). Con la sesión cerrada a mitad, todo es una marca (TapadoSecretos.ATexto).
        // Es la salida de las peticiones internas que citan los errores de las escrituras, de ssh_set_cwd y de las transferencias:
        // se tapa también con los secretos de las demás sesiones abiertas, en la misma búsqueda (TapadoSecretos.ConLasAbiertas).
        // Tapada solo con los de su sesión, un secreto de otra que llevaba dentro uno de esta quedaba partido por su marca, y su
        // resto salía en el error y en el log.
        public static string ATextoTapado(ReadOnlySpan<byte> crudo, SecretosSesion? secretos, bool isComoTerminal) =>
            TapadoSecretos.ConLasAbiertas(crudo, secretos, isComoTerminal, static (datos, sesiones, isTerminal) => ATextoTapado(datos, sesiones, isTerminal));

        private static string ATextoTapado(ReadOnlySpan<byte> crudo, SecretosSesion[] sesiones, bool isComoTerminal)
        {
            List<(byte[] Limpio, int[] Origen, int Limpios, QuitadoEnum Forma)>? variantes = TapadoSecretos.ConstruirVariantesDeTransformacion(crudo);
            List<(int Inicio, int Fin)> crudos = [];
            try
            {
                foreach (SecretosSesion sesion in sesiones)
                {
                    if (TapadoSecretos.TramosConLimpieza(crudo, sesion, out List<(int Inicio, int Fin)> suyos) == EstadoSecretosEnum.Liberados)
                        return TapadoSecretos.Marca;
                    crudos.AddRange(suyos);
                }

                List<(int Inicio, int Fin)> unionCruda = TapadoSecretos.Juntar(crudos);
                List<(int Inicio, int Fin)> extras = [];
                foreach (SecretosSesion sesion in sesiones)
                {
                    if (TapadoSecretos.TramosAntesDeTransformar(crudo, sesion, variantes, out List<(int Inicio, int Fin)> transformados, unionCruda) == EstadoSecretosEnum.Liberados)
                        return TapadoSecretos.Marca;
                    extras.AddRange(transformados);
                }

                if (extras.Count > 0)
                {
                    extras.AddRange(unionCruda);
                    crudos = TapadoSecretos.Juntar(extras);
                }
                else
                    crudos = unionCruda;
            }
            finally
            {
                TapadoSecretos.DevolverVariantes(variantes);
            }

            using BufferAlquilado conMarcas = new(Math.Max(1, crudo.Length + (crudos.Count * TapadoSecretos.MarcaUtf8.Length)));
            int escritos = TapadoSecretos.PonerMarcas(crudo, crudos, conMarcas.Span);
            int limpios = LimpiarAnsi(conMarcas.Span[..escritos], isComoTerminal);
            // Lo que queda tras limpiar sale del original quitando lo que la limpieza quita (y, con un CR de terminal, lo de la línea
            // que va delante de él): las variantes del original, que ya lo quitan, vieron todo lo que eso puede recomponer, y aquí
            // basta buscar los secretos enteros, como antes.
            return TapadoSecretos.ATexto(conMarcas.Span[..limpios], sesiones, out _);
        }

        // Hasta dónde llega la secuencia de escape que empieza en 'inicio' (CSI, OSC, juego de caracteres o de dos bytes). Si
        // una marca de un secreto tapado (TapadoSecretos.MarcaUtf8, que el paginador pone antes de limpiar) empieza antes de
        // que la secuencia termine, la secuencia termina justo antes de ella: se quita lo de antes y la marca queda entera.
        // Antes, un ESC suelto del servidor justo antes del eco de un secreto se comía su principio ('\e' + '[n' es una CSI, como
        // '\e[1;' + '[', y '\e(' se comía el '['), y ese trozo no llevaba el aviso de la respuesta ni lo paraba el rechazo de las
        // escrituras; una OSC sin terminar ('\e]0;…') se comía la marca entera, con lo que la seguía.
        internal static int SaltarEscape(ReadOnlySpan<byte> datos, int inicio)
        {
            int i = inicio + 1;
            if (i >= datos.Length || IsMarcaEn(datos, i))
                return i;

            byte tipo = datos[i];
            if (tipo == (byte)'[')
            {
                for (i++; i < datos.Length; i++)
                    if (IsMarcaEn(datos, i))
                        return i;
                    else if (datos[i] is >= 0x40 and <= 0x7E)
                        return i + 1;

                return i;
            }

            if (tipo == (byte)']')
            {
                for (i++; i < datos.Length; i++)
                    if (IsMarcaEn(datos, i))
                        return i;
                    else if (datos[i] == 0x07)
                        return i + 1;
                    else if (datos[i] == 0x1B && i + 1 < datos.Length && datos[i + 1] == (byte)'\\')
                        return i + 2;

                return i;
            }

            bool isJuego = tipo is (byte)'(' or (byte)')' or (byte)'*' or (byte)'+';
            return !isJuego || IsMarcaEn(datos, i + 1) ? i + 1 : Math.Min(i + 2, datos.Length);
        }

        // Si en 'posicion' empieza una marca de un secreto tapado.
        private static bool IsMarcaEn(ReadOnlySpan<byte> datos, int posicion) => posicion < datos.Length && datos[posicion] == (byte)'[' && datos[posicion..].StartsWith(TapadoSecretos.MarcaUtf8);
    }
}

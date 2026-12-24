using System.Buffers;
using System.Text;

namespace NativeSsh.Buffers
{
    // La marca con que native_ssh tapa en sus respuestas un secreto de ssh_input (secreto=true), y el paso a texto de unos
    // bytes del servidor con los secretos de la sesión ya tapados. La marca no se confunde con el contenido (antes eran '*',
    // que un archivo también puede tener): el modelo sabe que ahí había otra cosa, la respuesta que la lleva lo avisa, y
    // ssh_write_file y ssh_replace_file_content rechazan un texto que la lleve, para que el archivo no se quede con la marca en
    // lugar del secreto.
    public static class TapadoSecretos
    {
        public const string Marca = "[native_ssh: secreto oculto]";

        // La misma marca en UTF-8, para componer páginas sin pasar por un string (una prueba fija que son iguales).
        public static ReadOnlySpan<byte> MarcaUtf8 => "[native_ssh: secreto oculto]"u8;

        // Los bytes UTF-8 en texto, con cada aparición de un secreto de 'sesion' (en cualquiera de sus formas; solapadas o
        // seguidas, una sola marca) cambiada por la Marca, sin que el secreto pase por un string: se decodifica solo lo de
        // entre medias. 'tapados': cuántas marcas puso. Con la sesión ya cerrada y con secretos (una respuesta que se compone
        // a la vez que ssh_disconnect), todo es una marca: ya no se puede buscar. Lo dice la búsqueda misma, en su toma del
        // candado (antes se miraba en otra, y un ssh_disconnect entre las dos dejaba el texto en claro).
        public static string ATexto(ReadOnlySpan<byte> utf8, SecretosSesion? sesion, out int tapados, QuitadoEnum quitado = QuitadoEnum.Ninguno)
        {
            tapados = 0;
            if (sesion is null || utf8.IsEmpty || !sesion.HasRegistrado)
                return Encoding.UTF8.GetString(utf8);

            if (Tramos(utf8, sesion, out List<(int Inicio, int Fin)> tramos, quitado) == EstadoSecretosEnum.Liberados)
            {
                tapados = 1;
                return Marca;
            }

            if (tramos.Count == 0)
                return Encoding.UTF8.GetString(utf8);

            StringBuilder texto = new(utf8.Length);
            tapados = Anadir(texto, utf8, tramos);
            return texto.ToString();
        }

        // En 'tramos', las apariciones de los secretos de 'sesion' en 'utf8', por inicio y juntas las que se solapan o se
        // tocan; lo que da es lo de la búsqueda (con Liberados, ninguna: quien llama tapa entero). 'quitado': como en
        // SecretosSesion.Buscar.
        internal static EstadoSecretosEnum Tramos(ReadOnlySpan<byte> utf8, SecretosSesion sesion, out List<(int Inicio, int Fin)> tramos, QuitadoEnum quitado = QuitadoEnum.Ninguno, bool isTodasLasFormas = false)
        {
            List<int> apariciones = [];
            EstadoSecretosEnum estado = sesion.Buscar(utf8, apariciones, quitado, isTodasLasFormas);
            if (apariciones.Count == 0)
            {
                tramos = [];
                return estado;
            }

            List<(int Inicio, int Fin)> sueltos = new(apariciones.Count / 2);
            for (int i = 0; i < apariciones.Count; i += 2)
                sueltos.Add((apariciones[i], apariciones[i] + apariciones[i + 1]));
            tramos = Juntar(sueltos);
            return estado;
        }

        // 'sueltos' (pares inicio, fin) por inicio, juntos los que se solapan o se tocan (una sola marca).
        internal static List<(int Inicio, int Fin)> Juntar(List<(int Inicio, int Fin)> sueltos)
        {
            sueltos.Sort(static (a, b) => a.Inicio.CompareTo(b.Inicio));
            List<(int Inicio, int Fin)> juntos = new(sueltos.Count);
            foreach ((int inicio, int fin) in sueltos)
                if (juntos.Count > 0 && inicio <= juntos[^1].Fin)
                    juntos[^1] = (juntos[^1].Inicio, Math.Max(juntos[^1].Fin, fin));
                else
                    juntos.Add((inicio, fin));
            return juntos;
        }

        // Como Tramos y, además, las apariciones que la limpieza de la salida del terminal recompone (un secreto con una
        // secuencia o un BEL en medio, ConversorTexto.LimpiarAnsi sin tratar el CR como un terminal, que solo quita bytes) y las
        // de un secreto partido por un ESC suelto (en lo que queda al quitar solo los ESC: la limpieza se comería la letra de
        // detrás): las búsquedas se hacen sobre 'crudo', las otras dos con el mapa de origen, y 'tramos' es la unión, en
        // índices de 'crudo'. Buscar en lo limpio después de tapar en crudo no vale: con dos secretos relacionados (una
        // contraseña y su variante), el corto, ya cambiado por la marca, partía al largo, que no se reconocía y dejaba su resto.
        // Lo de en medio va a un array del pool fijado, que vuelve a cero.
        internal static EstadoSecretosEnum TramosConLimpieza(ReadOnlySpan<byte> crudo, SecretosSesion sesion, out List<(int Inicio, int Fin)> tramos)
        {
            EstadoSecretosEnum estado = Tramos(crudo, sesion, out tramos);
            if (estado == EstadoSecretosEnum.Liberados || crudo.IsEmpty)
                return estado;

            byte[] limpio = PoolFijado.Alquilar(crudo.Length);
            int[] origen = System.Buffers.ArrayPool<int>.Shared.Rent(crudo.Length);
            try
            {
                crudo.CopyTo(limpio);
                int limpios = Protocolo.Salida.ConversorTexto.LimpiarAnsi(limpio.AsSpan(0, crudo.Length), isComoTerminal: false, origen.AsSpan(0, crudo.Length));
                if (limpios == crudo.Length)
                    return estado;

                estado = Tramos(limpio.AsSpan(0, limpios), sesion, out List<(int Inicio, int Fin)> enLoLimpio);
                if (estado == EstadoSecretosEnum.Liberados)
                {
                    tramos.Clear();
                    return estado;
                }

                foreach ((int inicio, int fin) in enLoLimpio)
                    tramos.Add((origen[inicio], origen[fin - 1] + 1));

                // Y en lo que queda al quitar solo los ESC (TramosSinEscSueltos).
                if (TramosSinEscSueltos(crudo, sesion, tramos) == EstadoSecretosEnum.Liberados)
                {
                    tramos.Clear();
                    return EstadoSecretosEnum.Liberados;
                }

                tramos = Juntar(tramos);
                return estado;
            }
            finally
            {
                PoolFijado.Devolver(limpio);
                System.Buffers.ArrayPool<int>.Shared.Return(origen);
            }
        }

        // Añade a 'tramos' las apariciones de los secretos de 'sesion' en lo que queda de 'crudo' al quitar solo los ESC, en índices
        // de 'crudo': la limpieza de la salida (ConversorTexto.LimpiarAnsi) toma un ESC suelto dentro de un secreto, con la letra de
        // detrás, por una secuencia de dos bytes y se come esa letra; sin el ESC solo, el secreto se recompone. Sin ningún ESC, no
        // busca. Una sola búsqueda para las dos limpiezas que la necesitan: TramosConLimpieza y las recompuestas del paginador
        // (PaginadorSalida). Lo de en medio va a un array del pool fijado, que vuelve a cero.
        internal static EstadoSecretosEnum TramosSinEscSueltos(ReadOnlySpan<byte> crudo, SecretosSesion sesion, List<(int Inicio, int Fin)> tramos)
        {
            if (!crudo.Contains((byte)0x1B))
                return EstadoSecretosEnum.Buscados;

            byte[] limpio = PoolFijado.Alquilar(crudo.Length);
            int[] origen = System.Buffers.ArrayPool<int>.Shared.Rent(crudo.Length);
            try
            {
                int sinEsc = 0;
                for (int i = 0; i < crudo.Length; i++)
                    if (crudo[i] != 0x1B)
                    {
                        limpio[sinEsc] = crudo[i];
                        origen[sinEsc++] = i;
                    }

                EstadoSecretosEnum estado = Tramos(limpio.AsSpan(0, sinEsc), sesion, out List<(int Inicio, int Fin)> sinLosEsc);
                if (estado != EstadoSecretosEnum.Liberados)
                    foreach ((int inicio, int fin) in sinLosEsc)
                        tramos.Add((origen[inicio], origen[fin - 1] + 1));
                return estado;
            }
            finally
            {
                PoolFijado.Devolver(limpio);
                System.Buffers.ArrayPool<int>.Shared.Return(origen);
            }
        }

        // Dónde empieza en 'crudo' lo que al final puede ser el principio de un secreto, buscado en crudo y en lo que queda al
        // limpiarlo (ConversorTexto.LimpiarAnsi, con el mapa de origen): lo que empiece antes; 'crudo.Length' si nada. Como
        // TramosConLimpieza, las dos búsquedas sobre el original: un secreto que lleva dentro otro entero, partido por una
        // secuencia que la limpieza quita, solo se ve en lo limpio, y buscado en lo ya tapado (el corto como la marca) no se veía.
        internal static EstadoSecretosEnum DudosoConLimpieza(ReadOnlySpan<byte> crudo, SecretosSesion sesion, out int inicio)
        {
            EstadoSecretosEnum estado = sesion.LongitudPrefijoAlFinal(crudo, 0, out int prefijo);
            inicio = crudo.Length - prefijo;
            if (estado == EstadoSecretosEnum.Liberados || crudo.IsEmpty)
                return estado;

            byte[] limpio = PoolFijado.Alquilar(crudo.Length);
            int[] origen = System.Buffers.ArrayPool<int>.Shared.Rent(crudo.Length);
            try
            {
                crudo.CopyTo(limpio);
                int limpios = Protocolo.Salida.ConversorTexto.LimpiarAnsi(limpio.AsSpan(0, crudo.Length), isComoTerminal: false, origen.AsSpan(0, crudo.Length));
                if (limpios == crudo.Length)
                    return estado;

                estado = sesion.LongitudPrefijoAlFinal(limpio.AsSpan(0, limpios), 0, out int enLoLimpio);
                if (enLoLimpio > 0)
                    inicio = Math.Min(inicio, origen[limpios - enLoLimpio]);
                return estado;
            }
            finally
            {
                PoolFijado.Devolver(limpio);
                System.Buffers.ArrayPool<int>.Shared.Return(origen);
            }
        }

        // 'utf8' en 'texto' con la Marca en cada tramo de 'tramos' (de Tramos, dentro de 'utf8'); devuelve las marcas.
        internal static int Anadir(StringBuilder texto, ReadOnlySpan<byte> utf8, List<(int Inicio, int Fin)> tramos)
        {
            int hecho = 0;
            foreach ((int inicio, int fin) in tramos)
            {
                _ = texto.Append(Encoding.UTF8.GetString(utf8[hecho..inicio])).Append(Marca);
                hecho = fin;
            }

            _ = texto.Append(Encoding.UTF8.GetString(utf8[hecho..]));
            return tramos.Count;
        }

        // Si 'texto' (un contenido, o un texto que buscar o que poner en un archivo) lleva la marca.
        public static bool IsConMarca(string? texto) => texto?.Contains(Marca, StringComparison.Ordinal) == true;

        // Si los 'longitud' primeros bytes de 'archivo' (un contenido volcado a la bandeja) llevan la marca: por trozos que se
        // solapan en lo que ocupa la marca, con lecturas por posición (no mueven el archivo) a un búfer fijado que vuelve a
        // cero.
        public static bool IsConMarca(Microsoft.Win32.SafeHandles.SafeFileHandle archivo, long longitud)
        {
            const int Trozo = 64 * 1024;
            int solape = MarcaUtf8.Length - 1;
            byte[] bufer = PoolFijado.Alquilar(Trozo + solape);
            try
            {
                int guardados = 0;
                for (long posicion = 0; posicion < longitud;)
                {
                    int leidos = RandomAccess.Read(archivo, bufer.AsSpan(guardados, (int)Math.Min(Trozo, longitud - posicion)), posicion);
                    if (leidos == 0)
                        break;

                    posicion += leidos;
                    int total = guardados + leidos;
                    if (bufer.AsSpan(0, total).IndexOf(MarcaUtf8) >= 0)
                        return true;

                    guardados = Math.Min(solape, total);
                    bufer.AsSpan(total - guardados, guardados).CopyTo(bufer);
                }

                return false;
            }
            finally
            {
                PoolFijado.Devolver(bufer);
            }
        }

        // Lo que dice una respuesta que lleva la marca (FiltroTapado), una vez, venga de donde venga la marca.
        public const string Aviso = $"Esta respuesta lleva la marca {Marca}, que native_ssh pone en lugar de los secretos enviados con ssh_input (secreto=true). NUNCA escribas esa marca en un archivo (ssh_write_file y ssh_replace_file_content la rechazan): el archivo se quedaría sin el secreto real.";

        // Un corte de 'texto' en 'corte' que no parte una marca ni un par sustituto: si cae dentro de una marca, se lleva a su
        // principio (se enseña lo de delante) o, con isAlFinal (se enseña lo de detrás), a su final; si cae entre las dos mitades
        // de un par (un emoji), delante de él o, con isAlFinal, detrás (CorteUtf16). Un trozo de la marca no lleva el aviso de la
        // respuesta (FiltroTapado busca la marca entera) y pasa el rechazo de las escrituras; una mitad de un par sale como
        // U+FFFD.
        internal static int CorteFueraDeMarca(string texto, int corte, bool isAlFinal)
        {
            for (int desde = 0; (desde = texto.IndexOf(Marca, desde, StringComparison.Ordinal)) >= 0 && desde < corte; desde++)
                if (desde + Marca.Length > corte)
                    return isAlFinal ? desde + Marca.Length : desde;
            return Comun.CorteUtf16.SinPartirPar(texto, corte, isAlFinal);
        }

        // 'datos' en 'destino' con la marca en lugar de cada tramo de 'tramos' (ordenados, dentro de los datos); devuelve los
        // bytes escritos. Para tapar en crudo antes de limpiar (ConversorTexto.ATextoTapado, la vista previa de guardarSalida).
        internal static int PonerMarcas(ReadOnlySpan<byte> datos, List<(int Inicio, int Fin)> tramos, Span<byte> destino)
        {
            int escritos = 0;
            int desde = 0;
            foreach ((int inicio, int fin) in tramos)
            {
                datos[desde..inicio].CopyTo(destino[escritos..]);
                escritos += inicio - desde;
                MarcaUtf8.CopyTo(destino[escritos..]);
                escritos += MarcaUtf8.Length;
                desde = fin;
            }

            datos[desde..].CopyTo(destino[escritos..]);
            return escritos + datos.Length - desde;
        }

        // El corte de unos bytes del servidor ('datos', antes de pasarlos a texto) que deja su principio sin ningún trozo de un
        // secreto de 'sesion'. Es el único corte de lo que dio el servidor antes de taparlo: lo usan los que citan un stderr, las
        // vistas previas y el archivo local de guardarLocal. 'fin': hasta dónde se deja.
        // - Si a 'datos' pudo faltarle el final (isFinalIncompleto: un stderr o una línea que cortó el servidor), lo que al final
        //   puede ser el principio de un secreto que no llegó entero (lo más largo que lo sea, de cualquier forma) no se deja
        //   nunca, y el corte no pasa de ahí. Si eso empieza dentro de una aparición entera, la aparición se queda (será la
        //   marca) y se quita solo lo de detrás: antes se quitaba el final de la aparición como «principio de un secreto» (un
        //   secreto que acaba como empieza, o uno que acaba como empieza otro) y lo demás salía en claro. Si empieza fuera, se
        //   quita entero aunque se lleve apariciones enteras de detrás: con la cota de la última aparición, lo de delante de un
        //   secreto que va dentro de otro ('PREFIJO_XYZW_cola' con 'XYZW') quedaba a la vista.
        // - Como mucho 'corte' bytes. Si el corte cae antes y dentro de una aparición, va delante de ella (con
        //   isIncluirAparicion, detrás: la aparición sale entera, como la marca): lo de detrás, hasta lo dudoso, se conoce, así
        //   que lo que quede al final no es el principio de un secreto partido.
        // Así ninguna aparición entera pierde su final, y lo que queda no acaba en el principio de una que no llegó entera ni
        // empieza en el final de una. 'tramos': las apariciones que quedan delante del corte (para Anadir o PonerMarcas). Con la
        // sesión cerrada a mitad (Liberados), ningún tramo y 'fin' 0: quien llama tapa entero.
        internal static EstadoSecretosEnum CorteSinTrozo(ReadOnlySpan<byte> datos, int corte, bool isFinalIncompleto, SecretosSesion sesion, out int fin, out List<(int Inicio, int Fin)> tramos, bool isIncluirAparicion = false)
        {
            fin = Math.Clamp(corte, 0, datos.Length);
            EstadoSecretosEnum estado = Tramos(datos, sesion, out tramos);
            int finSeguro = datos.Length;
            if (estado != EstadoSecretosEnum.Liberados && isFinalIncompleto)
            {
                estado = sesion.LongitudPrefijoAlFinal(datos, 0, out int prefijo);
                finSeguro = FueraDeAparicion(tramos, datos.Length - prefijo, isAlFinal: true);
            }

            // finSeguro cae fuera de toda aparición: si el corte llega a él, ahí; si no, fuera de la aparición que corte (la que
            // lo cruza acaba antes de finSeguro).
            fin = fin >= finSeguro ? finSeguro : FueraDeAparicion(tramos, fin, isIncluirAparicion);

            if (estado == EstadoSecretosEnum.Liberados)
            {
                tramos.Clear();
                fin = 0;
                return estado;
            }

            while (tramos.Count > 0 && tramos[^1].Inicio >= fin)
                tramos.RemoveAt(tramos.Count - 1);
            return estado;
        }

        // El primer índice crudo del rango [inicioEnLimpio..finEnLimpio) de una variante limpia que no pertenece ya a una
        // aparición completa en 'tramos', o -1 si todos caen dentro de apariciones completas (evita falsos recortes al final y
        // evita puentes espurios de SaltarEscape sobre relleno no secreto entre dos apariciones completas).
        internal static int PrimeroFueraDeTramos(List<(int Inicio, int Fin)> tramos, ReadOnlySpan<int> origen, int inicioEnLimpio, int finEnLimpio)
        {
            for (int k = inicioEnLimpio; k < finEnLimpio; k++)
                if (!EstaDentroDeTramo(tramos, origen[k]))
                    return origen[k];
            return -1;
        }

        private static int PrimeroFueraDeTramosRango(List<(int Inicio, int Fin)> tramos, int inicioCrudo, int finCrudo)
        {
            for (int pos = inicioCrudo; pos < finCrudo; pos++)
                if (!EstaDentroDeTramo(tramos, pos))
                    return pos;
            return -1;
        }

        // 'tramos' sale de Juntar (ordenados y sin solaparse), así que basta con el primero que acaba detrás de 'posicion', con una
        // búsqueda binaria. Se pregunta por cada byte de cada aparición: recorriéndolos todos cada vez, el coste de un texto con
        // muchos secretos crecía con el cuadrado de su largo.
        private static bool EstaDentroDeTramo(List<(int Inicio, int Fin)> tramos, int posicion)
        {
            int desde = 0;
            int hasta = tramos.Count;
            while (desde < hasta)
            {
                int medio = (desde + hasta) / 2;
                if (tramos[medio].Fin <= posicion)
                    desde = medio + 1;
                else
                    hasta = medio;
            }

            return desde < tramos.Count && tramos[desde].Inicio <= posicion;
        }

        // Si 'bytes' (UTF-8) puede llevar algún carácter que quite una limpieza (controles, separadores U+2028/U+2029, invisibles
        // o «»): cualquier byte de control o no ASCII. Con ASCII imprimible puro no hace falta construir variantes.
        internal static bool IsConQuitados(ReadOnlySpan<byte> bytes) =>
            bytes.IndexOfAnyInRange((byte)0, (byte)0x1F) >= 0 || bytes.IndexOfAnyInRange((byte)0x7F, (byte)0xFF) >= 0;

        // Los textos donde se busca, además del original, un secreto que lo que quita 'isQuitado' recompone, con la forma que se
        // busca en cada uno: sin todo eso (su forma 'quitado'), quitando de un ESC solo él y, si lo quita, también con la secuencia
        // entera que empieza en él; y sin solo los controles (la forma tal cual: un secreto que lleva él mismo un separador o una «
        // y que el servidor partió con un control), de las dos maneras. Quitar la secuencia entera recompone un secreto con un
        // color en medio, pero a uno partido por un ESC suelto le comería la letra siguiente ('\e' + 'A' es una secuencia de dos
        // bytes): por eso se busca de las dos maneras y se tapa la unión. Solo los que quitan algo y no repiten otro. Devuelve si
        // la limpieza quita algo del texto. Quien la llama devuelve los búferes con DevolverVariantes.
        internal static bool AnadirVariantes(List<(byte[] Limpio, int[] Origen, int Limpios, QuitadoEnum Forma)> variantes, ReadOnlySpan<byte> bytes, Func<Rune, bool> isQuitado, QuitadoEnum quitado, int longitud)
        {
            bool isConSecuencias = bytes.Contains((byte)0x1B) && isQuitado(new Rune(0x1B));
            bool isAlgoQuitado = false;
            foreach ((Func<Rune, bool> quita, bool isSecuencias, QuitadoEnum forma) in new (Func<Rune, bool>, bool, QuitadoEnum)[] { (isQuitado, false, quitado), (isQuitado, true, quitado), (IsControlQuitado, false, QuitadoEnum.Ninguno), (IsControlQuitado, true, QuitadoEnum.Ninguno) })
            {
                if (isSecuencias && !isConSecuencias)
                    continue;

                byte[] limpio = PoolFijado.Alquilar(longitud);
                int[] origen = ArrayPool<int>.Shared.Rent(longitud);
                int limpios = Quitar(bytes, quita, isSecuencias, limpio, origen);
                bool isRepetido = limpios == bytes.Length;
                foreach ((byte[] otro, int[] _, int otros, QuitadoEnum otraForma) in variantes)
                    isRepetido |= otraForma == forma && otros == limpios && otro.AsSpan(0, otros).SequenceEqual(limpio.AsSpan(0, limpios));
                isAlgoQuitado |= limpios != bytes.Length;
                if (isRepetido)
                {
                    PoolFijado.Devolver(limpio);
                    ArrayPool<int>.Shared.Return(origen);
                    continue;
                }

                variantes.Add((limpio, origen, limpios, forma));
            }

            return isAlgoQuitado;

            bool IsControlQuitado(Rune runa) => Rune.IsControl(runa) && isQuitado(runa);
        }

        // Todas las variantes de texto transformado (controles, limpieza sin bash y saneado), deduplicadas por (forma, bytes) en
        // una sola pasada, construidas una sola vez fuera del bucle de sesiones.
        internal static List<(byte[] Limpio, int[] Origen, int Limpios, QuitadoEnum Forma)>? ConstruirVariantesDeTransformacion(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty || !IsConQuitados(bytes))
                return null;

            List<(byte[] Limpio, int[] Origen, int Limpios, QuitadoEnum Forma)> variantes = [];
            bool isConEsc = bytes.Contains((byte)0x1B);
            foreach ((Func<Rune, bool> quita, bool isSecuencias, QuitadoEnum forma) in new (Func<Rune, bool>, bool, QuitadoEnum)[]
            {
                (CaracteresQuitados.IsControl, false, QuitadoEnum.Ninguno),
                (CaracteresQuitados.IsControl, true, QuitadoEnum.Ninguno),
                (CaracteresQuitados.IsQuitadoAlLimpiar, false, QuitadoEnum.AlLimpiar),
                (CaracteresQuitados.IsQuitadoAlLimpiar, true, QuitadoEnum.AlLimpiar),
                (CaracteresQuitados.IsQuitadoAlSanear, false, QuitadoEnum.AlSanear),
                (CaracteresQuitados.IsQuitadoAlSanear, true, QuitadoEnum.AlSanear)
            })
            {
                if (isSecuencias && !isConEsc)
                    continue;

                byte[] limpio = PoolFijado.Alquilar(bytes.Length);
                int[] origen = ArrayPool<int>.Shared.Rent(bytes.Length);
                int limpios = Quitar(bytes, quita, isSecuencias, limpio, origen);
                bool isRepetido = limpios == bytes.Length;
                foreach ((byte[] otro, int[] _, int otros, QuitadoEnum _) in variantes)
                    isRepetido |= otros == limpios && otro.AsSpan(0, otros).SequenceEqual(limpio.AsSpan(0, limpios));
                if (isRepetido)
                {
                    PoolFijado.Devolver(limpio);
                    ArrayPool<int>.Shared.Return(origen);
                    continue;
                }

                variantes.Add((limpio, origen, limpios, forma));
            }

            return variantes.Count == 0 ? null : variantes;
        }

        internal static void DevolverVariantes(List<(byte[] Limpio, int[] Origen, int Limpios, QuitadoEnum Forma)>? variantes)
        {
            if (variantes is null)
                return;

            foreach ((byte[] limpio, int[] origen, int _, QuitadoEnum _) in variantes)
            {
                PoolFijado.Devolver(limpio);
                ArrayPool<int>.Shared.Return(origen);
            }
        }

        // 'bytes' (UTF-8) sin lo que quita 'isQuitado' (con 'isSecuencias', de un ESC que quite, la secuencia de escape entera), en
        // 'limpio', y en 'origen' el índice de 'bytes' de cada byte que queda. Una secuencia UTF-8 no válida no es nada de eso y se
        // queda tal cual. Devuelve los bytes que quedan.
        private static int Quitar(ReadOnlySpan<byte> bytes, Func<Rune, bool> isQuitado, bool isSecuencias, Span<byte> limpio, Span<int> origen)
        {
            int escritos = 0;
            for (int i = 0; i < bytes.Length;)
            {
                OperationStatus estado = Rune.DecodeFromUtf8(bytes[i..], out Rune runa, out int leidos);
                if (isSecuencias && estado == OperationStatus.Done && runa.Value == 0x1B && isQuitado(runa))
                {
                    i = Protocolo.Salida.ConversorTexto.SaltarEscape(bytes, i);
                    continue;
                }

                if (estado != OperationStatus.Done || !isQuitado(runa))
                    for (int k = 0; k < leidos; k++)
                    {
                        limpio[escritos] = bytes[i + k];
                        origen[escritos++] = i + k;
                    }

                i += leidos;
            }

            return escritos;
        }

        // Apariciones de 'sesion' en 'datos' y en sus variantes de transformación (controles, secuencias, limpieza y saneado),
        // añadiendo solo variantes que cubren algún byte fuera de 'crudosExistentes' (las crudas de todas las sesiones, de Juntar).
        internal static EstadoSecretosEnum TramosAntesDeTransformar(ReadOnlySpan<byte> datos, SecretosSesion sesion, List<(byte[] Limpio, int[] Origen, int Limpios, QuitadoEnum Forma)>? variantes, out List<(int Inicio, int Fin)> tramos, List<(int Inicio, int Fin)> crudosExistentes)
        {
            EstadoSecretosEnum estado = Tramos(datos, sesion, out tramos);
            if (estado == EstadoSecretosEnum.Liberados || variantes is null)
                return estado;

            List<int> apariciones = [];
            bool hasNuevos = false;
            foreach ((byte[] limpio, int[] origen, int limpios, QuitadoEnum _) in variantes)
            {
                apariciones.Clear();
                estado = sesion.Buscar(limpio.AsSpan(0, limpios), apariciones, QuitadoEnum.Ninguno, isTodasLasFormas: true);
                if (estado == EstadoSecretosEnum.Liberados)
                {
                    tramos.Clear();
                    return estado;
                }

                for (int i = 0; i < apariciones.Count; i += 2)
                {
                    int inicio = apariciones[i];
                    int finTramo = inicio + apariciones[i + 1];
                    if (PrimeroFueraDeTramos(crudosExistentes, origen, inicio, finTramo) >= 0)
                    {
                        hasNuevos = true;
                        tramos.Add((origen[inicio], origen[finTramo - 1] + 1));
                    }
                }
            }

            if (hasNuevos)
                tramos = Juntar(tramos);
            return estado;
        }

        // Calcula sobre 'sesiones' la unión disjunta de apariciones completas (crudas + variantes con al menos un byte fuera de las
        // crudas, filtradas antes de Juntar para no tender puentes espurios en coordenadas limpias) y, con isFinalIncompleto, el
        // corte seguro 'finSeguro': delante del trozo final más largo que puede ser el principio de un secreto, sin partir ninguna
        // aparición completa. Ese trozo se quita una sola vez: lo que va detrás de este corte llegó, así que lo de delante no es un
        // secreto a medias aunque se parezca al principio de uno. Repetido sobre lo que queda, un texto que se repite (una barra de
        // progreso, una regla de guiones) se iba casi entero, y con un coste que crecía con el cuadrado de su largo. Una aparición de
        // una variante que solo añade a las crudas bytes de ese trozo ('dudoso', en el texto tal cual) no cuenta: se van con él, y
        // contarla tapaba también lo que lleva dentro la secuencia que la parte.
        internal static EstadoSecretosEnum CalcularUnionYFinSeguro(
            ReadOnlySpan<byte> datos,
            SecretosSesion[] sesiones,
            bool isFinalIncompleto,
            bool isAntesDeTransformar,
            bool isFalloCerradoEnLiberados,
            List<(byte[] Limpio, int[] Origen, int Limpios, QuitadoEnum Forma)>? variantes,
            out List<(int Inicio, int Fin)> union,
            out int finSeguro)
        {
            finSeguro = datos.Length;
            int dudoso = datos.Length;
            List<(int Inicio, int Fin)> crudos = [];
            foreach (SecretosSesion sesion in sesiones)
            {
                if (!sesion.HasRegistrado)
                    continue;
                int prefijo = 0;
                if (Tramos(datos, sesion, out List<(int Inicio, int Fin)> suyos) == EstadoSecretosEnum.Liberados
                    || (isFinalIncompleto && sesion.LongitudPrefijoAlFinal(datos, 0, out prefijo) == EstadoSecretosEnum.Liberados))
                {
                    if (isFalloCerradoEnLiberados)
                    {
                        union = [];
                        finSeguro = 0;
                        return EstadoSecretosEnum.Liberados;
                    }

                    continue;
                }

                crudos.AddRange(suyos);
                dudoso = Math.Min(dudoso, datos.Length - prefijo);
            }

            List<(int Inicio, int Fin)> unionCruda = crudos.Count > 0 ? Juntar(crudos) : crudos;
            List<(int Inicio, int Fin)> nuevos = [];

            if (isAntesDeTransformar && variantes is not null)
            {
                List<int> apariciones = [];
                foreach (SecretosSesion sesion in sesiones)
                {
                    if (!sesion.HasRegistrado)
                        continue;
                    foreach ((byte[] limpio, int[] origen, int limpios, QuitadoEnum _) in variantes)
                    {
                        apariciones.Clear();
                        if (sesion.Buscar(limpio.AsSpan(0, limpios), apariciones, QuitadoEnum.Ninguno, isTodasLasFormas: true) == EstadoSecretosEnum.Liberados)
                        {
                            if (isFalloCerradoEnLiberados)
                            {
                                union = [];
                                finSeguro = 0;
                                return EstadoSecretosEnum.Liberados;
                            }

                            break;
                        }

                        for (int i = 0; i < apariciones.Count; i += 2)
                        {
                            int inicio = apariciones[i];
                            int finTramo = inicio + apariciones[i + 1];
                            if (PrimeroFueraDeTramos(unionCruda, origen, inicio, finTramo) is var nuevo and >= 0 && nuevo < dudoso)
                                nuevos.Add((origen[inicio], origen[finTramo - 1] + 1));
                        }
                    }
                }
            }

            if (nuevos.Count > 0)
            {
                nuevos.AddRange(unionCruda);
                union = Juntar(nuevos);
            }
            else
                union = unionCruda;
            if (!isFinalIncompleto || datos.IsEmpty)
                return EstadoSecretosEnum.Buscados;

            // Si el trozo dudoso empieza dentro de una aparición completa, la aparición se queda (sale como la marca) y se quita lo de
            // detrás.
            finSeguro = FueraDeAparicion(union, dudoso, isAlFinal: true);
            int finUtf8 = Protocolo.Salida.ConversorTexto.AjustarFinUtf8(datos);
            foreach (SecretosSesion sesion in sesiones)
            {
                if (!sesion.HasRegistrado)
                    continue;
                if (finUtf8 < datos.Length)
                {
                    if (sesion.LongitudPrefijoAlFinal(datos[..finUtf8], 0, out int prefijoUtf8) == EstadoSecretosEnum.Liberados)
                    {
                        if (isFalloCerradoEnLiberados)
                        {
                            union = [];
                            finSeguro = 0;
                            return EstadoSecretosEnum.Liberados;
                        }

                        continue;
                    }

                    if (prefijoUtf8 > 0 && PrimeroFueraDeTramosRango(union, finUtf8 - prefijoUtf8, finUtf8) is var primeroRaw and >= 0)
                        finSeguro = Math.Min(finSeguro, primeroRaw);
                }

                if (isAntesDeTransformar && variantes is not null)
                    foreach ((byte[] limpio, int[] origen, int limpios, QuitadoEnum _) in variantes)
                    {
                        if (sesion.LongitudPrefijoAlFinal(limpio.AsSpan(0, limpios), 0, out int enLoLimpio, isTodasLasFormas: true) == EstadoSecretosEnum.Liberados)
                        {
                            if (isFalloCerradoEnLiberados)
                            {
                                union = [];
                                finSeguro = 0;
                                return EstadoSecretosEnum.Liberados;
                            }

                            break;
                        }

                        if (enLoLimpio > 0 && PrimeroFueraDeTramos(union, origen, limpios - enLoLimpio, limpios) is var primero and >= 0)
                            finSeguro = Math.Min(finSeguro, primero);

                        if (finUtf8 < datos.Length)
                        {
                            int limpiosUtf8 = limpios;
                            while (limpiosUtf8 > 0 && origen[limpiosUtf8 - 1] >= finUtf8)
                                limpiosUtf8--;
                            if (limpiosUtf8 < limpios)
                            {
                                if (sesion.LongitudPrefijoAlFinal(limpio.AsSpan(0, limpiosUtf8), 0, out int enLoLimpioUtf8, isTodasLasFormas: true) == EstadoSecretosEnum.Liberados)
                                {
                                    if (isFalloCerradoEnLiberados)
                                    {
                                        union = [];
                                        finSeguro = 0;
                                        return EstadoSecretosEnum.Liberados;
                                    }

                                    break;
                                }

                                if (enLoLimpioUtf8 > 0 && PrimeroFueraDeTramos(union, origen, limpiosUtf8 - enLoLimpioUtf8, limpiosUtf8) is var primeroUtf8 and >= 0)
                                    finSeguro = Math.Min(finSeguro, primeroUtf8);
                            }
                        }
                    }
            }

            return EstadoSecretosEnum.Buscados;
        }

        // Un corte que no cae dentro de ningún tramo de 'tramos': si cae dentro de uno, a su principio o, con isAlFinal, a su
        // final.
        internal static int FueraDeAparicion(List<(int Inicio, int Fin)> tramos, int corte, bool isAlFinal)
        {
            foreach ((int inicio, int fin) in tramos)
                if (inicio < corte && corte < fin)
                    return isAlFinal ? fin : inicio;
            return corte;
        }

        // Lo que se hace con unos bytes del servidor y las sesiones con que se tapan (ConLasAbiertas).
        internal delegate TResultado ConSesiones<TEstado, TResultado>(ReadOnlySpan<byte> datos, SecretosSesion[] sesiones, TEstado estado);

        // 'hacer' con 'utf8' y las sesiones con que se tapa un texto del servidor que se va a citar: 'sesion' (la que lo recibió, si
        // tuvo algún secreto, también ya liberada: quien busca en ella lo dice) y todas las abiertas, sin que ninguna se libere a
        // mitad (SecretosVivos.ConLasAbiertas), sobre una copia en el pool fijado. Sin sesiones abiertas, sin copia ni candado.
        // Tapado solo con 'sesion', un secreto de otra abierta que el servidor repitiera quedaba para el log, que tapa con todas
        // pero sobre el texto ya transformado: uno que lleva dentro el de 'sesion' quedaba partido por su marca y su resto salía.
        internal static TResultado ConLasAbiertas<TEstado, TResultado>(ReadOnlySpan<byte> utf8, SecretosSesion? sesion, TEstado estado, ConSesiones<TEstado, TResultado> hacer)
        {
            SecretosSesion[] propias = sesion is { HasRegistrado: true } ? [sesion] : [];
            if (utf8.IsEmpty || SecretosVivos.Instantanea.Length == 0)
                return hacer(utf8, propias, estado);

            byte[] copia = PoolFijado.Alquilar(utf8.Length);
            try
            {
                utf8.CopyTo(copia);
                return SecretosVivos.ConLasAbiertas((Copia: copia, Largo: utf8.Length, Propias: propias, Estado: estado, Hacer: hacer), static (vivos, e) => e.Hacer(e.Copia.AsSpan(0, e.Largo), SecretosVivos.Unir(e.Propias, vivos), e.Estado), propias);
            }
            finally
            {
                PoolFijado.Devolver(copia);
            }
        }

        // 'utf8' en texto con los secretos de 'sesiones' tapados: buscados todos sobre el original y tapada la unión (una sola marca
        // donde se solapan), como FiltroTapado.TaparTexto. Con una sesión cerrada a mitad (Liberados), todo es una marca.
        internal static string ATexto(ReadOnlySpan<byte> utf8, SecretosSesion[] sesiones, out int tapados)
        {
            tapados = 0;
            List<(int Inicio, int Fin)> union = [];
            foreach (SecretosSesion sesion in sesiones)
            {
                if (!sesion.HasRegistrado)
                    continue;
                if (Tramos(utf8, sesion, out List<(int Inicio, int Fin)> suyos) == EstadoSecretosEnum.Liberados)
                {
                    tapados = 1;
                    return Marca;
                }

                union.AddRange(suyos);
            }

            if (union.Count == 0)
                return Encoding.UTF8.GetString(utf8);

            StringBuilder texto = new(utf8.Length);
            tapados = Anadir(texto, utf8, Juntar(union));
            return texto.ToString();
        }

        // Los 'corte' primeros bytes de 'utf8' (o menos: CorteSinTrozo) en texto, con los secretos de 'sesion' y los de las demás
        // sesiones abiertas tapados (ConLasAbiertas), sin que el secreto pase por un string. Sin sesión ni abiertas, tal cual; con
        // la sesión cerrada a mitad, todo es una marca (como ATexto). El corte no deja un trozo de ninguno de ellos.
        internal static string ATextoSinTrozo(ReadOnlySpan<byte> utf8, int corte, bool isFinalIncompleto, SecretosSesion? sesion) =>
            ConLasAbiertas(utf8, sesion, (Corte: corte, IsFinalIncompleto: isFinalIncompleto), static (datos, sesiones, e) => SinTrozo(datos, e.Corte, e.IsFinalIncompleto, sesiones));

        // Unión de apariciones y corte seguro sobre todas las sesiones en una sola pasada: con la unión ya disjunta, llevar el
        // corte fuera de cualquier aparición alcanza el punto fijo en un solo paso.
        private static string SinTrozo(ReadOnlySpan<byte> utf8, int corte, bool isFinalIncompleto, SecretosSesion[] sesiones)
        {
            int fin = Math.Clamp(corte, 0, utf8.Length);
            if (sesiones.Length == 0)
                return Encoding.UTF8.GetString(utf8[..fin]);

            List<(byte[] Limpio, int[] Origen, int Limpios, QuitadoEnum Forma)>? variantes = ConstruirVariantesDeTransformacion(utf8);
            try
            {
                if (CalcularUnionYFinSeguro(utf8, sesiones, isFinalIncompleto, isAntesDeTransformar: true, isFalloCerradoEnLiberados: true, variantes, out List<(int Inicio, int Fin)> union, out int finSeguro) == EstadoSecretosEnum.Liberados)
                    return Marca;

                fin = fin >= finSeguro ? finSeguro : FueraDeAparicion(union, fin, isAlFinal: false);
                List<(int Inicio, int Fin)> delante = union.FindAll(tramo => tramo.Inicio < fin);
                StringBuilder texto = new(fin);
                _ = Anadir(texto, utf8[..fin], delante);
                return texto.ToString();
            }
            finally
            {
                DevolverVariantes(variantes);
            }
        }

        // El corte 'fin' de 'utf8' llevado delante de toda aparición que lo cruce y, con isFinalIncompleto, de lo que al final
        // pueda ser el principio de un secreto, con los secretos de cada sesión abierta (SecretosVivos): los que tapa el log.
        // Quien corta un texto del servidor lo mide con los de la sesión que lo recibió; sin esto, el principio de un secreto de
        // otra sesión abierta que el servidor repitiera partido por el corte salía en el error y en el log, donde no casa con
        // ninguno. Lo que se ve: el texto acaba antes de ese trozo. Sin sesiones abiertas, el mismo corte.
        internal static int CorteSinTrozoDeLasAbiertas(ReadOnlySpan<byte> utf8, int fin, bool isFinalIncompleto, bool isAntesDeTransformar = false)
        {
            if (utf8.IsEmpty || SecretosVivos.Instantanea.Length == 0)
                return fin;

            byte[] copia = PoolFijado.Alquilar(utf8.Length);
            List<(byte[] Limpio, int[] Origen, int Limpios, QuitadoEnum Forma)>? variantes = isAntesDeTransformar ? ConstruirVariantesDeTransformacion(utf8) : null;
            try
            {
                utf8.CopyTo(copia);
                return SecretosVivos.ConLasAbiertas((Copia: copia, Largo: utf8.Length, Fin: fin, IsFinalIncompleto: isFinalIncompleto, IsAntesDeTransformar: isAntesDeTransformar, Variantes: variantes), static (vivos, corte) =>
                {
                    ReadOnlySpan<byte> datos = corte.Copia.AsSpan(0, corte.Largo);
                    _ = CalcularUnionYFinSeguro(datos, vivos, corte.IsFinalIncompleto, corte.IsAntesDeTransformar, isFalloCerradoEnLiberados: false, corte.Variantes, out List<(int Inicio, int Fin)> union, out int finSeguro);
                    return corte.Fin >= finSeguro ? finSeguro : FueraDeAparicion(union, corte.Fin, isAlFinal: false);
                });
            }
            finally
            {
                PoolFijado.Devolver(copia);
                DevolverVariantes(variantes);
            }
        }

        // Lo mismo para el corte 'corte' (en caracteres) de un texto ya tapado: en caracteres. Es el paso de las abiertas de
        // CorteDelTexto, por donde cortan los sitios.
        internal static int CorteSinTrozoDeLasAbiertas(string texto, int corte)
        {
            if (corte == 0 || SecretosVivos.Instantanea.Length == 0)
                return corte;

            byte[] utf8 = PoolFijado.Alquilar(Encoding.UTF8.GetByteCount(texto));
            try
            {
                int largo = Encoding.UTF8.GetBytes(texto, utf8);
                int corteBytes = Encoding.UTF8.GetByteCount(texto.AsSpan(0, corte));
                int fin = CorteSinTrozoDeLasAbiertas(utf8.AsSpan(0, largo), corteBytes, isFinalIncompleto: false, isAntesDeTransformar: true);
                return fin == corteBytes ? corte : Encoding.UTF8.GetCharCount(utf8.AsSpan(0, fin));
            }
            finally
            {
                PoolFijado.Devolver(utf8);
            }
        }

        // Tope de iteraciones de CorteDelTexto: cada subpaso solo puede avanzar hacia el lado seguro (Math.Min al quedarse con
        // el principio, Math.Max al quedarse con el final). Si no alcanza un punto fijo en este número de pasos, falla del lado
        // seguro (0 o tapado.Length).
        internal const int MaxPasosCorte = 64;

        // El único corte en caracteres de un texto del servidor ya tapado (con los secretos de su sesión, los de la llamada y los de
        // las demás abiertas: FiltroTapado.TaparCon y sus hermanos): se queda con lo de delante de 'corte' o, con isAlFinal, con lo
        // de detrás. No parte la marca ni un par sustituto (CorteFueraDeMarca) y no deja un trozo de un secreto de una sesión
        // abierta, también uno registrado después de tapar el texto (CorteSinTrozoDeLasAbiertas o, al final,
        // InicioSinTrozoDeLasAbiertas). Los dos pasos se repiten de forma monótona hasta el punto fijo o hasta MaxPasosCorte.
        internal static int CorteDelTexto(string tapado, int corte, bool isAlFinal) =>
            CorteDelTexto(tapado, corte, isAlFinal, CorteFueraDeMarca, static (texto, posicion, alFinal) => alFinal ? InicioSinTrozoDeLasAbiertas(texto, posicion) : CorteSinTrozoDeLasAbiertas(texto, posicion), MaxPasosCorte);

        // La misma con sus dos pasos y su tope dados: las pruebas fuerzan con ellos una oscilación y el agotamiento del tope, que
        // con los pasos reales no se alcanzan a propósito.
        internal static int CorteDelTexto(string tapado, int corte, bool isAlFinal, Func<string, int, bool, int> fueraDeMarca, Func<string, int, bool, int> sinTrozo, int maxPasos = MaxPasosCorte)
        {
            int resultado = Math.Clamp(corte, 0, tapado.Length);
            for (int paso = 0; paso < maxPasos; paso++)
            {
                int anterior = resultado;
                int trasMarca = Math.Clamp(fueraDeMarca(tapado, resultado, isAlFinal), 0, tapado.Length);
                resultado = isAlFinal ? Math.Max(resultado, trasMarca) : Math.Min(resultado, trasMarca);
                int trasAbiertas = Math.Clamp(sinTrozo(tapado, resultado, isAlFinal), 0, tapado.Length);
                resultado = isAlFinal ? Math.Max(resultado, trasAbiertas) : Math.Min(resultado, trasAbiertas);
                if (resultado == anterior)
                    return resultado;
            }

            return isAlFinal ? tapado.Length : 0;
        }

        // El principio 'inicio' (en caracteres) de lo que se deja de 'texto' llevado detrás de toda aparición de un secreto de una
        // sesión abierta que lo cruce (también partido por controles o secuencias): lo de detrás no empieza con el final de uno,
        // que el log no reconocería. Sin sesiones abiertas, el mismo.
        private static int InicioSinTrozoDeLasAbiertas(string texto, int inicio)
        {
            if (inicio <= 0 || inicio >= texto.Length || SecretosVivos.Instantanea.Length == 0)
                return inicio;

            byte[] utf8 = PoolFijado.Alquilar(Encoding.UTF8.GetByteCount(texto));
            List<(byte[] Limpio, int[] Origen, int Limpios, QuitadoEnum Forma)>? variantes = null;
            try
            {
                int largo = Encoding.UTF8.GetBytes(texto, utf8);
                variantes = ConstruirVariantesDeTransformacion(utf8.AsSpan(0, largo));
                int inicioBytes = Encoding.UTF8.GetByteCount(texto.AsSpan(0, inicio));
                int desde = SecretosVivos.ConLasAbiertas((Utf8: utf8, Largo: largo, Desde: inicioBytes, Variantes: variantes), static (vivos, e) =>
                {
                    ReadOnlySpan<byte> datos = e.Utf8.AsSpan(0, e.Largo);
                    _ = CalcularUnionYFinSeguro(datos, vivos, isFinalIncompleto: false, isAntesDeTransformar: true, isFalloCerradoEnLiberados: false, e.Variantes, out List<(int Inicio, int Fin)> union, out _);
                    return Math.Max(e.Desde, FueraDeAparicion(union, e.Desde, isAlFinal: true));
                });
                return desde == inicioBytes ? inicio : Encoding.UTF8.GetCharCount(utf8.AsSpan(0, desde));
            }
            finally
            {
                PoolFijado.Devolver(utf8);
                DevolverVariantes(variantes);
            }
        }

        // Lo mismo sobre UTF-8, para un corte que deja el principio: si cae dentro de una marca, se lleva a su principio.
        internal static int CorteFueraDeMarca(ReadOnlySpan<byte> utf8, int corte)
        {
            for (int desde = 0; desde < corte;)
            {
                int posicion = utf8[desde..].IndexOf(MarcaUtf8);
                if (posicion < 0 || desde + posicion >= corte)
                    return corte;
                desde += posicion;
                if (desde + MarcaUtf8.Length > corte)
                    return desde;
                desde += MarcaUtf8.Length;
            }

            return corte;
        }

        // Si el ']' en 'posicion' de 'texto' cierra una marca.
        internal static bool IsCierreDeMarca(string texto, int posicion) => texto.AsSpan(0, posicion + 1).EndsWith(Marca, StringComparison.Ordinal);

        // 'texto' con ']' como \u005D, para que un texto del servidor no cierre el '[…]' de native_ssh que lo contiene, salvo el
        // que cierra una marca: la marca abre y cierra lo suyo, y escapada dejaría de ser la marca (sin el aviso de la respuesta
        // ni el rechazo de las escrituras).
        internal static string EscaparCorchetes(string texto)
        {
            if (!texto.Contains(']', StringComparison.Ordinal))
                return texto;

            StringBuilder escapado = new(texto.Length + 16);
            for (int i = 0; i < texto.Length; i++)
                _ = texto[i] == ']' && !IsCierreDeMarca(texto, i) ? escapado.Append("\\u005D") : escapado.Append(texto[i]);
            return escapado.ToString();
        }

        // El rechazo de una escritura con la marca en 'que' (el contenido, targetContent, replacementContent...).
        public static string MensajeRechazo(string que) =>
            $"No se ha escrito nada: {que} lleva la marca {Marca}, que native_ssh pone en sus respuestas en lugar de un secreto enviado con ssh_input (secreto=true): escribirla dejaría el archivo sin el secreto real. Cambia solo lo de alrededor con ssh_replace_file_content; si el archivo necesita el valor, pídeselo al usuario.";
    }
}

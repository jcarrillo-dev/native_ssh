using System.Globalization;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Herramientas
{
    // Saltos de línea de ssh_replace_file_content (el salto del texto nuevo, el parámetro 'saltos' y la conversión del
    // archivo) y el recuento de saltos de la respuesta de ssh_write_file. Un salto es '\r\n' (CRLF) o '\n' sin '\r' delante
    // (LF); un '\r' suelto es contenido.
    public sealed partial class HerramientasSsh
    {
        private const string SaltoCrlf = "\r\n";
        private const string SaltoLf = "\n";

        // El valor del parámetro 'saltos': null sin él; si no, el separador. Solo 'crlf' y 'lf', tal cual: cualquier otro
        // valor (también "CRLF" o "") es un error antes de enviar nada, para que no se convierta un archivo por un valor
        // que no se pidió así.
        internal static string? SeparadorPedido(string? saltos) => saltos switch
        {
            null => null,
            "crlf" => SaltoCrlf,
            "lf" => SaltoLf,
            _ => throw new NativeSshException($"'saltos' no admite '{saltos}': sus valores válidos son 'crlf' y 'lf' (u omítelo para usar el salto del archivo). No se ha enviado nada.")
        };

        // El salto de línea del archivo cuando no se pide 'saltos': CRLF si todos sus saltos lo son, LF si ninguno lo es
        // (también sin saltos). Un archivo que mezcla los dos: si ningún texto lleva '\n' (isSinSaltosEnTextos), no hay salto
        // que elegir y se edita partiendo por '\n' (IsMixtoConservado: cada salto del archivo queda como estaba, lo comprueba
        // ExigirSaltosConservados); si alguno lo lleva, error sin escribir: no se sabe qué salto debe llevar el texto nuevo
        // (antes, con CRLF en cuanto hubiera uno, el reemplazo metía '\r\n' en la zona LF sin avisar); con 'saltos' se resuelve
        // convirtiendo el archivo entero.
        private static (string Separador, bool IsMixtoConservado) SeparadorDelArchivo(ReadOnlySpan<char> texto, string ruta, bool isSinSaltosEnTextos)
        {
            (int crlf, int lf) = ContarSaltos(texto);
            return crlf == 0 ? (SaltoLf, false)
                : lf == 0 ? (SaltoCrlf, false)
                : isSinSaltosEnTextos ? (SaltoLf, true)
                : throw new NativeSshException(DescribirSaltosMixtos(texto, ruta));
        }

        // Ningún targetContent ni replacementContent de las ediciones lleva '\n' (un '\r\n' también lo lleva).
        private static bool IsSinSaltos(EdicionTexto[] ediciones)
        {
            foreach (EdicionTexto edicion in ediciones)
                if (edicion.TargetContent.Contains('\n', StringComparison.Ordinal) || edicion.ReplacementContent!.Contains('\n', StringComparison.Ordinal))
                    return false;
            return true;
        }

        // Lo que dice la respuesta sobre el salto de un archivo mixto editado sin 'saltos'.
        internal const string SaltoMixtoConservado = "salto de línea: sin cambios (el archivo mezcla CRLF y LF y los textos no llevan saltos de línea: se conserva el de cada línea)";

        // La garantía de ExigirSoloSaltoUsado en un archivo mixto editado sin 'saltos'. Como ningún texto lleva '\n', el
        // resultado tiene los mismos '\n' que el original y en el mismo orden: el n-ésimo '\n' de uno es el n-ésimo del otro, y
        // debe terminar igual (CRLF o LF). Un '\r' de los textos, o del archivo pegado a donde encajó targetContent, que forme
        // o deshaga un salto lo cambiaría: se rechaza sin escribir, con esas líneas (numeradas como ssh_read_file, en tramos).
        private static void ExigirSaltosConservados(ReadOnlySpan<char> original, ReadOnlySpan<char> resultado, string ruta)
        {
            TramosSaltos afectadas = new();
            int linea = 0;
            int i = original.IndexOf('\n');
            int j = resultado.IndexOf('\n');
            while (i >= 0 && j >= 0)
            {
                linea++;
                if ((i > 0 && original[i - 1] == '\r') != (j > 0 && resultado[j - 1] == '\r'))
                    afectadas.Anadir(linea);
                i = SiguienteSalto(original, i + 1);
                j = SiguienteSalto(resultado, j + 1);
            }

            if ((i >= 0) != (j >= 0))
                throw new System.Diagnostics.UnreachableException($"'{RutaVisible(ruta)}': el resultado de una edición sin saltos tiene otro número de '\\n' que el original.");

            if (afectadas.Lineas > 0)
                throw new NativeSshException($"'{RutaVisible(ruta)}' mezcla saltos de línea y, sin 'saltos', se edita conservando el de cada línea, pero el resultado cambiaría el salto de línea de {afectadas.Describir()} (de CRLF a LF o al revés; numeradas como en ssh_read_file): un '\\r' de targetContent o replacementContent, o del archivo pegado a donde encajó targetContent, formaría o desharía un salto CRLF. No se ha escrito nada. Si no querías cambiarlo, revisa los '\\r' junto a los saltos y repite la llamada; para cambiar ese salto a propósito, reescribe el archivo entero con ssh_write_file.");
        }

        // El primer '\n' desde 'desde', o -1.
        private static int SiguienteSalto(ReadOnlySpan<char> texto, int desde) =>
            texto[desde..].IndexOf('\n') is var i and >= 0 ? desde + i : -1;

        private static (int Crlf, int Lf) ContarSaltos(ReadOnlySpan<char> caracteres)
        {
            int crlf = 0;
            int lf = 0;
            for (int i = 0; i < caracteres.Length; i++)
            {
                if (caracteres[i] != '\n')
                    continue;

                if (i > 0 && caracteres[i - 1] == '\r')
                    crlf++;
                else
                    lf++;
            }

            return (crlf, lf);
        }

        // Tramos de líneas de cada tipo de salto que da el error por saltos mixtos: los primeros, con el total, para que el
        // mensaje no crezca con el archivo.
        private const int MaxTramosSaltos = 10;

        // El error por saltos mixtos sin 'saltos': cuántos hay de cada tipo y en qué líneas (1-indexed, la línea que termina en
        // ese salto, como las numera ssh_read_file), en tramos ('1-3, 5'; los MaxTramosSaltos primeros y cuántas líneas
        // quedan), y cómo resolverlo.
        internal static string DescribirSaltosMixtos(ReadOnlySpan<char> texto, string ruta)
        {
            TramosSaltos crlf = new();
            TramosSaltos lf = new();
            int linea = 0;
            for (int i = 0; i < texto.Length; i++)
            {
                if (texto[i] != '\n')
                    continue;

                linea++;
                (i > 0 && texto[i - 1] == '\r' ? crlf : lf).Anadir(linea);
            }

            return $"'{RutaVisible(ruta)}' mezcla saltos de línea ({crlf.Lineas.ToString(CultureInfo.InvariantCulture)} CRLF y {lf.Lineas.ToString(CultureInfo.InvariantCulture)} LF): CRLF en {crlf.Describir()} y LF en {lf.Describir()}. Algún targetContent o replacementContent lleva saltos de línea y es ambiguo qué salto debe llevar el texto nuevo. No se ha escrito nada. Si el cambio no toca ningún salto, repítelo con textos sin saltos de línea (cada uno dentro de una línea; varios, con 'ediciones'): se aplica sin 'saltos' y conserva el salto de cada línea. Si los toca, repite la llamada con saltos='crlf' o saltos='lf': con ese valor se convierte todo el archivo a ese salto (un '\\r' suelto no se toca) y después se aplica el reemplazo, en la misma escritura; cambia los saltos de todo el archivo: díselo al usuario antes. Para conservar los dos saltos con un cambio que los toca, reescríbelo entero con ssh_write_file (ssh_guide(edicion-grande)).";
        }

        // Con saltos='lf', un '\r' de contenido justo antes de un CRLF ('\r\r\n') quedaría delante del '\n' al convertir, y la
        // línea seguiría terminando en CRLF: la respuesta diría LF sin serlo y la llamada siguiente sin 'saltos' daría el error
        // de saltos mixtos, cuya salida (repetir con 'lf') borraría ese '\r'. Se rechaza sin escribir, con sus líneas (las
        // numera como ssh_read_file, en tramos).
        private static void ExigirSinCrAntesDeCrlf(ReadOnlySpan<char> texto, string ruta)
        {
            TramosSaltos afectadas = new();
            int linea = 0;
            for (int i = 0; i < texto.Length; i++)
            {
                if (texto[i] != '\n')
                    continue;

                linea++;
                if (i >= 2 && texto[i - 1] == '\r' && texto[i - 2] == '\r')
                    afectadas.Anadir(linea);
            }

            if (afectadas.Lineas > 0)
                throw new NativeSshException($"'{RutaVisible(ruta)}' tiene un '\\r' de contenido justo antes de un CRLF ('\\r\\r\\n') en {afectadas.Describir()}. Con saltos='lf', ese '\\r' quedaría delante del '\\n' y la línea seguiría terminando en CRLF. No se ha escrito nada. Para conservar ese '\\r', reescribe el archivo entero con ssh_write_file, con el salto que deba llevar cada línea; para quitarlo a propósito, hazlo con herramientas del servidor por ssh_exec (díselo al usuario antes).");
        }

        // El resultado, tras aplicar todas las ediciones, solo puede llevar el salto usado: con LF ningún '\r\n' y con CRLF
        // ningún '\n' sin '\r' delante. AdaptarSaltos solo convierte los saltos de los textos, pero un '\r' de contenido puede
        // formar o deshacer un salto con lo que lo rodea (LF: un replacementContent con '\r\r\n', o terminado en '\r' delante de
        // un '\n' del archivo, o que empieza en '\n' detrás de un '\r' del archivo; CRLF: un targetContent terminado en '\r' que
        // encaja con el '\r' de un CRLF), y la respuesta diría un salto que no es. Se rechaza sin escribir, con las líneas del
        // resultado (numeradas como ssh_read_file, en tramos).
        private static void ExigirSoloSaltoUsado(ReadOnlySpan<char> texto, string separador, string ruta)
        {
            bool isCrlf = separador == SaltoCrlf;
            TramosSaltos afectadas = new();
            int linea = 0;
            for (int i = 0; i < texto.Length; i++)
            {
                if (texto[i] != '\n')
                    continue;

                linea++;
                if ((i > 0 && texto[i - 1] == '\r') != isCrlf)
                    afectadas.Anadir(linea);
            }

            if (afectadas.Lineas > 0)
                throw new NativeSshException(isCrlf
                    ? $"'{RutaVisible(ruta)}': con salto de línea CRLF, el resultado tendría un LF ('\\n' sin '\\r' delante) en {afectadas.Describir()} (numeradas sobre el resultado, como en ssh_read_file): targetContent terminaba en un '\\r' que encajó con el '\\r' de un CRLF del archivo y, al reemplazarlo, deshizo ese salto. No se ha escrito nada. Si no querías deshacerlo, quita ese '\\r' del final de targetContent y repite la llamada; para dejar ese '\\n' sin '\\r' a propósito, reescribe el archivo entero con ssh_write_file."
                    : $"'{RutaVisible(ruta)}': con salto de línea LF, el resultado tendría un CRLF ('\\r\\n') en {afectadas.Describir()} (numeradas sobre el resultado, como en ssh_read_file): un '\\r' quedó justo delante de un '\\n' y formó un salto CRLF; viene de targetContent o replacementContent, o del archivo, pegado a donde encajó targetContent. No se ha escrito nada. Si no querías ese salto, revisa los '\\r' junto a los saltos y repite la llamada; para escribir ese '\\r' a propósito, reescribe el archivo entero con ssh_write_file.");
        }

        // El archivo entero con el salto pedido: cada '\r\n' pasa a '\n' o cada '\n' sin '\r' delante pasa a '\r\n'. Un '\r'
        // suelto no se toca. null si no hay nada que cambiar; si no, el texto convertido (a cero al soltarlo: es el archivo) y
        // cuántos saltos cambiaron.
        internal static TextoBorrable? ConvertirSaltos(ReadOnlySpan<char> texto, string separador, out int convertidos)
        {
            (int crlf, int lf) = ContarSaltos(texto);
            bool isALf = separador == SaltoLf;
            convertidos = isALf ? crlf : lf;
            if (convertidos == 0)
                return null;

            TextoBorrable convertido = new(isALf ? texto.Length - crlf : texto.Length + lf);
            Span<char> destino = convertido.Span;
            int escritos = 0;
            for (int i = 0; i < texto.Length; i++)
            {
                bool isCrlf = texto[i] == '\r' && i + 1 < texto.Length && texto[i + 1] == '\n';
                if (isALf && isCrlf)
                    continue;
                if (!isALf && texto[i] == '\n' && (i == 0 || texto[i - 1] != '\r'))
                    destino[escritos++] = '\r';
                destino[escritos++] = texto[i];
            }

            return convertido;
        }

        // Lo que dice la respuesta de ssh_replace_file_content sobre el salto: el usado y, si se convirtió el archivo, cuántos
        // saltos cambiaron.
        internal static string DescribirSaltoUsado(string separador, int convertidos)
        {
            bool isCrlf = separador == SaltoCrlf;
            string usado = isCrlf ? "CRLF" : "LF";
            if (convertidos == 0)
                return $"salto de línea: {usado}";

            string otro = isCrlf ? "LF" : "CRLF";
            string cuantos = convertidos.ToString(CultureInfo.InvariantCulture);
            return convertidos == 1
                ? $"salto de línea: {usado}, 1 salto {otro} convertido a {usado}"
                : $"salto de línea: {usado}, {cuantos} saltos {otro} convertidos a {usado}";
        }

        // Solo '\r\n' y '\n' del texto se adaptan al separador del archivo: FF, NEL, LS, PS y un '\r' suelto son contenido y se
        // conservan (ReplaceLineEndings los convertiría en saltos).
        internal static string AdaptarSaltos(string texto, string separador)
        {
            string conLf = texto.Replace(SaltoCrlf, SaltoLf, StringComparison.Ordinal);
            return separador == SaltoLf ? conLf : conLf.Replace(SaltoLf, separador, StringComparison.Ordinal);
        }

        // Lo que dice la respuesta de ssh_write_file sobre los saltos de lo escrito.
        private static string DescribirSaltosEscritos(ContadorSaltos saltos) =>
            $"saltos de línea: {saltos.Crlf.ToString(CultureInfo.InvariantCulture)} CRLF y {saltos.Lf.ToString(CultureInfo.InvariantCulture)} LF";

        // Lo que añade la respuesta de ssh_write_file al sobrescribir un archivo, según 'previos' (el anuncio saltos_previos
        // del script: '<CRLF> <LF>', '-' si no se pudo leer o 'fallo'; null si no lo hizo: archivo nuevo o anexado). Avisa si
        // cambia qué saltos hay (solo CRLF, solo LF, los dos o ninguno) y uno de los dos lados lleva CRLF: perderlos o ganarlos,
        // de mixto a uniforme o al revés. Un archivo sin saltos que pasa a LF, o al revés, no avisa.
        private static string AvisoSaltosPrevios(string? previos, ContadorSaltos ahora)
        {
            if (previos is null)
                return string.Empty;

            const string NoSeSabe = ": no se sabe si han cambiado.";
            if (previos == "-")
                return $" No se pudieron contar los saltos de línea que tenía el archivo (sin permiso de lectura){NoSeSabe}";
            if (previos == "grande")
                return $" No se contaron los saltos de línea que tenía el archivo (más de {FormatearTamano(MaxBytesSaltosPrevios)}: contarlos es leerlo entero en el servidor){NoSeSabe}";

            string[] partes = previos.Split(' ');
            if (partes.Length != 2 || !long.TryParse(partes[0], NumberStyles.None, CultureInfo.InvariantCulture, out long crlf) || !long.TryParse(partes[1], NumberStyles.None, CultureInfo.InvariantCulture, out long lf))
            {
                DepuracionInterna.Escribir($"recuento de saltos previo que no se entiende: '{previos}'");
                return previos == "fallo"
                    ? $" No se pudieron contar los saltos de línea que tenía el archivo (falló el recuento en el servidor){NoSeSabe}"
                    : $" No se pudieron contar los saltos de línea que tenía el archivo (el servidor dio «{Sanear(previos)}»){NoSeSabe}";
            }

            bool isTipoDistinto = (crlf > 0) != (ahora.Crlf > 0) || (lf > 0) != (ahora.Lf > 0);
            return isTipoDistinto && (crlf > 0 || ahora.Crlf > 0)
                ? $" ATENCIÓN: antes tenía {crlf.ToString(CultureInfo.InvariantCulture)} CRLF y {lf.ToString(CultureInfo.InvariantCulture)} LF; has cambiado sus saltos de línea. Si el usuario no lo pidió, díselo (o vuelve a escribirlo con el salto que tenía cada línea)."
                : string.Empty;
        }

        // Los saltos de un archivo local (un contenido volcado), leído por bloques. El bloque lleva el contenido (p. ej. un .env):
        // vuelve al pool con lo que se pudo leer en él a cero, como los demás búferes con contenido.
        private static ContadorSaltos ContarSaltosArchivo(SafeFileHandle archivo, long total, CancellationToken cancelacion)
        {
            ContadorSaltos saltos = new();
            byte[] bloque = PoolFijado.Alquilar(1024 * 1024);
            try
            {
                long posicion = 0;
                while (posicion < total)
                {
                    cancelacion.ThrowIfCancellationRequested();
                    int leidos = RandomAccess.Read(archivo, bloque.AsSpan(0, (int)Math.Min(bloque.Length, total - posicion)), posicion);
                    if (leidos <= 0)
                        throw new IOException("El archivo local se acortó mientras se leía.");

                    saltos.Sumar(bloque.AsSpan(0, leidos));
                    posicion += leidos;
                }

                return saltos;
            }
            finally
            {
                PoolFijado.Devolver(bloque);
            }
        }

        // Cuenta saltos CRLF y LF de bytes UTF-8 que llegan por partes ('\r' y '\n' no aparecen dentro de otro carácter UTF-8):
        // un '\r' al final de una parte y un '\n' al principio de la siguiente son un CRLF.
        private struct ContadorSaltos
        {
            private bool _isCrPrevio;

            public long Crlf { get; private set; }

            public long Lf { get; private set; }

            public void Sumar(ReadOnlySpan<byte> datos)
            {
                for (int i = 0; i < datos.Length; i++)
                {
                    byte actual = datos[i];
                    if (actual == (byte)'\n')
                        if (_isCrPrevio)
                            Crlf++;
                        else
                            Lf++;

                    _isCrPrevio = actual == (byte)'\r';
                }
            }
        }

        // Las líneas de un tipo de salto, en tramos consecutivos: guarda los MaxTramosSaltos primeros y cuenta el resto.
        private sealed class TramosSaltos
        {
            private readonly (int Desde, int Hasta)[] _tramos = new (int, int)[MaxTramosSaltos];
            private int _cuantos;
            private int _lineasEnTramos;

            public int Lineas { get; private set; }

            public void Anadir(int linea)
            {
                Lineas++;
                if (_cuantos > 0 && _tramos[_cuantos - 1].Hasta == linea - 1)
                {
                    _tramos[_cuantos - 1].Hasta = linea;
                    _lineasEnTramos++;
                }
                else if (_cuantos < _tramos.Length)
                {
                    _tramos[_cuantos++] = (linea, linea);
                    _lineasEnTramos++;
                }
            }

            public string Describir()
            {
                if (Lineas == 1)
                    return $"1 línea (la {_tramos[0].Desde.ToString(CultureInfo.InvariantCulture)})";

                StringBuilder texto = new($"{Lineas.ToString(CultureInfo.InvariantCulture)} líneas (");
                for (int i = 0; i < _cuantos; i++)
                {
                    (int desde, int hasta) = _tramos[i];
                    _ = texto.Append(i == 0 ? "" : ", ").Append(desde.ToString(CultureInfo.InvariantCulture));
                    if (hasta > desde)
                        _ = texto.Append('-').Append(hasta.ToString(CultureInfo.InvariantCulture));
                }

                int resto = Lineas - _lineasEnTramos;
                if (resto > 0)
                    _ = texto.Append(" y otras ").Append(resto.ToString(CultureInfo.InvariantCulture));
                return texto.Append(')').ToString();
            }
        }
    }
}

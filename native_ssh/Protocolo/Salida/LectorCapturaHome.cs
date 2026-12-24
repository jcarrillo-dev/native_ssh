using System.Buffers;
using System.Text;
using NativeSsh.Comun;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Protocolo.Salida
{
    // El directorio en que empieza una sesión sin ssh_set_cwd (el de la cuenta en passwd, el mismo para todo lo de una
    // conexión: SesionShell.HomeDeLaConexion), tal como lo da el fragmento de ConstructorComando.EscribirHomeCuenta, en la
    // línea de captura del shell o en un canal exec. Directorio: la ruta física del directorio de la cuenta si es un directorio,
    // se puede entrar en él y es el $HOME de quien lo midió; null si no («sin home»). Causa, cuando no hay directorio, la medida:
    // CausaSinPasswd ('~usuario' no se expande: la cuenta no está en passwd o no se pudo consultar), CausaNoExiste,
    // CausaNoEsDirectorio, CausaSinPaso (no se puede entrar), CausaOtroHome (el $HOME de quien lo midió es otro directorio: lo
    // cambió el perfil), CausaDistintos (el shell y un canal aparte dieron dos directorios) o CausaSinRespuesta (la respuesta no
    // se pudo leer). HomeLogin: el $HOME de quien lo midió, tal cual (null si no se pudo leer); HomeCuenta: la expansión de
    // '~usuario' tal cual; IsDelCanal: lo midió un canal exec (si no, el shell). Con CausaDistintos, DirectorioPrevio e
    // IsPreviaDelCanal son el directorio de la medida anterior de la conexión y quién lo midió, y DirectorioMedido el de
    // esta (el error nombra los dos).
    public sealed record CapturaHome(string? Directorio, string? HomeLogin, char Causa = CapturaHome.CausaSinRespuesta, string? HomeCuenta = null, bool IsDelCanal = false, string? DirectorioPrevio = null, bool IsPreviaDelCanal = false, string? DirectorioMedido = null)
    {
        public const char CausaSinRespuesta = '?';
        public const char CausaSinPasswd = 'N';
        public const char CausaNoExiste = 'E';
        public const char CausaNoEsDirectorio = 'D';
        public const char CausaSinPaso = 'X';
        public const char CausaOtroHome = 'H';
        public const char CausaDistintos = 'M';
    }

    // Lee esa parte de la salida: "__NSH_<id>_\n<base64 del directorio, o '-' y la causa>\n__NSJ_<id>_\n<base64 del $HOME, un NUL
    // y '~usuario'>\n__NSK_<id>_\n", con cada marcador exactamente una vez y en orden. El directorio es UTF-8 estricto,
    // absoluto, sin NUL y de como mucho MaxBytes bytes, y lleva el salto de línea que 'pwd -P' pone detrás (se quita uno, no
    // más: un directorio puede terminar en saltos). Si algo no cuadra, no hay directorio: nada relativo se resuelve con él.
    public static class LectorCapturaHome
    {
        private const int LongitudId = MarcadorFin.LongitudId;

        private static readonly UTF8Encoding Utf8Estricto = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly SearchValues<byte> AlfabetoBase64 = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/="u8);

        public static CapturaHome Leer(ReadOnlySpan<byte> salida, Guid id, int maxBytes, bool isDelCanal = false)
        {
            Span<byte> marcaH = stackalloc byte[6 + LongitudId + 2];
            Span<byte> marcaJ = stackalloc byte[7 + LongitudId + 2];
            Span<byte> marcaK = stackalloc byte[7 + LongitudId + 2];
            Componer("__NSH_"u8, id, marcaH);
            Componer("\n__NSJ_"u8, id, marcaJ);
            Componer("\n__NSK_"u8, id, marcaK);
            int h = UnaVez(salida, marcaH);
            int j = UnaVez(salida, marcaJ);
            int k = UnaVez(salida, marcaK);
            if (h < 0 || j < h + marcaH.Length || k < j + marcaJ.Length)
            {
                DepuracionInterna.Escribir($"captura del $HOME {id:N} sin sus marcadores en orden ({h}, {j}, {k})");
                return new CapturaHome(null, null, IsDelCanal: isDelCanal);
            }

            string? homes = Decodificar(salida[(j + marcaJ.Length)..k]);
            int nul = homes?.IndexOf('\0', StringComparison.Ordinal) ?? -1;
            string? homeLogin = nul < 0 ? homes : homes![..nul];
            string? homeCuenta = nul < 0 ? null : homes![(nul + 1)..];
            ReadOnlySpan<byte> directorio = salida[(h + marcaH.Length)..j];
            if (directorio.Length == 2 && directorio[0] == (byte)'-')
            {
                char causa = (char)directorio[1];
                return new CapturaHome(null, homeLogin, causa is CapturaHome.CausaSinPasswd or CapturaHome.CausaNoExiste or CapturaHome.CausaNoEsDirectorio or CapturaHome.CausaSinPaso or CapturaHome.CausaOtroHome ? causa : CapturaHome.CausaSinRespuesta, homeCuenta, isDelCanal);
            }

            string? fisico = Decodificar(directorio);
            if (fisico is null || !fisico.EndsWith('\n'))
            {
                DepuracionInterna.Escribir($"captura del $HOME {id:N} con un directorio ilegible");
                return new CapturaHome(null, homeLogin, CapturaHome.CausaSinRespuesta, homeCuenta, isDelCanal);
            }

            fisico = fisico[..^1];
            bool isValido = fisico.StartsWith('/') && !fisico.Contains('\0', StringComparison.Ordinal) && Encoding.UTF8.GetByteCount(fisico) <= maxBytes;
            return isValido
                ? new CapturaHome(fisico, homeLogin, CapturaHome.CausaSinRespuesta, homeCuenta, isDelCanal)
                : new CapturaHome(null, homeLogin, CapturaHome.CausaSinRespuesta, homeCuenta, isDelCanal);
        }

        private static int UnaVez(ReadOnlySpan<byte> salida, ReadOnlySpan<byte> marca)
        {
            int posicion = salida.IndexOf(marca);
            return posicion >= 0 && salida.LastIndexOf(marca) == posicion ? posicion : -1;
        }

        private static string? Decodificar(ReadOnlySpan<byte> base64)
        {
            if (base64.Length % 4 != 0 || base64.ContainsAnyExcept(AlfabetoBase64))
                return null;

            try
            {
                return Utf8Estricto.GetString(Convert.FromBase64String(Encoding.ASCII.GetString(base64)));
            }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
            {
                // Flujo normal: no se puede leer y quien llama lo trata como que no hay directorio.
                DepuracionInterna.Escribir($"base64 ilegible en la captura del $HOME: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        private static void Componer(ReadOnlySpan<byte> cabecera, Guid id, Span<byte> destino)
        {
            cabecera.CopyTo(destino);
            _ = id.TryFormat(destino[cabecera.Length..], out int escritos, "N");
            "_\n"u8.CopyTo(destino[(cabecera.Length + escritos)..]);
        }
    }
}

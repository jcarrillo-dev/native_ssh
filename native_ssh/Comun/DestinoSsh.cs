using System.Globalization;

namespace NativeSsh.Comun
{
    /// Destino SSH normalizado. Se parsea una vez por petición (ruta fría).
    public readonly record struct DestinoSsh
    {
        public const int PuertoPorDefecto = 22;

        private DestinoSsh(string usuario, string servidor, int puerto)
        {
            Usuario = usuario;
            Servidor = servidor;
            Puerto = puerto;
            ServidorEscrito = servidor.Contains(':', StringComparison.Ordinal) ? $"[{servidor}]" : servidor;
            Clave = $"{usuario}@{ServidorEscrito}:{puerto}";
        }

        // Claves de los IdentityFile de la configuración de ssh (ResolutorConfiguracionSsh), ya expandidas; null: las de
        // NATIVE_SSH_IDENTIDADES (o las por defecto). Forman parte de la clave de la sesión (ClaveSesion).
        public string[]? Identidades { get; private init; }

        // El servidor tal como se escribió cuando la configuración de ssh lo cambió por otro HostName (un alias); null si
        // el destino ya era el servidor real.
        public string? Alias { get; private init; }

        // Resuelto con la configuración de ssh (ssh -G la leyó), aunque su HostName sea el mismo nombre y no haya Alias.
        public bool IsLeidoConConfiguracion { get; private init; }

        public string Usuario { get; }
        public string Servidor { get; }

        // El servidor como se escribe delante de ':puerto' en un texto que se puede copiar: una IPv6 entre corchetes.
        public string ServidorEscrito { get; }
        public int Puerto { get; }

        // usuario@servidor:puerto: lo que se muestra en mensajes, logs y ssh_status. Una IPv6 va entre corchetes
        // (usuario@[::1]:22), para que el texto se pueda volver a usar como destino.
        public string Clave { get; }

        // Clave interna de la sesión: el destino y las claves con las que se autentica, en orden (como en ssh, cada alias con
        // las suyas). Un alias y su usuario@HostName:Port comparten sesión solo si resuelven a las mismas claves.
        public string ClaveSesion => Identidades is null ? Clave : $"{Clave}\0{string.Join('\0', Identidades)}";

        // El limitador de conexiones va por el servidor real, sean cuales sean las claves.
        public string ClaveServidor => $"{Servidor.ToLowerInvariant()}:{Puerto}";

        // Destino ya resuelto con la configuración de ssh (ssh -G).
        public static DestinoSsh Resuelto(string usuario, string servidor, int puerto, string[]? identidades, string? alias) =>
            new(usuario, servidor, puerto) { Identidades = identidades, Alias = alias, IsLeidoConConfiguracion = true };

        // El texto de un destino como lo lee TryParse: sin los blancos de alrededor (char.IsWhiteSpace). El filtro de las llegadas
        // ordena las llamadas por el texto de su destino con esta misma normalización (LlegadasPeticiones): "x " y "x" son la
        // misma sesión y el mismo texto.
        public static ReadOnlySpan<char> SinBlancosAlrededor(ReadOnlySpan<char> texto) => texto.Trim();

        // ¿Dos textos de destino son el mismo, normalizados como los lee TryParse? null no es el mismo que nada.
        public static bool IsMismoTexto(string? uno, string? otro) =>
            uno is not null && otro is not null && SinBlancosAlrededor(uno).SequenceEqual(SinBlancosAlrededor(otro));

        public static bool TryParse(ReadOnlySpan<char> entrada, string usuarioPorDefecto, out DestinoSsh destino) =>
            TryParse(entrada, usuarioPorDefecto, out destino, out _, out _);

        // isUsuarioExplicito / isPuertoExplicito: la entrada los lleva (si no, son los por defecto); con la configuración de
        // ssh, lo explícito manda sobre ella, como en ssh.
        public static bool TryParse(ReadOnlySpan<char> entrada, string usuarioPorDefecto, out DestinoSsh destino, out bool isUsuarioExplicito, out bool isPuertoExplicito) =>
            TryParse(entrada, usuarioPorDefecto, out destino, out isUsuarioExplicito, out isPuertoExplicito, out _);

        // isUsuarioConTrozoVacio: el texto no vale (también) porque su usuario tiene un trozo vacío entre '@' (TryPartirUsuario);
        // el error lo dice solo entonces. Se mira siempre, aunque el texto falle además por otra cosa.
        public static bool TryParse(ReadOnlySpan<char> entrada, string usuarioPorDefecto, out DestinoSsh destino, out bool isUsuarioExplicito, out bool isPuertoExplicito, out bool isUsuarioConTrozoVacio)
        {
            destino = default;
            isPuertoExplicito = false;
            ReadOnlySpan<char> resto = SinBlancosAlrededor(entrada);
            bool isUsuarioEntendido = TryPartirUsuario(resto, out ReadOnlySpan<char> escrito, out ReadOnlySpan<char> trasUsuario, out isUsuarioExplicito, out isUsuarioConTrozoVacio);
            if (resto.IsEmpty || resto.ContainsAny(' ', '\t') || !isUsuarioEntendido)
                return false;

            resto = trasUsuario;
            ReadOnlySpan<char> usuario = isUsuarioExplicito ? escrito : usuarioPorDefecto;
            if (usuario.IsEmpty || resto.IsEmpty)
                return false;

            int puerto = PuertoPorDefecto;
            ReadOnlySpan<char> servidor;
            if (resto[0] == '[')
            {
                int cierre = resto.IndexOf(']');
                if (cierre <= 1)
                    return false;

                servidor = resto[1..cierre];
                ReadOnlySpan<char> trasCorchete = resto[(cierre + 1)..];
                if (!trasCorchete.IsEmpty && (trasCorchete[0] != ':' || !TryParsePuerto(trasCorchete[1..], out puerto)))
                    return false;

                isPuertoExplicito = !trasCorchete.IsEmpty;
            }
            else
            {
                int dosPuntos = resto.IndexOf(':');
                bool isIpv6SinCorchetes = dosPuntos >= 0 && resto.LastIndexOf(':') != dosPuntos;
                if (dosPuntos < 0 || isIpv6SinCorchetes)
                    servidor = resto;
                else
                {
                    servidor = resto[..dosPuntos];
                    if (!TryParsePuerto(resto[(dosPuntos + 1)..], out puerto))
                        return false;

                    isPuertoExplicito = true;
                }
            }

            if (servidor.IsEmpty)
                return false;

            destino = new DestinoSsh(usuario.ToString(), servidor.ToString(), puerto);
            return true;
        }

        // Como ssh, el usuario llega hasta la ÚLTIMA '@': un usuario puede llevarla (una cuenta de dominio,
        // 'ana@corp.example@servidor'), un servidor no. Antes se partía en la primera: otro usuario y un servidor que no existe.
        // Un usuario con un trozo vacío entre '@' (vacío, o que empieza o acaba por '@', o que lleva '@@': 'usuario@@servidor',
        // '@root@servidor') no es ninguno que pueda existir, y el texto no se entiende. La misma regla para el destino escrito
        // (TryParse) y para la entrada de solo lectura (DestinosSoloLectura): una entrada así no arranca, en lugar de proteger a
        // un usuario que no existe y dejar escribible el servidor. false si lleva un usuario así; sin '@', true con isConUsuario
        // false y todo el texto en 'resto'. isTrozoVacioEntreArrobas: el usuario empieza o acaba por '@' o lleva '@@', la regla
        // que dicen los errores de un destino o de una entrada (solo entonces); un usuario vacío ('@servidor') no la incumple.
        internal static bool TryPartirUsuario(ReadOnlySpan<char> texto, out ReadOnlySpan<char> usuario, out ReadOnlySpan<char> resto, out bool isConUsuario, out bool isTrozoVacioEntreArrobas)
        {
            int arroba = texto.LastIndexOf('@');
            isConUsuario = arroba >= 0;
            usuario = isConUsuario ? texto[..arroba] : default;
            resto = isConUsuario ? texto[(arroba + 1)..] : texto;
            isTrozoVacioEntreArrobas = !usuario.IsEmpty && (usuario[0] == '@' || usuario[^1] == '@' || usuario.Contains("@@", StringComparison.Ordinal));
            return !isConUsuario || (!usuario.IsEmpty && !isTrozoVacioEntreArrobas);
        }

        private static bool TryParsePuerto(ReadOnlySpan<char> texto, out int puerto) =>
            int.TryParse(texto, NumberStyles.None, CultureInfo.InvariantCulture, out puerto) && puerto is > 0 and <= 65535;
    }
}

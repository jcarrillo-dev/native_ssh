using NativeSsh.Comun;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Herramientas
{
    // '~' en las rutas: '~' y '~/…' son el directorio de partida de la conexión, el de la cuenta en passwd
    // (SesionShell.HomeDeLaConexion), el mismo contra el que se resuelven las rutas relativas sin ssh_set_cwd; se mide en el
    // servidor y nunca se adivina. Antes era el $HOME de un canal exec, que un ~/.bashrc puede cambiar: '~/x' y 'x' iban a
    // directorios distintos y una escritura con '~' se saltaba la guarda «sin home» de las relativas (medido con sshd real).
    // Se expande en C# antes que nada más, así que lo que viene después (la espera de ssh_set_cwd, los scripts, el aviso de las
    // salidas guardadas, los mensajes) ve la ruta ya expandida. '~usuario' y una '~' dentro de un nombre ('a~b', 'dir/~') no se
    // tocan. Con sudo=true, '~' sigue siendo el de la cuenta de la conexión, no el de root.
    public sealed partial class HerramientasSsh
    {
        internal const string DescripcionTilde = "'~' y '~/…' son el $HOME del usuario remoto; '~usuario' no se expande";

        private const int TimeoutHomeSegundos = 30;

        internal static bool IsConTilde(string? ruta) => ruta is not null && (ruta == "~" || ruta.StartsWith("~/", StringComparison.Ordinal));

        // La ruta con '~' expandida, o la misma si no empieza por '~' o '~/'. El directorio es el de la conexión de la sesión de
        // la llamada, nunca el de la sesión a la que lleve el destino al terminar. Sin directorio de partida, error sin hacer
        // nada (la causa medida), como las rutas relativas. Con herramientaEscritura (las que van por el shell: escritura,
        // reemplazo, subida), si aún no está medido lo mide el shell al abrirse, como para una relativa
        // (DirectorioDeLasRelativasAsync): antes de abrirlo se comprueba si la conexión es de solo lectura, el shell es el que
        // va a escribir (su perfil decide si hay directorio de partida) y un ~/.bashrc que cierra los canales exec no impide
        // repararlo. Antes se medía siempre por un canal exec: abría un canal en un destino de solo lectura por su dirección
        // antes del rechazo, y con un perfil de login que cambiaba HOME la escritura se hacía en el directorio de la cuenta
        // aunque la conexión se quedara sin directorio de partida al abrirse el shell. El directorio queda en la llamada
        // (SesionDeLlamada.HomeExigido): sus peticiones del shell solo se envían a un shell que lo tenga.
        private async Task<string> ExpandirTildeAsync(SesionDeLlamada llamada, string ruta, CancellationToken cancellationToken, string? herramientaEscritura = null, string que = "La escritura en", Guid grupo = default)
        {
            if (!IsConTilde(ruta))
                return ruta;

            CapturaHome? home = herramientaEscritura is null
                ? await gestor.HomeDeLaConexionAsync(llamada, TimeoutForzado ?? TimeSpan.FromSeconds(TimeoutHomeSegundos), cancellationToken).ConfigureAwait(false)
                : await HomePorElShellAsync(llamada, ruta, herramientaEscritura, que, grupo == default ? Guid.NewGuid() : grupo, cancellationToken).ConfigureAwait(false);
            string directorio = home?.Directorio ?? throw new NativeSshException($"No se ha hecho nada con '{ruta}': '~' es el directorio de la cuenta y {SesionShell.DescribirSinHome(home)}. Pasa la ruta absoluta.{SesionShell.RecuperacionSinHome(home)}");
            llamada.HomeExigido = directorio;
            // La ruta ya pasó ExigirValorLiteral, que rechaza los saltos de línea y los retornos de carro; el directorio de la
            // cuenta lo da el servidor y la ruta expandida va en las respuestas y los errores de todas las herramientas: con un
            // carácter de control (una secuencia de terminal, un salto) o un separador de línea en su nombre, no se usa (antes
            // solo se miraban el salto y el retorno de carro).
            int control = directorio.AsSpan().IndexOfAnyInRange('\u0000', '\u001f') is var c0 and >= 0 ? c0
                : directorio.AsSpan().IndexOfAnyInRange('\u007f', '\u009f') is var c1 and >= 0 ? c1
                : directorio.AsSpan().IndexOfAny('\u2028', '\u2029');
            return control >= 0
                ? throw new NativeSshException($"No se ha hecho nada con '{ruta}': el directorio de la cuenta tiene en su nombre un carácter de control o un separador de línea (código {((int)directorio[control]).ToString(System.Globalization.CultureInfo.InvariantCulture)}). Pasa la ruta absoluta.")
                : ExpandirTilde(ruta, directorio);
        }

        // '~' → home; '~/x' → home/x (sin barra doble si home es '/').
        internal static string ExpandirTilde(string ruta, string home) =>
            ruta == "~" ? home : (home.EndsWith('/') ? home : home + "/") + ruta[2..];
    }
}

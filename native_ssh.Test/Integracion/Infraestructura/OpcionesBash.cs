using System.Linq;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Las opciones de bash ('shopt' y 'set -o') del shell de la sesión recién abierto, frente a las de un bash interactivo
    // normal con el mismo entorno. El normal lo lanza el propio perfil al acabar: con el entorno que deja al bash de la sesión,
    // en el mismo terminal y con los argumentos del 'exec' de la apertura. Lo que cambie entre los dos lo hacen las líneas de
    // native_ssh.
    internal static class OpcionesBash
    {
        // Con 'builtin': una función del perfil llamada 'shopt' o 'set' no contesta en su lugar.
        internal const string Orden = "builtin shopt -p; builtin set +o";

        // Donde deja las suyas el bash normal, en el $HOME de la cuenta.
        internal const string Archivo = ".ns_opciones";

        // Las que la apertura apaga a propósito, las encienda bash o el perfil: en la línea de inicialización y, la edición de
        // línea, en la de las rutas (ConstructorComando.EscribirLineaInicializacion y EscribirRutas).
        private static readonly string[] Apagadas = ["allexport", "emacs", "history", "keyword", "monitor", "verbose", "vi", "xtrace"];

        internal static string Perfil(string perfil) =>
            $"{perfil}\nHISTFILE=/dev/null env -u ENV bash --noediting --norc --noprofile -i >\"$HOME/{Archivo}\" 2>/dev/null <<'FIN'\n{Orden}\nFIN\n";

        // Los nombres de las que no están igual en los dos.
        internal static string[] Cambiadas(string normal, string sesion)
        {
            Dictionary<string, string> deLaSesion = Leer(sesion);
            Dictionary<string, string> delNormal = Leer(normal);
            return deLaSesion.Keys.Order(StringComparer.Ordinal).SequenceEqual(delNormal.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal)
                ? [.. delNormal.Where(o => deLaSesion[o.Key] != o.Value).Select(o => o.Key.Split(' ')[1]).Order(StringComparer.Ordinal)]
                : throw new InvalidOperationException($"Los dos shells no dan la misma lista de opciones.\nnormal:\n{normal}\nsesión:\n{sesion}");
        }

        // Las que tienen que cambiar: las de la lista que el bash normal tiene encendidas.
        internal static string[] ApagadasAProposito(string normal)
        {
            Dictionary<string, string> delNormal = Leer(normal);
            return [.. Apagadas.Where(o => delNormal[$"set {o}"] == "-o")];
        }

        // 'shopt -s|-u nombre' y 'set -o|+o nombre', cada una por su orden y su nombre.
        private static Dictionary<string, string> Leer(string texto) =>
            texto.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ')).ToDictionary(p => $"{p[0]} {p[2]}", p => p[1], StringComparer.Ordinal);
    }
}

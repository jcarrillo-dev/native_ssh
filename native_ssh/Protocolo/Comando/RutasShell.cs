using System.Buffers;
using System.Text;
using NativeSsh.Buffers;
using NativeSsh.Comun;

namespace NativeSsh.Protocolo.Comando
{
    // Los programas con que las líneas del protocolo lanzan sus procesos limpios (ConstructorComando: E, V, T, G, K y el lector
    // de las escrituras), medidos al abrir el shell (EscribirCapturaPath) y usados después por su ruta absoluta, nunca por su
    // nombre: un alias, una función, PATH, hash o 'enable' de un comando anterior no los alcanzan. Bash es el del propio shell
    // ('$BASH' que sea el mismo archivo que /proc/$$/exe); env, base64 y stty, el primero de sus candidatos fijos que exista y
    // sea ejecutable. SttyG: el estado del terminal al abrir ('stty -g'), que la cola y la red restauran antes de leer (un
    // comando que deja el terminal sin modo canónico, 'stty raw', rompía la línea siguiente). Sin todas, el shell no abre.
    // Sudo: la de sudo=true de las herramientas (el lanzador, ConstructorComando.LANZADOR), el primero de sus candidatos que
    // exista y sea ejecutable, o "" si no hay ninguno (sudo=true falla entonces sin ejecutar nada); nunca el del PATH del
    // shell, que un perfil o un comando pueden cambiar. Usuario: el de la cuenta ('id -un' por su ruta, al abrir), con el
    // que guardarSalida compone la ruta de su archivo; null si no se pudo medir o lleva caracteres que la ruta no admite
    // (guardarSalida falla entonces con su motivo). SudoSinPermiso: la primera candidata de sudo que existe y este usuario
    // no puede ejecutar (p. ej. 4750 root:root sin ser del grupo), o ""; solo cuenta sin Sudo, para que el error diga que
    // está y no se puede ejecutar (ConstructorComando.MensajeSinSudoPara), no que no está.
    public sealed record RutasShell(string Bash, string Env, string Base64, string Stty, string SttyG, string Sudo = "", string? Usuario = null, string SudoSinPermiso = "")
    {
        private static readonly SearchValues<char> Hexadecimales = SearchValues.Create("0123456789abcdef:");
        private static readonly SearchValues<char> CaracteresRuta = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._+-/");

        public static readonly string[] CandidatasEnv = ["/usr/bin/env", "/bin/env"];
        public static readonly string[] CandidatasBase64 = ["/usr/bin/base64", "/bin/base64"];
        public static readonly string[] CandidatasStty = ["/usr/bin/stty", "/bin/stty"];
        public static readonly string[] CandidatasSudo = ["/usr/bin/sudo", "/bin/sudo", "/usr/local/bin/sudo", "/usr/sbin/sudo", "/sbin/sudo"];
        public static readonly string[] CandidatasId = ["/usr/bin/id", "/bin/id"];
        private static readonly SearchValues<char> CaracteresUsuario = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._@-");

        // Lee "__NSE_<id>_\n<bash>\n<env>\n<base64>\n<stty>\n<stty -g>\n<sudo>\n<usuario>\n<sudo sin permiso>\n__NSF_<id>_\n", exactamente una
        // vez. Las rutas de env, base64, stty y sudo (las dos) vuelven con la grafía con que se buscaron ('/./', '//'), que se normaliza y tiene que ser uno
        // de sus candidatos; los de sudo, los mismos con que se buscó (candidatasSudo: CandidatasSudo, salvo en las pruebas,
        // ProgramasPrueba). La de bash solo puede llevar letras, cifras y '._+-/' y tiene menos de MaxCaracteresRutaBash: va entre
        // comillas dobles en cada línea. 'secretos': los de la sesión del shell, con que se tapa lo que cita el motivo.
        public static bool TryLeer(ReadOnlySpan<byte> salida, Guid id, string[] candidatasSudo, out RutasShell? rutas, out string motivo, SecretosSesion? secretos = null)
        {
            rutas = null;
            string texto = Encoding.UTF8.GetString(salida).Replace("\r\n", "\n", StringComparison.Ordinal);
            string inicio = $"__NSE_{id:N}_\n";
            string fin = $"\n__NSF_{id:N}_";
            int posicion = texto.IndexOf(inicio, StringComparison.Ordinal);
            int final = posicion < 0 ? -1 : texto.IndexOf(fin, posicion + inicio.Length, StringComparison.Ordinal);
            if (posicion < 0 || final < 0 || texto.IndexOf(inicio, posicion + 1, StringComparison.Ordinal) >= 0)
            {
                motivo = "sin las marcas de las rutas, o repetidas";
                return false;
            }

            string[] campos = texto[(posicion + inicio.Length)..final].Split('\n');
            if (campos.Length != 8)
            {
                motivo = $"con {campos.Length} campos en vez de 8";
                return false;
            }

            string bash = campos[0];
            string? env = Candidata(campos[1], CandidatasEnv);
            string? base64 = Candidata(campos[2], CandidatasBase64);
            string? stty = Candidata(campos[3], CandidatasStty);
            string g = campos[4];
            string? sudo = campos[5].Length == 0 ? string.Empty : Candidata(campos[5], candidatasSudo);
            string usuario = campos[6];
            string? sudoSinPermiso = campos[7].Length == 0 ? string.Empty : Candidata(campos[7], candidatasSudo);
            if (bash.Length >= MaxCaracteresRutaBash)
                motivo = $"el bash de la sesión está en una ruta de {bash.Length} caracteres, y native_ssh la admite de menos de {MaxCaracteresRutaBash} ('{Citar(bash, secretos)}')";
            else if (!IsRutaSegura(bash))
                motivo = $"el bash de la sesión no está en una ruta absoluta de caracteres seguros ('{Citar(bash, secretos)}')";
            else if (env is null || base64 is null || stty is null)
                motivo = $"no se encontró env, base64 o stty en sus rutas de siempre ('{Citar(campos[1], secretos)}', '{Citar(campos[2], secretos)}', '{Citar(campos[3], secretos)}')";
            else if (g.Length < 20 || g.AsSpan().ContainsAnyExcept(Hexadecimales))
                motivo = $"'stty -g' no dio el estado del terminal ('{Citar(g, secretos)}')";
            else if (sudo is null)
                motivo = $"la ruta de sudo no es una de sus candidatas ('{Citar(campos[5], secretos)}')";
            else if (sudoSinPermiso is null)
                motivo = $"la ruta de sudo sin permiso de ejecución no es una de sus candidatas ('{Citar(campos[7], secretos)}')";
            else
            {
                rutas = new RutasShell(bash, env, base64, stty, g, sudo, IsUsuarioValido(usuario) ? usuario : null, sudoSinPermiso);
                motivo = string.Empty;
                return true;
            }

            DepuracionInterna.Escribir($"rutas del shell no válidas: {motivo}");
            return false;
        }

        // Un campo medido, citado en el motivo (que va al error de la apertura): texto corto del servidor, tapado con los secretos
        // de la sesión, acotado y escapado, en ese orden (CitarTextoCortoServidor), una sola vez: quien cita el motivo no lo vuelve
        // a sanear. Antes se escapaba entero y el error lo recortaba ya escapado: se llevaba la comilla que cerraba la cita y podía
        // partir un \uXXXX. Solo la copia que se cita: lo que se guarda y se compara sigue siendo lo medido.
        private static string Citar(string campo, SecretosSesion? secretos) => NativeSsh.Herramientas.HerramientasSsh.CitarTextoCortoServidor(campo, secretos);

        // La ruta de bash más larga que se admite (en caracteres), sin contar este.
        private const int MaxCaracteresRutaBash = 512;

        // La ruta sin la grafía aleatoria ('/./' y '//' repetidos), si es una de las candidatas.
        private static string? Candidata(string medida, string[] candidatas)
        {
            string normal = medida;
            string anterior;
            do
            {
                anterior = normal;
                normal = normal.Replace("/./", "/", StringComparison.Ordinal).Replace("//", "/", StringComparison.Ordinal);
            }
            while (!string.Equals(anterior, normal, StringComparison.Ordinal));

            return Array.IndexOf(candidatas, normal) >= 0 ? normal : null;
        }

        // Un nombre que va tal cual en la ruta de guardarSalida, entre comillas simples: letras, cifras, '.', '_', '@' y '-', sin
        // ser '.' ni '..'.
        private static bool IsUsuarioValido(string usuario) =>
            usuario.Length is > 0 and < 256 && usuario is not ("." or "..") && !usuario.AsSpan().ContainsAnyExcept(CaracteresUsuario);

        private static bool IsRutaSegura(string ruta) =>
            ruta.Length is > 1 and < MaxCaracteresRutaBash && ruta[0] == '/' && !ruta.AsSpan().ContainsAnyExcept(CaracteresRuta);
    }
}

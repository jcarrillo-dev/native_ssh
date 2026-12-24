using System.Collections.Concurrent;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // Los sshd propios de las pruebas corren confinados (pruebas/sshd-local.sh): sus sesiones están en un espacio de nombres
    // de usuario y de montaje en el que sudo, su, pkexec, doas, run0, sudoedit y systemd-run son un stub que no hace nada, el
    // bus del sistema y los demás sockets de /run no admiten su conexión, /run/user/<uid>, ~/.ssh y el directorio de gpg están
    // vacíos, el agente de SSH_AUTH_SOCK está tapado, el home real es de solo lectura y ningún programa con setuid gana
    // privilegios (el uid 0 del anfitrión no está mapeado), y el propio script lo comprueba con una sesión antes de dar el sshd
    // por arrancado. Lo que no carga el arnés de programas
    // (ArnesProgramas: el binario NativeSsh lanzado como subproceso, por stdio o por HTTP) solo puede conectarse a ellos:
    // native_ssh no acepta una clave de host que no esté en su known_hosts, y el directorio de ssh que recibe solo puede
    // llevar claves de sshd confinados que arrancó este proceso. Cerrado por defecto: sin directorio, uno nuevo y vacío (no
    // se puede conectar a nada). Frente a qué no protege: la cuenta de pruebas del sshd del sistema (CuentaPruebas) no se
    // puede confinar sin root, así que el binario no se conecta a ella; y un contenedor (isServidorAjeno) lleva su propio sudo.
    internal static class SshdConfinados
    {
        private const string VariableDirectorio = "NATIVE_SSH_DIRECTORIO_SSH";

        // Las claves de host (tipo y clave, sin el nombre del host) de los sshd confinados que arrancó este proceso.
        private static readonly ConcurrentDictionary<string, byte> Claves = new(StringComparer.Ordinal);

        // Anota las claves del known_hosts de un sshd confinado.
        internal static void Registrar(string rutaKnownHosts)
        {
            foreach (string clave in ClavesDe(rutaKnownHosts))
                _ = Claves.TryAdd(clave, 0);
        }

        // Deja el entorno del binario sin acceso a ningún sshd que no esté confinado: sin NATIVE_SSH_DIRECTORIO_SSH, uno nuevo
        // y vacío; con él, cada clave de su known_hosts y known_hosts2 tiene que ser de un sshd confinado de este proceso. Si
        // no, lanza antes de arrancar nada.
        internal static void CerrarEntorno(IDictionary<string, string?> entorno)
        {
            if (!entorno.TryGetValue(VariableDirectorio, out string? directorio) || string.IsNullOrEmpty(directorio))
            {
                entorno[VariableDirectorio] = NuevoDirectorioVacio();
                return;
            }

            Exigir(directorio);
        }

        // Lanza si algún known_hosts del directorio lleva una clave que no es de un sshd confinado de este proceso.
        internal static void Exigir(string directorio)
        {
            foreach (string nombre in (string[])["known_hosts", "known_hosts2"])
            {
                string ruta = Path.Combine(directorio, nombre);
                if (!File.Exists(ruta))
                    continue;

                foreach (string clave in ClavesDe(ruta))
                    if (!Claves.ContainsKey(clave))
                        throw new InvalidOperationException($"Arnés de pruebas cerrado: {ruta} lleva la clave de un servidor que no es un sshd confinado de las pruebas ({clave[..Math.Min(clave.Length, 40)]}…). El binario NativeSsh corre sin stubs: contra un shell de esta máquina fuera del confinamiento llegaría al sudo real. Solo un cliente creado para un contenedor (isServidorAjeno) puede ir a otro servidor.");
            }
        }

        // Las claves de un known_hosts: el tipo y la clave de cada línea (con un marcador @cert-authority o @revoked delante,
        // los dos campos siguientes). Una línea que no se entiende es un error con la línea: sin entenderla no se sabe a qué
        // servidor deja conectarse.
        private static List<string> ClavesDe(string ruta)
        {
            List<string> claves = [];
            foreach (string linea in File.ReadAllLines(ruta))
            {
                string texto = linea.Trim();
                if (texto.Length == 0 || texto.StartsWith('#'))
                    continue;

                string[] campos = texto.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                int primero = campos[0].StartsWith('@') ? 2 : 1;
                if (campos.Length < primero + 2)
                    throw new InvalidOperationException($"Una línea de {ruta} no tiene la forma de un known_hosts ('{texto}'): sin entenderla no se sabe a qué servidor deja conectarse.");
                claves.Add($"{campos[primero]} {campos[primero + 1]}");
            }

            return claves;
        }

        private static string NuevoDirectorioVacio()
        {
            string directorio = ArnesProgramas.NuevoDirectorioGrabador("ssh");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(directorio, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return directorio;
        }
    }
}

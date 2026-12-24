using System.Linq;
using System.Runtime.CompilerServices;
using NativeSsh.Configuracion;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // El directorio de temporales de subida de quien pasa las pruebas (/var/tmp/native_ssh-<usuario>/subidas, el de serie
    // del producto) es el mismo que usa su native_ssh de verdad: lo que una subida o una escritura volcada deja allí al
    // cortarse o fallar se conserva para reanudarla, y si lo deja una prueba se queda en el directorio del usuario (ocupa
    // sitio hasta el barrido y se mezcla con lo suyo), y el barrido de 24 h de una subida de prueba se lleva lo suyo. Lo que
    // tiene que hacer cada prueba que sube o vuelca:
    // - contra un sshd confinado de las pruebas (sshd-local.sh, por defecto; también por el binario, que no tiene opción para
    //   el prefijo): nada, el /var/tmp de sus sesiones es un tmpfs de ese sshd;
    // - en el proceso de pruebas contra un sshd con la vista del anfitrión (sin confinar), llevar sus temporales a un
    //   directorio suyo (OpcionesNativeSsh.PrefijoParciales).
    // Esto vigila que ninguna se quede sin hacerlo: anota lo que hay al cargar el ensamblado y, al terminar todas las pruebas,
    // lo que haya de más es un error que lo nombra. No borra nada, ni por nombre: allí hay temporales del usuario.
    internal static class GuardianSubidas
    {
        internal static string Directorio { get; } = $"{new OpcionesNativeSsh().PrefijoParciales}-{Environment.UserName}/subidas";

        private static readonly HashSet<string> AlEmpezar = Listar();

        [ModuleInitializer]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "La lista inicial tiene que tomarse antes de que ninguna prueba suba nada.")]
        internal static void Instalar() => _ = AlEmpezar.Count;

        // Lo que hay ahora y no estaba al cargar el ensamblado.
        internal static string[] Nuevos() => [.. Listar().Where(nombre => !AlEmpezar.Contains(nombre)).Order(StringComparer.Ordinal)];

        // El error del cierre del ensamblado, o null si no queda nada nuevo.
        internal static string? Describir() =>
            Nuevos() is { Length: > 0 } nuevos
                ? $"Las pruebas dejaron {nuevos.Length} temporal(es) de subida en {Directorio}, el directorio de subidas de la cuenta que las pasa: {string.Join(", ", nuevos)}. Contra un sshd confinado de las pruebas no llegan ahí (su /var/tmp es otro): mira si la prueba usó un sshd con la vista del anfitrión sin llevar sus temporales a un directorio suyo (OpcionesNativeSsh.PrefijoParciales) o si el confinamiento falló. Bórralos tú por su nombre: el resto de ese directorio es del usuario."
                : null;

        private static HashSet<string> Listar() =>
            Directory.Exists(Directorio) ? [.. Directory.GetFileSystemEntries(Directorio).Select(ruta => Path.GetFileName(ruta))] : [];
    }
}

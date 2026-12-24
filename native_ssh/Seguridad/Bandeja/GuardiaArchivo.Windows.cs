using NativeSsh.Comun;

namespace NativeSsh.Seguridad.Bandeja
{
    // Windows: el bloqueo es el de compartición del propio sistema. La guardia abre con FileShare.Read (nadie más puede abrirlo
    // en exclusiva mientras exista); el barrido abre en exclusiva (FileShare.None) con DeleteOnClose: si alguien lo tiene
    // abierto, la apertura falla y no se borra.
    internal static partial class GuardiaArchivo
    {
        public static partial FileStream AbrirGuardia(string ruta) => new(ruta, FileMode.Open, FileAccess.Read, FileShare.Read);

        public static partial bool BorrarSiLibre(string ruta)
        {
            try
            {
                using FileStream borrado = new(ruta, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.DeleteOnClose);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Flujo normal: otro lo tiene abierto o desapareció; se mira en el siguiente barrido.
                DepuracionInterna.Escribir($"barrido de logs: '{ruta}' en uso o inaccesible, no se borra: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }
    }
}

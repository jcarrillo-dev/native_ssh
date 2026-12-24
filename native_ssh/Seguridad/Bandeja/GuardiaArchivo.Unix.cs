using System.Runtime.InteropServices;
using NativeSsh.Comun;

// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
#pragma warning disable CA1416

namespace NativeSsh.Seguridad.Bandeja
{
    // macOS y los demás Unix: el mismo flock(2) propio, con los mismos valores (LOCK_SH 1, LOCK_EX 2, LOCK_NB 4) sobre el descriptor del FileStream. Compartido (LOCK_SH | LOCK_NB) en la guardia; exclusivo sin
    // esperar (LOCK_EX | LOCK_NB) en el barrido: falla mientras otro descriptor (de este u otro proceso) tenga el compartido.
    internal static partial class GuardiaArchivo
    {
        private const int Compartido = 1; // LOCK_SH
        private const int Exclusivo = 2; // LOCK_EX
        private const int SinEsperar = 4; // LOCK_NB

        public static partial FileStream AbrirGuardia(string ruta)
        {
            FileStream guardia = new(ruta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (Flock((int)guardia.SafeFileHandle.DangerousGetHandle(), Compartido | SinEsperar) != 0)
                DepuracionInterna.Escribir($"flock compartido de la guardia de '{ruta}' falló ({Marshal.GetLastPInvokeError()}): otro barrido podría borrarlo");
            return guardia;
        }

        public static partial bool BorrarSiLibre(string ruta)
        {
            try
            {
                using FileStream archivo = new(ruta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (Flock((int)archivo.SafeFileHandle.DangerousGetHandle(), Exclusivo | SinEsperar) != 0)
                {
                    // Flujo normal: otro lo tiene (EWOULDBLOCK) o flock no se puede usar aquí; en los dos casos no se borra.
                    DepuracionInterna.Escribir($"barrido de logs: '{ruta}' sin bloqueo exclusivo ({Marshal.GetLastPInvokeError()}), no se borra");
                    return false;
                }

                File.Delete(ruta);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Flujo normal: desapareció o no se puede abrir; se mira en el siguiente barrido.
                DepuracionInterna.Escribir($"barrido de logs: '{ruta}' inaccesible, no se borra: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static partial int Flock(int descriptor, int operacion);
    }
}

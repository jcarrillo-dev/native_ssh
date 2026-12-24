using Microsoft.Win32.SafeHandles;

namespace NativeSsh.Herramientas.Transferencia
{
    // Windows: FileShare.None es un bloqueo obligatorio; un archivo abierto sin FILE_SHARE_DELETE no se puede renombrar ni
    // borrar, así que se cierra antes. Si otro proceso lo abre en ese hueco, el renombrado o el borrado fallan
    // (ERROR_SHARING_VIOLATION) y la bajada da ese error, sin decir que colocó o borró nada. Abrirlo mientras otro lo tiene falla con ERROR_SHARING_VIOLATION o ERROR_LOCK_VIOLATION.
    // Los nombres, sin distinguir mayúsculas (NTFS de serie).
    internal static partial class ParcialBajada
    {
        private const int CompartidoNoPermitido = unchecked((int)0x80070020); // ERROR_SHARING_VIOLATION
        private const int Bloqueado = unchecked((int)0x80070021); // ERROR_LOCK_VIOLATION

        public static partial void Colocar(SafeFileHandle local, string parcial, string rutaLocal, bool isSobrescribir)
        {
            local.Dispose();
            AntesDeRenombrarPrueba.Value?.Invoke(parcial);
            File.Move(parcial, rutaLocal, isSobrescribir);
        }

        public static partial void Borrar(SafeFileHandle local, string parcial)
        {
            local.Dispose();
            AntesDeBorrarPrueba.Value?.Invoke(parcial);
            File.Delete(parcial);
        }

        // El modo de compartir de la apertura (FileShare.None) es el bloqueo, y es obligatorio: ya está tomado.
        public static partial string? TomarBloqueo(SafeFileHandle local, string parcial) => null;

        // Abierto sin FILE_SHARE_DELETE, nadie puede renombrarlo ni borrarlo: el nombre es el del archivo abierto.
        public static partial bool IsMismoArchivo(SafeFileHandle local, string parcial) => true;

        public static partial bool IsEnUso(IOException ex) => ex.HResult is CompartidoNoPermitido or Bloqueado;

        public static partial string NombreComparable(string nombre) => nombre.ToUpperInvariant();
    }
}

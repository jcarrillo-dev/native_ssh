// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
namespace NativeSsh.Seguridad.Permisos
{
    // En Linux: WSL (se mira una vez) y el montaje de la ruta, como en PermisosArchivo.Linux.cs.
    internal static partial class DiscoWindows
    {
        private static readonly bool IsWsl = PermisosArchivo.DetectarWsl();

        private static partial bool IsDiscoWindowsDelSistema(string ruta) =>
            IsWsl && PermisosArchivo.LeerMontajeDelSistema(ruta) is { IsWindows: true };
    }
}

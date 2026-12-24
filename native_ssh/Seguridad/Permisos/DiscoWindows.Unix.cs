// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
namespace NativeSsh.Seguridad.Permisos
{
    // Fuera de Linux no hay WSL.
    internal static partial class DiscoWindows
    {
        private static partial bool IsDiscoWindowsDelSistema(string ruta) => false;
    }
}

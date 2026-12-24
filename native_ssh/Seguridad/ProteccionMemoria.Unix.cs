// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
namespace NativeSsh.Seguridad
{
    // Fuera de Linux no se aplica PR_SET_DUMPABLE.
    internal static partial class ProteccionMemoria
    {
        private static partial string? DesactivarVolcadosDelSistema() => null;
    }
}

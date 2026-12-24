// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
namespace NativeSsh.Test.Utilidades
{
    internal static partial class SistemaCompilado
    {
        internal const string Nombre = "linux";

        private static bool IsElDelRuntime => OperatingSystem.IsLinux();
    }
}

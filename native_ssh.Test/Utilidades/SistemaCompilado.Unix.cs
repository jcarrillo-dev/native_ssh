// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
namespace NativeSsh.Test.Utilidades
{
    internal static partial class SistemaCompilado
    {
        internal const string Nombre = "unix";

        private static bool IsElDelRuntime => !OperatingSystem.IsLinux() && !OperatingSystem.IsWindows();
    }
}

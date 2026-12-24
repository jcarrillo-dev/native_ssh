// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
namespace NativeSsh.Test.Utilidades
{
    internal static partial class SistemaCompilado
    {
        internal const string Nombre = "windows";

        private static bool IsElDelRuntime => OperatingSystem.IsWindows();
    }
}

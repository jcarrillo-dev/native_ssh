// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
namespace NativeSsh.Configuracion
{
    // los demás Unix (macOS, FreeBSD…): el salto de línea del sistema (el Environment.NewLine de .NET), el único que la consola de .NET sangra en las
    // líneas siguientes de un mensaje (SimpleConsoleFormatter.WriteMessage).
    internal sealed partial class ProveedorLogsTapado
    {
        // Interno: la prueba que lo compara con el del runtime (LogsTapadoTests.ElSaltoCompilado_EsElDelRuntime) lo lee.
        internal const string SaltoDelSistema = "\n";
    }
}

// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
#pragma warning disable CA1416

using NativeSsh.Comun;

namespace NativeSsh.Seguridad.Permisos
{
    // Lo de macOS y los demás Unix: los permisos del archivo al que lleva la ruta (File.GetUnixFileMode sigue los enlaces).
    public sealed partial class PermisosArchivo
    {
        private const UnixFileMode PermisosAjenos = (UnixFileMode)0x3F; // 0077
        private const UnixFileMode EscrituraAjena = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "La de Linux usa la instancia (WSL2): las tres implementan el mismo método parcial.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Solo la de Linux lanza procesos (WSL2) que el token pueda cortar.")]
        private partial string? DescribirKnownHostsAbiertoDelSistema(string ruta, CancellationToken token)
        {
            try
            {
                UnixFileMode modo = File.GetUnixFileMode(ruta);
                return (modo & EscrituraAjena) != 0 ? AvisoKnownHosts(ruta, $"permisos {Octal((int)modo)}", "con chmod 600 se corrige") : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Flujo normal: sin poder leer el modo no hay aviso; al leerlo, el verificador de known_hosts dirá su propio error.
                DepuracionInterna.Escribir($"sin modo de {ruta}: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "La de Linux usa la instancia (WSL2): las tres implementan el mismo método parcial.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Solo la de Linux lanza procesos (WSL2) que el token pueda cortar.")]
        private partial string? DescribirClaveAbiertaDelSistema(string ruta, CancellationToken token)
        {
            try
            {
                UnixFileMode modo = File.GetUnixFileMode(ruta);
                return (modo & PermisosAjenos) != 0 ? MotivoModoAbierto(ruta, (int)modo) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // No se pudo leer: al abrirla, SSH.NET dará su propio motivo.
                DepuracionInterna.Escribir($"sin modo de la clave {ruta}: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }
    }
}

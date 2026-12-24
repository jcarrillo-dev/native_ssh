using System.Runtime.Versioning;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // sshd de una sola prueba: puerto libre del rango manual, directorio de estado temporal propio y líneas extra de
    // sshd_config (p. ej. "LogLevel DEBUG" para contar sesiones o "MaxSessions 5"). Dispose lo para y borra el directorio.
    [SupportedOSPlatform("linux")]
    public sealed class SshdPropio : IDisposable
    {
        // forceCommand: el shell interactivo forzado (por defecto el de sshd-local.sh, /bin/bash -l). isVistaDelAnfitrion: sin
        // confinar (SshdLocal), solo para pruebas en el proceso de pruebas que necesitan ver lo de root u otros usuarios.
        // entornoScript: variables más para sshd-local.sh (SshdLocal).
        public SshdPropio(string configuracionExtra, string? forceCommand = null, bool isVistaDelAnfitrion = false, IReadOnlyDictionary<string, string>? entornoScript = null)
        {
            Directorio = Path.Combine(Path.GetTempPath(), $"ns_sshd_{Guid.NewGuid():N}");
            try
            {
                // En otro puerto solo si sshd no pudo escuchar en el que dio Libre() porque ya estaba en uso.
                Sshd = SshdLocal.EnPuertoLibre(puerto => new SshdLocal(puerto, Directorio, forceCommand, configuracionExtra, isVistaDelAnfitrion, entornoScript));
            }
            catch (Exception ex)
            {
                // Relanza tras borrar el directorio de estado (xUnit no llamará a Dispose).
                NativeSsh.Comun.DepuracionInterna.Escribir($"sshd propio no arrancó: {ex.GetType().Name}: {ex.Message}");
                BorrarDirectorio();
                throw;
            }
        }

        public SshdLocal Sshd { get; }
        public string Directorio { get; }

        // Canales de sesión (shell y exec) abiertos ahora en el servidor por la última conexión aceptada, según su log
        // (necesita LogLevel DEBUG): los creados menos los liberados.
        public int SesionesAbiertas()
        {
            int abiertas = 0;
            foreach (string linea in File.ReadLines(Sshd.RutaLog))
                if (linea.Contains("Accepted publickey", StringComparison.Ordinal))
                    abiertas = 0;
                else if (linea.Contains("new session [server-session]", StringComparison.Ordinal))
                    abiertas++;
                else if (linea.Contains("free: server-session", StringComparison.Ordinal))
                    abiertas--;

            return abiertas;
        }

        public void Dispose()
        {
            try
            {
                Sshd.Dispose();
            }
            finally
            {
                BorrarDirectorio();
            }
        }

        private void BorrarDirectorio()
        {
            if (Directory.Exists(Directorio))
                Directory.Delete(Directorio, recursive: true);
        }
    }
}

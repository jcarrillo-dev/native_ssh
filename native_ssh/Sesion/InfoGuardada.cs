using System.Collections.Concurrent;

namespace NativeSsh.Sesion
{
    // Lo que ssh_info comprobó de un servidor, por sección (SesionShell.Info): solo los datos del servidor (los del sondeo) y la
    // hora a la que se comprobaron. Lo local de native_ssh (directorio de trabajo, solo lectura, sftp, canales rechazados,
    // arranque del shell, huella y algoritmos) no se guarda: ssh_info lo compone en cada llamada, para que no se sirva viejo. Va ligado a la huella de la clave de host con la que se comprobó: si la conexión vigente trae otra, se
    // descarta entero (ssh_info lo vuelve a comprobar). Dura lo que la sesión: ssh_disconnect lo olvida.
    public sealed class InfoGuardada(string? huellaHost)
    {
        public string? HuellaHost { get; } = huellaHost;

        public ConcurrentDictionary<string, SeccionInfo> Secciones { get; } = new(StringComparer.Ordinal);

        // Cuándo (Stopwatch.GetTimestamp) se olvidó cada sección por última vez (una herramienta que la usó dio 127): un sondeo
        // que empezó antes no la vuelve a guardar (HerramientasSsh.GuardarEnLaSesion).
        public ConcurrentDictionary<string, long> Olvidos { get; } = new(StringComparer.Ordinal);
    }

    // Una sección de ssh_info: los datos del sondeo que la comprobó (ya saneados), cuándo, lo que tardó ese sondeo y el PATH con
    // que corrió (SesionShell.PathLogin; null: el de sshd sin login). Con otro PATH vigente, lo guardado ya no vale: el
    // servidor puede dar otros programas (p. ej. un rg en un directorio que añade el perfil de login).
    public sealed record SeccionInfo(IReadOnlyDictionary<string, string> Datos, DateTimeOffset Hora, TimeSpan DuracionSondeo, string? PathSondeo);
}

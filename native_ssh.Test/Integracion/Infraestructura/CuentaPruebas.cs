using System.Diagnostics;
using System.Globalization;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Una cuenta de pruebas en un sshd que ya está en marcha (el del sistema), distinta de la de quien pasa las pruebas:
    // sus sesiones no pueden escribir en el home de este ni en su historial. Se toma del entorno (NATIVE_SSH_CUENTA_USUARIO,
    // NATIVE_SSH_CUENTA_PUERTO, NATIVE_SSH_CUENTA_CLAVE, NATIVE_SSH_CUENTA_KNOWN_HOSTS y, si no es 127.0.0.1,
    // NATIVE_SSH_CUENTA_HOST); sin NATIVE_SSH_CUENTA_USUARIO no hay, y la colección por defecto usa el sshd propio aislado.
    internal sealed record CuentaPruebas(string Usuario, string Host, string Puerto, string Clave, string KnownHosts)
    {
        internal static CuentaPruebas? DelEntorno()
        {
            string? usuario = Environment.GetEnvironmentVariable("NATIVE_SSH_CUENTA_USUARIO");
            if (string.IsNullOrEmpty(usuario))
                return null;

            static string Exigir(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } valor
                ? valor
                : throw new InvalidOperationException($"NATIVE_SSH_CUENTA_USUARIO está puesta pero falta {variable}: la cuenta de pruebas necesita puerto, clave y known_hosts.");
            string host = Environment.GetEnvironmentVariable("NATIVE_SSH_CUENTA_HOST") is { Length: > 0 } h ? h : "127.0.0.1";
            return new CuentaPruebas(usuario, host, Exigir("NATIVE_SSH_CUENTA_PUERTO"), Exigir("NATIVE_SSH_CUENTA_CLAVE"), Exigir("NATIVE_SSH_CUENTA_KNOWN_HOSTS"));
        }

        // Lo que recibe sshd-local.sh en este modo (el directorio de estado es temporal: solo deja ahí home_pruebas).
        internal Dictionary<string, string> EntornoScript(string directorioEstado) => new()
        {
            ["NATIVE_SSH_DIR_ESTADO"] = directorioEstado,
            ["NATIVE_SSH_CUENTA_USUARIO"] = Usuario,
            ["NATIVE_SSH_CUENTA_HOST"] = Host,
            ["NATIVE_SSH_CUENTA_PUERTO"] = Puerto,
            ["NATIVE_SSH_CUENTA_CLAVE"] = Clave,
            ["NATIVE_SSH_CUENTA_KNOWN_HOSTS"] = KnownHosts
        };

        // Una orden en una sesión de la cuenta, sin leer ~/.ssh (configuración vacía, la clave y el known_hosts de la cuenta,
        // sin agente). Devuelve el código y la salida (y los errores).
        internal (int Codigo, string Salida) Ssh(string orden) =>
            Ejecutar("ssh", ["-F", "/dev/null", "-i", Clave, "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none", "-o", $"UserKnownHostsFile={KnownHosts}", "-o", "GlobalKnownHostsFile=/dev/null", "-o", "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-p", Puerto, $"{Usuario}@{Host}", orden]);

        private static (int Codigo, string Salida) Ejecutar(string programa, string[] argumentos)
        {
            ProcessStartInfo inicio = new(programa, argumentos) { RedirectStandardOutput = true, RedirectStandardError = true };
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = proceso.StandardOutput.ReadToEnd();
            proceso.WaitForExit();
            return (proceso.ExitCode, proceso.ExitCode == 0 ? salida : $"{salida}{errores.Result} (código {proceso.ExitCode.ToString(CultureInfo.InvariantCulture)})");
        }
    }
}

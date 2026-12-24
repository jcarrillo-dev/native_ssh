namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Lo que explica un intento de conexión fallido en el diagnóstico de una prueba por el binario: del log del binario (con
    // NATIVE_SSH_NIVEL_LOG=Debug), las líneas de los EventId 15 (un intento fallido, con el código del fallo de socket o el motivo
    // de desconexión de SSH.NET) y 16 (uno que canceló quien lo pidió), cabecera y mensaje juntos; del sshd.log, las de
    // PerSourcePenalties de OpenSSH 9.8 o posterior («srclimit_penalise»): tras unas 15–20 conexiones cortadas antes de
    // autenticarse desde la misma dirección, el sshd cierra las siguientes sin mandar su identificación durante unos 15 s, y el
    // intento sale como SshConnectionException(ConnectionLost). El sshd de las pruebas no lo apaga (su configuración es la de
    // serie): se reconoce por estas líneas.
    internal static class DiagnosticoConexion
    {
        internal static string Lineas(string sshdLog, string erroresBinario)
        {
            string[] lineas = erroresBinario.Split('\n');
            List<string> vistas = [];
            for (int i = 0; i + 1 < lineas.Length; i++)
                if (lineas[i].Contains("NativeSsh.Sesion[15]", StringComparison.Ordinal) || lineas[i].Contains("NativeSsh.Sesion[16]", StringComparison.Ordinal))
                    vistas.Add($"{lineas[i].Trim()} {lineas[i + 1].Trim()}");
            foreach (string linea in sshdLog.Split('\n'))
                if (linea.Contains("srclimit_penalise", StringComparison.Ordinal))
                    vistas.Add(linea.Trim());
            return string.Join('\n', vistas);
        }
    }
}

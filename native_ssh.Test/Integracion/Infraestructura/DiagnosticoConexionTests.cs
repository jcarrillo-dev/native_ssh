using FluentAssertions;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Lo que el diagnóstico de las pruebas de MaxSessions 1 por el binario saca aparte para explicar un intento de conexión
    // fallido (DiagnosticoConexion): del log del binario, los EventId 15 (con el código del fallo de socket o el motivo de
    // desconexión de SSH.NET) y 16 (el cancelado), cabecera y mensaje juntos; del sshd.log, las líneas de PerSourcePenalties de
    // OpenSSH 9.8 o posterior (srclimit_penalise). Las del sshd son las de un sshd real que penalizó a 127.0.0.1.
    public sealed class DiagnosticoConexionTests
    {
        [Fact]
        public void Lineas_DanLosEventosDeLaConexionYLaPenalizacionDelSshd()
        {
            // Arrange
            const string Errores = "info: NativeSsh.Arranque[1]\n      Arrancado.\ndbug: NativeSsh.Sesion[15]\n      Falló la conexión con ana@127.0.0.1:20022: SshConnectionException(ConnectionLost).\ndbug: NativeSsh.Sesion[16]\n      Se canceló la conexión con ana@127.0.0.1:20022 (quien la pidió dejó de esperarla): OperationCanceledException ← SocketException(OperationAborted).\n";
            const string Sshd = "debug1: Connection from 127.0.0.1 port 40000\nsrclimit_penalise: ipv4: new 127.0.0.1/32 deferred penalty of 1.000 seconds for penalty: connections without attempting authentication\nsrclimit_penalise: 127.0.0.1/32: activating ipv4 penalty of 15.622 seconds for penalty: connections without attempting authentication\n";

            // Act
            string lineas = DiagnosticoConexion.Lineas(Sshd, Errores);

            // Assert
            _ = lineas.Split('\n').Should().Equal(
                "dbug: NativeSsh.Sesion[15] Falló la conexión con ana@127.0.0.1:20022: SshConnectionException(ConnectionLost).",
                "dbug: NativeSsh.Sesion[16] Se canceló la conexión con ana@127.0.0.1:20022 (quien la pidió dejó de esperarla): OperationCanceledException ← SocketException(OperationAborted).",
                "srclimit_penalise: ipv4: new 127.0.0.1/32 deferred penalty of 1.000 seconds for penalty: connections without attempting authentication",
                "srclimit_penalise: 127.0.0.1/32: activating ipv4 penalty of 15.622 seconds for penalty: connections without attempting authentication");
        }
    }
}

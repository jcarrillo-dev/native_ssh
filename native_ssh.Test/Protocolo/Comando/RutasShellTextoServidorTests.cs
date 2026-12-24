using System.Text;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Protocolo.Comando
{
    // Las rutas que midió el shell y que el error de la apertura cita cuando no valen (el motivo de RutasShell.TryLeer) son texto
    // del servidor: salen escapadas, sin retornos de carro, secuencias ANSI, C1 ni separadores crudos. Lo que se guarda y se
    // compara no cambia: solo se escapa la copia que se cita.
    public sealed class RutasShellTextoServidorTests
    {
        private static readonly Guid Id = Guid.Parse("0123456789abcdef0123456789abcdef");
        private const string G = "500:5:bf:8a3b:3:1c:7f:15:4:0:1:0:11:13:1a:0:12:f:17:16:0:0:0";
        private const string Hostil = "/tmp/x\rwarn: NativeSsh.FalsoCR[998]\u2028\u001b[2K\u0085";
        private const string HostilEscapado = "/tmp/x\\rwarn: NativeSsh.FalsoCR[998]\\u2028\\u001B[2K\\u0085";

        private static byte[] Salida(string[] campos) =>
            Encoding.UTF8.GetBytes($"ruido\n__NSE_{Id:N}_\n{string.Join('\n', campos)}\n__NSF_{Id:N}_\n");

        // Cada campo que cita un motivo: bash, env, base64 y stty (los tres, en el mismo), 'stty -g', sudo y sudo sin permiso.
        public static TheoryData<int> Campos => [0, 1, 2, 3, 4, 5, 7];

        [Theory]
        [MemberData(nameof(Campos))]
        public void Motivo_ConUnCampoHostil_LoCitaEscapado(int campo)
        {
            // Arrange
            string[] campos = ["/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", G, "/usr/bin/sudo", "ana", ""];
            campos[campo] = Hostil;

            // Act
            bool isLeidas = RutasShell.TryLeer(Salida(campos), Id, RutasShell.CandidatasSudo, out RutasShell? rutas, out string motivo);

            // Assert
            _ = isLeidas.Should().BeFalse();
            _ = rutas.Should().BeNull();
            _ = motivo.Should().Contain(HostilEscapado).And.NotContain("\r").And.NotContain("\u2028").And.NotContain("\u001b").And.NotContain("\u0085");
        }

        // Un campo largo (un 'stty -g' de 600 caracteres que empieza por un separador de línea) se cita una sola vez acotado: sus
        // primeros 256 caracteres, «…» y la comilla que cierra la cita, escapado después de acotar (el escape no se parte). Antes
        // se citaba entero y el error de la apertura lo recortaba ya escapado: se llevaba la comilla de cierre y podía partir un
        // \uXXXX.
        [Fact]
        public void Motivo_ConUnCampoLargo_LoCitaAcotadoUnaVezConSuCierre()
        {
            // Arrange
            string[] campos = ["/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", "\u2028" + new string('A', 600), "/usr/bin/sudo", "ana", ""];

            // Act
            bool isLeidas = RutasShell.TryLeer(Salida(campos), Id, RutasShell.CandidatasSudo, out _, out string motivo);

            // Assert
            _ = isLeidas.Should().BeFalse();
            _ = motivo.Should().Be($"'stty -g' no dio el estado del terminal ('\\u2028{new string('A', 255)}…')");
        }

        // El bash en una ruta de caracteres seguros pero de 512 caracteres o más: el motivo dice la longitud, no que tenga
        // caracteres que no son seguros.
        [Theory]
        [InlineData(512)]
        [InlineData(700)]
        public void Motivo_ConElBashEnUnaRutaLarga_DiceSuLongitud(int longitud)
        {
            // Arrange
            string bash = "/" + new string('b', longitud - 1);
            string[] campos = [bash, "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", G, "/usr/bin/sudo", "ana", ""];

            // Act
            bool isLeidas = RutasShell.TryLeer(Salida(campos), Id, RutasShell.CandidatasSudo, out _, out string motivo);

            // Assert
            _ = isLeidas.Should().BeFalse();
            _ = motivo.Should().Contain($"{longitud} caracteres").And.NotContain("de caracteres seguros");
        }
    }
}

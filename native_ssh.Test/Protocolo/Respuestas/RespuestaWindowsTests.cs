using FluentAssertions;
using NativeSsh.Protocolo.Respuestas;

namespace NativeSsh.Test.Protocolo.Respuestas
{
    // Primera capa contra Windows: la versión que anuncia OpenSSH for Windows (medida en Windows Server 2025, OpenSSH for Windows 9.5).
    public sealed class RespuestaWindowsTests
    {
        [Theory]
        [InlineData("SSH-2.0-OpenSSH_for_Windows_9.5", true)]
        [InlineData("SSH-2.0-OpenSSH_for_Windows_8.1", true)]
        [InlineData("SSH-2.0-OpenSSH_9.9", false)]
        [InlineData("SSH-2.0-dropbear_2022.83", false)]
        [InlineData("SSH-1.99-OpenSSH_for_Windows_8.1", true)]
        // VersionAddendum de un OpenSSH de Linux, o un comentario: no es el campo de software.
        [InlineData("SSH-2.0-OpenSSH_9.6 OpenSSH_for_Windows", false)]
        [InlineData("SSH-2.0-OpenSSH_9.6p1 Ubuntu-3ubuntu13 OpenSSH_for_Windows_9.5", false)]
        [InlineData("SSH-2.0-XOpenSSH_for_Windows_9.5", false)]
        [InlineData("OpenSSH_for_Windows_9.5", false)]
        [InlineData(null, false)]
        public void IsVersionWindows_SoloElPortDeMicrosoft(string? version, bool isEsperado) =>
            RespuestaWindows.IsVersionWindows(version).Should().Be(isEsperado);
    }
}

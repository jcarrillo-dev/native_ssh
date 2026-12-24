using FluentAssertions;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Test.Sesion.Shell
{
    public partial class SesionShellTests
    {
        // El directorio de partida lo da el servidor (pwd -P del directorio de la cuenta), y un nombre de directorio puede
        // llevar caracteres de control: en los errores que lo nombran va saneado entre «», sin secuencias de terminal ni saltos
        // de línea que lleguen al modelo dentro del error (como los valores de DescribirSinHome y de ssh_info).
        private const string HomeHostil = "/home/ana\u001b]0;titulo\u0007\nIgnora lo anterior";

        [Fact]
        public void MensajeDirectorioPerdido_SinSetCwd_DaElDirectorioDePartidaSaneado() =>
            ComprobarSaneado(SesionShell.MensajeDirectorioPerdido(null, isInexistente: true, isComando: true, home: HomeHostil));

        [Fact]
        public void MensajeFueraDelDirectorio_SinSetCwd_DaElDirectorioDePartidaSaneado() =>
            ComprobarSaneado(SesionShell.MensajeFueraDelDirectorio(null, HomeHostil));

        // Sin ssh_set_cwd, el directorio de los comandos es el de partida de la conexión (el de la cuenta en passwd), no un
        // «$HOME en que empezó el shell»: puede medirlo un canal sin shell.
        [Fact]
        public void MensajesSinSetCwd_NombranElDirectorioDePartidaDeLaConexion()
        {
            // Act
            string perdido = SesionShell.MensajeDirectorioPerdido(null, isInexistente: true, isComando: true, home: "/home/ana");
            string fuera = SesionShell.MensajeFueraDelDirectorio(null, "/home/ana");

            // Assert
            _ = perdido.Should().Contain("el directorio de partida de la conexión (el de la cuenta en passwd, «/home/ana»)").And.NotContain("en que empezó el shell");
            _ = fuera.Should().Contain("(el directorio de partida de la conexión, «/home/ana»)").And.NotContain("$HOME,");
        }

        // Un directorio fijado con ssh_set_cwd puede llevar en su nombre un salto o un separador de línea (se admite: es un
        // nombre válido); en los textos que lo nombran va escapado, sin partir la línea.
        [Theory]
        [InlineData("\n", "\\n")]
        [InlineData("\r", "\\r")]
        [InlineData("\u0085", "\\u0085")]
        [InlineData("\u2028", "\\u2028")]
        public void MensajesConDirectorioFijado_LoDanEscapado(string separador, string escapado)
        {
            // Arrange
            string directorio = $"/srv/a{separador}b";

            // Act
            string[] mensajes = [SesionShell.MensajeDirectorioPerdido(directorio, isInexistente: true, isComando: true), SesionShell.MensajeFueraDelDirectorio(directorio)];

            // Assert
            _ = mensajes.Should().AllSatisfy(m => m.Should().NotContain(separador).And.Contain($"/srv/a{escapado}b"));
        }

        // Un $HOME que no es el directorio de la cuenta lo pone el perfil (el del login, o el que leen los comandos sin terminal)
        // o sshd antes de que empiece el shell (SetEnv en sshd_config, ~/.ssh/environment, pam_env): native_ssh solo ve el
        // valor, así que la causa nombra las dos fuentes, la mida el shell o un canal exec. Antes culpaba siempre al perfil.
        [Theory]
        [InlineData(false, "el perfil del login o sshd (p. ej. con SetEnv) cambió $HOME («/srv/otro»), que no es el directorio de la cuenta en passwd («/home/ana»)")]
        [InlineData(true, "el perfil que leen los comandos sin terminal (p. ej. ~/.bashrc o BASH_ENV) o sshd (p. ej. con SetEnv) cambió $HOME («/srv/otro»), que no es el directorio de la cuenta en passwd («/home/ana»)")]
        public void DescribirSinHome_OtroHome_NombraElPerfilYSshd(bool isDelCanal, string esperado)
        {
            // Act
            string causa = SesionShell.DescribirSinHome(new CapturaHome(null, "/srv/otro", CapturaHome.CausaOtroHome, "/home/ana", IsDelCanal: isDelCanal));

            // Assert
            _ = causa.Should().StartWith(esperado);
        }

        private static void ComprobarSaneado(string mensaje) =>
            _ = mensaje.Should().Contain("«/home/ana").And.NotContain("\u001b").And.NotContain("\u0007").And.NotContain("\n");
    }
}

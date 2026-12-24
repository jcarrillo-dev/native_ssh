using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Protocolo.Salida
{
    // El directorio de partida de la conexión: lo que imprime el fragmento de ConstructorComando.EscribirHomeCuenta (en la
    // captura del shell y en un canal exec) y cómo lo lee LectorCapturaHome. El fragmento se prueba con el bash de la máquina
    // y la cuenta de quien pasa las pruebas (solo lee: no toca su directorio).
    public sealed class LectorCapturaHomeTests
    {
        private static readonly Guid Id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");

        private static string B64(string texto) => Convert.ToBase64String(Encoding.UTF8.GetBytes(texto));

        private static byte[] Bloque(string directorio, string home, string cuenta) =>
            Encoding.UTF8.GetBytes($"__NSH_{Id:N}_\n{directorio}\n__NSJ_{Id:N}_\n{B64(home + "\0" + cuenta)}\n__NSK_{Id:N}_\n");

        [Fact]
        public void Directorio_QuitaSoloElSaltoDePwd()
        {
            // Act: un directorio que termina en salto de línea, con el de 'pwd -P' detrás.
            CapturaHome leida = LectorCapturaHome.Leer(Bloque(B64("/home/ana\n\n"), "/home/ana\n", "/home/ana\n"), Id, 4096);

            // Assert
            _ = leida.Directorio.Should().Be("/home/ana\n");
        }

        [Theory]
        [InlineData('N')]
        [InlineData('E')]
        [InlineData('D')]
        [InlineData('X')]
        [InlineData('H')]
        public void SinDirectorio_ConservaLaCausaMedida(char causa)
        {
            // Act
            CapturaHome leida = LectorCapturaHome.Leer(Bloque($"-{causa}", "/otro", "/home/ana"), Id, 4096, isDelCanal: true);

            // Assert
            _ = leida.Directorio.Should().BeNull();
            _ = leida.Causa.Should().Be(causa);
            _ = leida.HomeLogin.Should().Be("/otro");
            _ = leida.HomeCuenta.Should().Be("/home/ana");
            _ = leida.IsDelCanal.Should().BeTrue();
        }

        [Fact]
        public void CausaDesconocida_NoSeTomaPorMedida() =>
            _ = LectorCapturaHome.Leer(Bloque("-Z", "/otro", "/home/ana"), Id, 4096).Causa.Should().Be(CapturaHome.CausaSinRespuesta);

        [Fact]
        public void SinLaUltimaMarca_NoHayDirectorio() =>
            _ = LectorCapturaHome.Leer(Encoding.UTF8.GetBytes($"__NSH_{Id:N}_\n{B64("/home/ana\n")}\n__NSJ_{Id:N}_\n{B64("/home/ana")}\n"), Id, 4096).Directorio.Should().BeNull();

        // El fragmento con el bash local: el directorio de la cuenta (passwd), no el $HOME del entorno; con otro $HOME, ninguno
        // y la causa; con un usuario que no está en passwd, ninguno; sin usuario, el del uid. Sin otro $HOME, el bash recibe el
        // directorio de la cuenta, como el que pone sshd en una sesión, y no el $HOME de quien pasa las pruebas: ese puede ser
        // otro (un temporal), y con él el fragmento da, como debe, la causa del $HOME distinto.
        [SupportedOSPlatform("linux")]
        [Theory]
        [Trait("Categoria", "SoloLinux")]
        [InlineData(true, false, null)]
        [InlineData(true, true, 'H')]
        [InlineData(false, false, null)]
        [InlineData(false, true, 'H')]
        public void Fragmento_ConBashReal_DaElDirectorioDeLaCuentaONingunoConSuCausa(bool isConUsuario, bool isOtroHome, char? causa)
        {
            // Arrange
            string usuario = Environment.UserName;
            string casa = BashLocal.Ejecutar($"cd -P -- ~{usuario} && pwd -P");
            string script = ConstructorComando.ScriptHomeCuenta(Id, isConUsuario ? usuario : null);
            string entorno = isOtroHome ? "HOME=/tmp " : $"HOME={Escapar(casa)} ";

            // Act
            (int codigo, string salida, _) = BashLocal.EjecutarConCodigo($"cd /tmp && {entorno}bash --norc --noprofile -c {Escapar(script)}");
            CapturaHome leida = LectorCapturaHome.Leer(Encoding.UTF8.GetBytes(salida), Id, 4096);

            // Assert
            _ = codigo.Should().Be(0);
            if (causa is null)
                _ = leida.Directorio.Should().Be(casa);
            else
            {
                _ = leida.Directorio.Should().BeNull();
                _ = leida.Causa.Should().Be(causa.Value);
            }
        }

        [SupportedOSPlatform("linux")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void Fragmento_UsuarioQueNoEstaEnPasswd_NingunoAunqueHayaUnDirectorioConEseNombre()
        {
            // Arrange: un directorio llamado '~ns_no_existe_zz' en el directorio actual no hace pasar por bueno '~usuario'.
            string script = ConstructorComando.ScriptHomeCuenta(Id, "ns_no_existe_zz");
            string trabajo = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_lch_{Guid.NewGuid():N}")).FullName;
            _ = Directory.CreateDirectory(Path.Combine(trabajo, "~ns_no_existe_zz"));
            try
            {
                // Act
                (int codigo, string salida, _) = BashLocal.EjecutarConCodigo($"cd {Escapar(trabajo)} && bash --norc --noprofile -c {Escapar(script)}");
                CapturaHome leida = LectorCapturaHome.Leer(Encoding.UTF8.GetBytes(salida), Id, 4096);

                // Assert
                _ = codigo.Should().Be(0);
                _ = leida.Directorio.Should().BeNull();
                _ = leida.Causa.Should().Be(CapturaHome.CausaSinPasswd);
            }
            finally
            {
                Directory.Delete(trabajo, recursive: true);
            }
        }

        private static string Escapar(string texto) => $"'{texto.Replace("'", "'\\''", StringComparison.Ordinal)}'";
    }
}

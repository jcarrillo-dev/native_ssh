using System.Text;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Protocolo.Comando
{
    // Las rutas de los procesos limpios que da la línea de rutas (ConstructorComando.EscribirRutas): solo valen las de sus
    // candidatos (con cualquier grafía), un bash en una ruta absoluta de caracteres seguros y un 'stty -g' de verdad; si no, el
    // shell no abre.
    public sealed class RutasShellTests
    {
        private static readonly Guid Id = Guid.Parse("0123456789abcdef0123456789abcdef");
        private const string G = "500:5:bf:8a3b:3:1c:7f:15:4:0:1:0:11:13:1a:0:12:f:17:16:0:0:0";

        private static byte[] Salida(string bash, string env, string base64, string stty, string g, string sudo = "/usr/bin/sudo", string usuario = "ana", string sudoSinPermiso = "") =>
            Encoding.UTF8.GetBytes($"ruido\n__NSE_{Id:N}_\n{bash}\n{env}\n{base64}\n{stty}\n{g}\n{sudo}\n{usuario}\n{sudoSinPermiso}\n__NSF_{Id:N}_\n");

        // La candidata de sudo que existe y no se puede ejecutar, con grafía, o "" (el error de sudo=true lo dice con su ruta);
        // nunca una ruta que no sea de sus candidatas.
        [Theory]
        [InlineData("/./usr//./bin/sudo", true, "/usr/bin/sudo")]
        [InlineData("", true, "")]
        [InlineData("/tmp/sudo", false, null)]
        public void SudoSinPermiso_SeLeeConLaReglaDeSudo(string medida, bool isValida, string? leida)
        {
            // Act
            bool isLeidas = RutasShell.TryLeer(Salida("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", G, sudo: "", sudoSinPermiso: medida), Id, RutasShell.CandidatasSudo, out RutasShell? rutas, out string motivo);

            // Assert
            _ = isLeidas.Should().Be(isValida, motivo);
            _ = rutas?.SudoSinPermiso.Should().Be(leida);
            _ = ConstructorComando.MensajeSinSudoPara(rutas ?? new RutasShell("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", G)).Should().Be(leida is { Length: > 0 } ruta ? ConstructorComando.MensajeSudoSinPermiso(ruta) : ConstructorComando.MensajeSinSudo);
        }

        [Fact]
        public void CandidatasConGrafia_SeNormalizan()
        {
            // Act
            bool isValidas = RutasShell.TryLeer(Salida("/usr/bin/bash", "//./usr/.//bin/env", "/usr/bin/base64", "/bin/./stty", G), Id, RutasShell.CandidatasSudo, out RutasShell? rutas, out _);

            // Assert
            _ = isValidas.Should().BeTrue();
            _ = rutas.Should().Be(new RutasShell("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/bin/stty", G, "/usr/bin/sudo", "ana"));
        }

        // Los caracteres del nombre de una cuenta que van a la ruta de guardarSalida, uno a uno: los que dice su error
        // (SalidaGuardada.DescribirError, «usuario») y ninguno más de todo el plano básico (con las letras y las cifras de otros
        // alfabetos).
        [Fact]
        public void Usuario_CaracterACaracter_SoloLosQueDiceElErrorDeGuardarSalida()
        {
            for (int codigo = ' '; codigo <= char.MaxValue; codigo++)
            {
                char c = (char)codigo;

                // Act
                _ = RutasShell.TryLeer(Salida("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", G, usuario: $"a{c}b"), Id, RutasShell.CandidatasSudo, out RutasShell? rutas, out _).Should().BeTrue();

                // Assert
                _ = rutas!.Usuario.Should().Be(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '@' or '-' ? $"a{c}b" : null, $"U+{(int)c:X4}");
            }
        }

        // sudo, por su ruta medida con grafía, o "" si no hay (sudo=true falla entonces sin ejecutar nada); nunca una ruta que no
        // sea de sus candidatas. El usuario, solo si va tal cual en la ruta de guardarSalida; si no, null (y abre igual).
        [Theory]
        [InlineData("/./usr//./bin/sudo", "ana", "/usr/bin/sudo", "ana")]
        [InlineData("", "ana", "", "ana")]
        [InlineData("/usr/bin/sudo", "", "/usr/bin/sudo", null)]
        [InlineData("/usr/bin/sudo", "a/b", "/usr/bin/sudo", null)]
        [InlineData("/usr/bin/sudo", "..", "/usr/bin/sudo", null)]
        [InlineData("/usr/bin/sudo", "ana'x", "/usr/bin/sudo", null)]
        [InlineData("/usr/bin/sudo", "ana.lopez@corp-1", "/usr/bin/sudo", "ana.lopez@corp-1")]
        public void SudoYUsuario_SeLeenConSuRegla(string sudo, string usuario, string sudoLeido, string? usuarioLeido)
        {
            // Act
            bool isValidas = RutasShell.TryLeer(Salida("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", G, sudo, usuario), Id, RutasShell.CandidatasSudo, out RutasShell? rutas, out _);

            // Assert
            _ = isValidas.Should().BeTrue();
            _ = rutas!.Sudo.Should().Be(sudoLeido);
            _ = rutas.Usuario.Should().Be(usuarioLeido);
        }

        // Un sudo que no es de sus candidatas (el del PATH del shell, que un perfil o un comando pueden cambiar) no se acepta: el shell no abre.
        [Fact]
        public void SudoFueraDeSusCandidatas_NoAbre()
        {
            // Act
            bool isValidas = RutasShell.TryLeer(Salida("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", G, "/tmp/sudo"), Id, RutasShell.CandidatasSudo, out RutasShell? rutas, out string motivo);

            // Assert
            _ = isValidas.Should().BeFalse();
            _ = rutas.Should().BeNull();
            _ = motivo.Should().Contain("sudo");
        }

        // Con otra lista de candidatas (las pruebas: un stub), la ruta medida se valida con esa misma lista: la de
        // producción ya no vale.
        [Theory]
        [InlineData("/tmp/stubs/x/sudo", true)]
        [InlineData("/tmp/stubs//./x/sudo", true)]
        [InlineData("/usr/bin/sudo", false)]
        public void SudoConOtraListaDeCandidatas_SeValidaConEsaLista(string sudo, bool isValida)
        {
            // Act
            bool isValidas = RutasShell.TryLeer(Salida("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", G, sudo), Id, ["/tmp/stubs/x/sudo"], out RutasShell? rutas, out string motivo);

            // Assert
            _ = isValidas.Should().Be(isValida, motivo);
            if (isValida)
                _ = rutas!.Sudo.Should().Be("/tmp/stubs/x/sudo");
        }

        [Theory]
        [InlineData("/usr/bin/bash", "/tmp/env", "/usr/bin/base64", "/usr/bin/stty", G)]
        [InlineData("/usr/bin/bash", "/usr/bin/env", "/opt/base64", "/usr/bin/stty", G)]
        [InlineData("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "", G)]
        [InlineData("/usr/bin/ba\"sh", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", G)]
        [InlineData("bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", G)]
        [InlineData("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", "")]
        [InlineData("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", "speed 38400 baud")]
        public void FueraDeLoAdmitido_NoAbre(string bash, string env, string base64, string stty, string g)
        {
            // Act
            bool isValidas = RutasShell.TryLeer(Salida(bash, env, base64, stty, g), Id, RutasShell.CandidatasSudo, out RutasShell? rutas, out string motivo);

            // Assert
            _ = isValidas.Should().BeFalse();
            _ = rutas.Should().BeNull();
            _ = motivo.Should().NotBeEmpty();
        }
    }
}

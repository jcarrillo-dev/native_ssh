using System.Linq;
using System.Reflection;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Logs
{
    // La validación de ssh_logs: lista blanca estricta del nombre por fuente, lista negra como segunda capa (con su propio
    // mensaje), 'desde' con formato cerrado y reconstruido, y el filtro como dato sin controles.
    public sealed class LogsValidacionTests
    {
        [Theory]
        [InlineData("x --vacuum-time=1s")]
        [InlineData("x;rm")]
        [InlineData("$(id)")]
        [InlineData("`id`")]
        [InlineData("x\ny")]
        [InlineData("x\0y")]
        [InlineData("x y")]
        [InlineData("x'y")]
        [InlineData("a/b")]
        [InlineData("x|y")]
        [InlineData("x&y")]
        [InlineData("x>y")]
        [InlineData("ñandú")]
        public void Nombre_ConCaracteresFueraDeLaListaBlanca_SeRechaza(string nombre)
        {
            foreach (HerramientasSsh.FuenteLogsEnum fuente in Enum.GetValues<HerramientasSsh.FuenteLogsEnum>())
            {
                // Act
                Action accion = () => HerramientasSsh.ValidarNombreLogs(fuente, nombre);

                // Assert
                _ = accion.Should().Throw<NativeSshException>().WithMessage("*lleva un carácter no admitido*No se ha enviado nada.");
            }
        }

        // Los caracteres que admite un nombre, uno a uno en todo el plano básico: los que dice el error con que se rechaza otro (letras
        // ASCII, dígitos y los que nombra entre comillas), ni uno menos ni uno más. Con la función que los mira: el nombre entero, con
        // unos cuantos, lo fijan las demás.
        [Fact]
        public void Nombre_CaracterACaracter_LosQueDiceSuError()
        {
            Func<HerramientasSsh.FuenteLogsEnum, char, bool> isAdmitido = typeof(HerramientasSsh).GetMethod("IsCaracterNombreLogs", BindingFlags.NonPublic | BindingFlags.Static)!
                .CreateDelegate<Func<HerramientasSsh.FuenteLogsEnum, char, bool>>();
            foreach (HerramientasSsh.FuenteLogsEnum fuente in Enum.GetValues<HerramientasSsh.FuenteLogsEnum>())
            {
                // Arrange
                Action rechazar = () => HerramientasSsh.ValidarNombreLogs(fuente, "x y");
                string dicho = rechazar.Should().Throw<NativeSshException>().Which.Message.Split("solo se admiten letras ASCII, dígitos, ")[1].Split(", sin espacios")[0];
                char[] signos = [.. dicho.Split('\'').Where(static (_, i) => i % 2 == 1).Select(static x => x[0])];

                // Act
                string[] distintos = [.. Enumerable.Range(0, char.MaxValue + 1).Select(static codigo => (char)codigo)
                    .Where(c => isAdmitido(fuente, c) != (char.IsAsciiLetterOrDigit(c) || signos.Contains(c))).Select(static c => $"U+{(int)c:X4}")];

                // Assert
                _ = signos.Should().HaveCount(fuente == HerramientasSsh.FuenteLogsEnum.Systemd ? 5 : 3, dicho);
                _ = distintos.Should().BeEmpty($"{fuente}: {dicho}");
            }
        }

        // El carácter que no se admite se nombra de forma legible: un espacio o un invisible no salen como ''.
        [Theory]
        [InlineData("x --vacuum-time=1s", "(un espacio)")]
        [InlineData("x\u200By", "(U+200B)")]
        [InlineData("x\ny", "(un control, p. ej. un salto de línea)")]
        [InlineData("x;y", "(';')")]
        public void Nombre_CaracterNoAdmitido_SeNombraLegible(string nombre, string descripcion)
        {
            // Act
            Action accion = () => HerramientasSsh.ValidarNombreLogs(HerramientasSsh.FuenteLogsEnum.Systemd, nombre);

            // Assert
            _ = accion.Should().Throw<NativeSshException>().WithMessage($"*lleva un carácter no admitido {descripcion}:*").And.Message.Should().NotContain("('')");
        }

        [Theory]
        [InlineData("-k")]
        [InlineData("-f")]
        [InlineData("--follow")]
        [InlineData(".oculto")]
        public void Nombre_QueEmpiezaPorGuionOPunto_SeRechaza(string nombre)
        {
            // Act
            Action accion = () => HerramientasSsh.ValidarNombreLogs(HerramientasSsh.FuenteLogsEnum.Systemd, nombre);

            // Assert
            _ = accion.Should().Throw<NativeSshException>().WithMessage("*empieza por*No se ha enviado nada.");
        }

        [Theory]
        [InlineData("a..b")]
        [InlineData("x..")]
        public void Nombre_ConDosPuntos_SeRechaza(string nombre)
        {
            // Act
            Action accion = () => HerramientasSsh.ValidarNombreLogs(HerramientasSsh.FuenteLogsEnum.Pm2, nombre);

            // Assert
            _ = accion.Should().Throw<NativeSshException>().WithMessage("*'..'*");
        }

        // Segunda capa: pasan la lista blanca, pero llevan una palabra de una orden que escribe (o '--').
        [Theory]
        [InlineData("x--vacuum-time", "'--'")]
        [InlineData("app-stop", "'stop'")]
        [InlineData("journal.vacuum", "'vacuum'")]
        [InlineData("RESTART_ME", "'restart'")]
        [InlineData("web.rm", "'rm'")]
        [InlineData("a@flush", "'flush'")]
        [InlineData("x:rotate", "'rotate'")]
        [InlineData("pm2-delete", "'delete'")]
        public void Nombre_ConUnaPalabraVetada_SeRechazaConSuMensaje(string nombre, string palabra)
        {
            // Act
            Action accion = () => HerramientasSsh.ValidarNombreLogs(HerramientasSsh.FuenteLogsEnum.Systemd, nombre);

            // Assert
            _ = accion.Should().Throw<NativeSshException>().WithMessage($"*{palabra}*pídele al usuario que lo lea él*").And.Message.Should().NotContain("carácter no admitido");
        }

        // Decisión del usuario (opción mixta): las largas como subcadena, las cortas como palabra separada por cualquier
        // carácter que no sea letra ni dígito.
        [Theory]
        [InlineData("logrotate.service", "'rotate'")]
        [InlineData("systemd-journal-flush.service", "'flush'")]
        [InlineData("podman-restart.service", "'restart'")]
        [InlineData("factory-reset.target", "'reset'")]
        [InlineData("a.stop", "'stop'")]
        [InlineData("sudo_logsrvd.service", "'sudo'")]
        [InlineData("KILLER", "'kill'")]
        public void Nombre_ListaNegraMixta_SeRechaza(string nombre, string vetada)
        {
            // Act
            Action accion = () => HerramientasSsh.ValidarNombreLogs(HerramientasSsh.FuenteLogsEnum.Systemd, nombre);

            // Assert
            _ = accion.Should().Throw<NativeSshException>().WithMessage($"*{vetada}*pídele al usuario que lo lea él*");
        }

        [Theory]
        [InlineData("desktop.service")]
        [InlineData("firmware")]
        [InlineData("term")]
        [InlineData("execd-stopper")]
        public void Nombre_ListaNegraMixta_NoRechazaPalabrasQueSoloContienenLasCortas(string nombre) =>
            HerramientasSsh.ValidarNombreLogs(HerramientasSsh.FuenteLogsEnum.Systemd, nombre).Should().Be(nombre);

        [Fact]
        public void Nombre_PuntoYComaConRm_LoRechazaLaListaBlanca()
        {
            // Act
            Action accion = () => HerramientasSsh.ValidarNombreLogs(HerramientasSsh.FuenteLogsEnum.Systemd, "x;rm");

            // Assert
            _ = accion.Should().Throw<NativeSshException>().WithMessage("*carácter no admitido*");
        }

        [Theory]
        [InlineData("systemd", "nginx.service")]
        [InlineData("systemd", "getty@tty1.service")]
        [InlineData("systemd", "user-1000.slice")]
        [InlineData("systemd", "desktop-firmware.service")]
        [InlineData("pm2", "api_v2")]
        [InlineData("docker", "web-1")]
        [InlineData("podman", "4f2a9c1b")]
        public void Nombre_Valido_SeDevuelveTalCual(string fuente, string nombre) =>
            HerramientasSsh.ValidarNombreLogs(HerramientasSsh.ValidarFuenteLogs(fuente), nombre).Should().Be(nombre);

        [Fact]
        public void Nombre_ArrobaODosPuntosFueraDeSystemd_SeRechaza()
        {
            // Act
            Action docker = () => HerramientasSsh.ValidarNombreLogs(HerramientasSsh.FuenteLogsEnum.Docker, "a@b");
            Action pm2 = () => HerramientasSsh.ValidarNombreLogs(HerramientasSsh.FuenteLogsEnum.Pm2, "a:b");
            Action contenedorConGuionBajo = () => HerramientasSsh.ValidarNombreLogs(HerramientasSsh.FuenteLogsEnum.Docker, "_x");

            // Assert
            _ = docker.Should().Throw<NativeSshException>().WithMessage("*carácter no admitido*");
            _ = pm2.Should().Throw<NativeSshException>().WithMessage("*carácter no admitido*");
            _ = contenedorConGuionBajo.Should().Throw<NativeSshException>().WithMessage("*letra o un dígito*");
        }

        [Fact]
        public void Nombre_VacioOLargo_SeRechaza()
        {
            // Act
            Action vacio = () => HerramientasSsh.ValidarNombreLogs(HerramientasSsh.FuenteLogsEnum.Systemd, string.Empty);
            Action largo = () => HerramientasSsh.ValidarNombreLogs(HerramientasSsh.FuenteLogsEnum.Systemd, new string('a', HerramientasSsh.MaxCaracteresNombreLogs + 1));

            // Assert
            _ = vacio.Should().Throw<NativeSshException>().WithMessage("*vacío*");
            _ = largo.Should().Throw<NativeSshException>().WithMessage("*el máximo es 128*");
        }

        [Theory]
        [InlineData("journald")]
        [InlineData("Systemd")]
        [InlineData("")]
        [InlineData("docker;id")]
        public void Fuente_Desconocida_SeRechaza(string fuente)
        {
            // Act
            Action accion = () => HerramientasSsh.ValidarFuenteLogs(fuente);

            // Assert
            _ = accion.Should().Throw<NativeSshException>().WithMessage("*usa 'systemd', 'pm2', 'docker' o 'podman'*");
        }

        [Theory]
        [InlineData("30min", "-30min", "30m")]
        [InlineData("2h", "-2h", "2h")]
        [InlineData("1d", "-1d", "24h")]
        [InlineData("9999d", "-9999d", "239976h")]
        [InlineData("2026-10-29", "2026-10-29 00:00:00", "2026-10-29T00:00:00")]
        [InlineData("2026-10-29 14:05", "2026-10-29 14:05:00", "2026-10-29T14:05:00")]
        [InlineData("2026-10-29T14:05:09", "2026-10-29 14:05:09", "2026-10-29T14:05:09")]
        public void Desde_Valido_SeReconstruyeParaCadaPrograma(string desde, string journalctl, string docker)
        {
            // Act
            HerramientasSsh.DesdeLogs? resultado = HerramientasSsh.ValidarDesdeLogs(desde);

            // Assert
            _ = resultado.Should().NotBeNull();
            _ = resultado!.Value.Journalctl.Should().Be(journalctl);
            _ = resultado.Value.Docker.Should().Be(docker);
        }

        [Theory]
        [InlineData("now")]
        [InlineData("-1h")]
        [InlineData("1 h")]
        [InlineData("0h")]
        [InlineData("10000h")]
        [InlineData("1m")]
        [InlineData("2026-10-29;rm -rf /")]
        [InlineData("2026-10-29 14:00 --vacuum-time=1s")]
        [InlineData("2026-13-01")]
        [InlineData(" 2026-10-29")]
        [InlineData("2026-10-29\n")]
        [InlineData("yesterday")]
        [InlineData("")]
        public void Desde_FueraDelFormato_SeRechaza(string desde)
        {
            // Act
            Action accion = () => HerramientasSsh.ValidarDesdeLogs(desde);

            // Assert
            _ = accion.Should().Throw<NativeSshException>().WithMessage("*'desde'*No se ha enviado nada.");
        }

        [Theory]
        [InlineData("a\nb")]
        [InlineData("a\tb")]
        [InlineData("a\rb")]
        [InlineData("a\0b")]
        [InlineData("")]
        public void Filtro_ConControlesOVacio_SeRechaza(string filtro)
        {
            // Act
            Action accion = () => HerramientasSsh.ValidarFiltroLogs(filtro);

            // Assert
            _ = accion.Should().Throw<NativeSshException>().WithMessage("*'filtro'*No se ha enviado nada.");
        }

        [Theory]
        [InlineData("$(touch /tmp/x)")]
        [InlineData("-e x --vacuum-time=1s")]
        [InlineData("a'; rm -rf / #")]
        public void Filtro_EsUnDato_SeAceptaTalCual(string filtro) => HerramientasSsh.ValidarFiltroLogs(filtro).Should().Be(filtro);

        [Fact]
        public void NombreArchivoPm2_CambiaElGuionBajoComoPm2() => HerramientasSsh.NombreArchivoPm2("api_v2.x-y").Should().Be("api-v2.x-y");
    }
}

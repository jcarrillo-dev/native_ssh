using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Logs
{
    // 'hasta', con el mismo formato y validación que 'desde': journalctl --until y docker/podman logs --until; pm2 no
    // lo admite; si es anterior a 'desde' (los dos relativos o los dos fechas), error sin enviar nada.
    public sealed partial class LogsScriptsTests
    {
        [Theory]
        [InlineData("30min", "-30min", "30m", "hasta hace 30 min")]
        [InlineData("2h", "-2h", "2h", "hasta hace 2 h")]
        [InlineData("1d", "-1d", "24h", "hasta hace 1 días")]
        [InlineData("2026-10-29 14:05", "2026-10-29 14:05:00", "2026-10-29T14:05:00", "hasta el 2026-10-29 14:05:00 (hora local del servidor)")]
        public void Hasta_Valido_SeReconstruyeParaCadaPrograma(string hasta, string journalctl, string docker, string texto)
        {
            // Act
            HerramientasSsh.DesdeLogs? resultado = HerramientasSsh.ValidarHastaLogs(hasta);

            // Assert
            _ = resultado.Should().NotBeNull();
            _ = resultado!.Value.Journalctl.Should().Be(journalctl);
            _ = resultado.Value.Docker.Should().Be(docker);
            _ = resultado.Value.Texto.Should().Be(texto);
        }

        [Theory]
        [InlineData("now")]
        [InlineData("-1h")]
        [InlineData("0h")]
        [InlineData("2026-10-29 14:00 --vacuum-time=1s")]
        [InlineData("")]
        public void Hasta_FueraDelFormato_SeRechaza(string hasta)
        {
            // Act
            Action accion = () => HerramientasSsh.ValidarHastaLogs(hasta);

            // Assert
            _ = accion.Should().Throw<NativeSshException>().WithMessage("*'hasta'*No se ha enviado nada.");
        }

        [Theory]
        [InlineData("1h", "2h")]
        [InlineData("2026-10-29 14:00", "2026-10-29 13:59")]
        public void Hasta_AnteriorADesde_SeRechaza(string desde, string hasta)
        {
            // Act
            Action accion = () => HerramientasSsh.ExigirHastaNoAnterior(HerramientasSsh.ValidarDesdeLogs(desde), HerramientasSsh.ValidarHastaLogs(hasta));

            // Assert
            _ = accion.Should().Throw<NativeSshException>().WithMessage($"*'hasta' ('{hasta}') es anterior a 'desde' ('{desde}')*No se ha enviado nada.");
        }

        [Theory]
        [InlineData("2h", "1h")]
        [InlineData("1h", "1h")]
        [InlineData("2026-10-29 14:00", "2026-10-29 15:00")]
        [InlineData("2h", "2026-10-29 15:00")]
        public void Hasta_NoAnteriorADesde_OMezclado_SeAdmite(string desde, string hasta)
        {
            // Act
            Action accion = () => HerramientasSsh.ExigirHastaNoAnterior(HerramientasSsh.ValidarDesdeLogs(desde), HerramientasSsh.ValidarHastaLogs(hasta));

            // Assert
            _ = accion.Should().NotThrow();
        }

        [Fact]
        public void CuerpoSystemd_ConHasta_LlevaUntil()
        {
            // Arrange
            string script = HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Systemd, "nginx.service", null, HerramientasSsh.ValidarDesdeLogs("2026-10-29 14:00"), null, null, hasta: HerramientasSsh.ValidarHastaLogs("2026-10-29 15:00"));

            // Act
            (int codigo, _, _) = Ejecutar(script);

            // Assert
            _ = codigo.Should().Be(0);
            _ = Llamadas().Should().Equal("PROG:journalctl", "ARG:--no-pager", "ARG:--all", "ARG:-o", "ARG:short-iso", "ARG:--unit=nginx.service", "ARG:--since=2026-10-29 14:00:00", "ARG:--until=2026-10-29 15:00:00");
        }

        // Con 'hasta' y 'lineas', las últimas N van por tail y no por -n: el journalctl de CentOS Stream 10 no respeta --until
        // con -n (la prueba de contenedor Logs_Systemd_DesdeYHasta_LaVentanaExacta lo midió).
        [Fact]
        public void CuerpoSystemd_ConHastaYLineas_LasUltimasPorTail()
        {
            // Arrange
            string script = HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Systemd, "nginx.service", 50, null, null, null, hasta: HerramientasSsh.ValidarHastaLogs("1h"));

            // Act
            (int codigo, string salida, _) = Ejecutar(script);

            // Assert
            _ = codigo.Should().Be(0);
            _ = script.Should().Contain(" --until='-1h' | tail -n 50\n");
            _ = salida.Should().Contain("linea dos");
            _ = Llamadas().Should().Equal("PROG:journalctl", "ARG:--no-pager", "ARG:--all", "ARG:-o", "ARG:short-iso", "ARG:--unit=nginx.service", "ARG:--until=-1h");
        }

        [Theory]
        [InlineData("docker")]
        [InlineData("podman")]
        public void CuerpoContenedor_ConHasta_LlevaUntil(string programa)
        {
            // Arrange
            string script = HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.ValidarFuenteLogs(programa), "web-1", null, null, "ERROR", null, hasta: HerramientasSsh.ValidarHastaLogs("30min"));

            // Act
            (int codigo, _, _) = Ejecutar(script);

            // Assert
            _ = codigo.Should().Be(0);
            _ = Llamadas().Should().StartWith([$"PROG:{programa}", "ARG:logs", "ARG:--timestamps", "ARG:--until=30m", "ARG:--", "ARG:web-1"]);
        }
    }
}

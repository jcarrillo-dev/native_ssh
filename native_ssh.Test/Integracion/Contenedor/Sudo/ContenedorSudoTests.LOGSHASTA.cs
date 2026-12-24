using System.Globalization;
using FluentAssertions;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // 'desde' y 'hasta' leen la ventana exacta con el journalctl real de cada distribución (--since y --until). Un
    // journal preparado como en Logs_Systemd_JournalPreparadoOErrorVeraz, con el usuario de prueba en systemd-journal. Las
    // imágenes no traen docker ni podman: su --until se comprueba en LogsScriptsTests (la orden) y no aquí.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine, Skip = "La imagen alpine no trae journalctl (pruebas/contenedor/Containerfile.alpine, que no se cambia: cambiaría el hash de la imagen): en ella esta prueba no tiene nada que comprobar.")]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Logs_Systemd_DesdeYHasta_LaVentanaExacta(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            if (entorno.Servidor.ComoUsuario("command -v journalctl >/dev/null 2>&1 && echo si || echo no").Trim() != "si")
                throw new InvalidOperationException($"Requisito que falta: el contenedor {distro} no trae journalctl, y esta prueba no puede comprobar nada sin él (el error veraz sin journalctl lo cubre Logs_Systemd_JournalPreparadoOErrorVeraz).");

            string unidad = $"ns-hasta-{Guid.NewGuid():N}"[..20] + ".service";
            try
            {
                _ = entorno.Root(PararJournald + "\nrm -rf /run/log/journal\n" + ArrancarJournald + """

                    for n in 1 2 3; do printf 'OBJECT_SYSTEMD_UNIT=%s\nMESSAGE=linea %s de la ventana\n' "$1" "$n" | logger --journald; done
                    i=0; until [ "$(journalctl --no-pager -q -u "$1" | wc -l)" -ge 3 ] || [ $i -gt 100 ]; do sleep 0.1; i=$((i+1)); done
                    systemd-tmpfiles --create --prefix=/run/log/journal >/dev/null 2>&1
                    chgrp -R systemd-journal /run/log/journal && chmod -R g+rX /run/log/journal
                    """, unidad);
                _ = entorno.Root("usermod -a -G systemd-journal \"$1\" 2>/dev/null || gpasswd -a \"$1\" systemd-journal >/dev/null", entorno.Servidor.Usuario);
                DateTime ahora = DateTime.ParseExact(entorno.Root("date '+%Y-%m-%d %H:%M:%S'").Trim(), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                string antes = ahora.AddMinutes(-1).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                string despues = ahora.AddMinutes(1).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                await using GestorSesiones gestor = entorno.Servidor.Gestor();

                // Act
                string dentro = await entorno.Servidor.Herramientas(gestor).LeerLogsAsync(entorno.Destino, "systemd", unidad, desde: antes, hasta: despues);
                string fuera = await entorno.Servidor.Herramientas(gestor).LeerLogsAsync(entorno.Destino, "systemd", unidad, hasta: antes);

                // Assert
                salida.WriteLine(entorno.Root("journalctl --version | head -n 1; printf 'con -n: '; journalctl --no-pager -q -u \"$1\" --until=\"$2\" -n 100 | wc -l; printf 'sin -n: '; journalctl --no-pager -q -u \"$1\" --until=\"$2\" | wc -l", unidad, antes));
                salida.WriteLine($"{dentro}\n\n{fuera}");
                _ = dentro.Should().Contain($"--until='{despues}'").And.Contain("linea 1 de la ventana").And.Contain("linea 3 de la ventana");
                _ = fuera.Should().Contain($"--until='{antes}' | tail -n 100").And.NotContain("de la ventana");
            }
            finally
            {
                _ = entorno.Root("gpasswd -d \"$1\" systemd-journal >/dev/null 2>&1 || true", entorno.Servidor.Usuario);
                _ = entorno.Root(PararJournald + "\nrm -rf /run/log/journal");
            }
        }
    }
}

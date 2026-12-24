using FluentAssertions;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Con el journalctl real de cada distribución: un usuario sin grupo de journal que puede abrir
    // algún archivo del journal (aquí, uno legible por todos que no tiene entradas de la unidad) pero no el que las tiene.
    // journalctl sale con 0, da «-- No entries --» y avisa en stderr; ssh_logs debe decir que no se pudo leer. Como en
    // Logs_Systemd_JournalPreparadoOErrorVeraz: journald arrancado a mano como root, sin systemd de PID 1. Sin ACL en el
    // journal, para que wheel (el usuario de prueba de CentOS y UBI) tampoco lo lea. Alpine no trae journalctl.
    public sealed partial class ContenedorSudoTests
    {
        private const string ArrancarJournald = """
            mkdir -p /run/systemd/journal
            j=/usr/lib/systemd/systemd-journald; [ -x "$j" ] || j=/lib/systemd/systemd-journald
            (setsid "$j" </dev/null >/dev/null 2>&1 &)
            i=0; until [ -S /run/systemd/journal/socket ] && [ -n "$(find /run/log/journal -name system.journal 2>/dev/null)" ] || [ $i -gt 100 ]; do sleep 0.1; i=$((i+1)); done
            """;

        private const string PararJournald = """
            vivo() { for p in /proc/[0-9]*; do [ "$(cat "$p/comm" 2>/dev/null)" = systemd-journal ] && return 0; done; return 1; }
            for p in /proc/[0-9]*; do [ "$(cat "$p/comm" 2>/dev/null)" = systemd-journal ] && kill "${p#/proc/}"; done
            i=0; while vivo && [ $i -le 100 ]; do sleep 0.1; i=$((i+1)); done
            rm -rf /run/systemd/journal
            """;

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine, Skip = "La imagen alpine no trae journalctl (pruebas/contenedor/Containerfile.alpine, que no se cambia: cambiaría el hash de la imagen): en ella esta prueba no tiene nada que comprobar.")]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Logs_Systemd_UsuarioSinGrupoDeJournal_DiceQueNoSePudoLeer(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            if (entorno.Servidor.ComoUsuario("command -v journalctl >/dev/null 2>&1 && echo si || echo no").Trim() != "si")
                throw new InvalidOperationException($"Requisito que falta: el contenedor {distro} no trae journalctl, y esta prueba no puede comprobar nada sin él (el error veraz sin journalctl lo cubre Logs_Systemd_JournalPreparadoOErrorVeraz).");

            string unidad = $"ns-sinp-{Guid.NewGuid():N}"[..20] + ".service";
            try
            {
                // Un primer journal sin la unidad (journald parado: se cierra limpio), legible por todos; journald vuelve a
                // arrancar con un system.journal nuevo, donde van las entradas de la unidad, solo para root y systemd-journal.
                _ = entorno.Root(PararJournald + "\nrm -rf /run/log/journal\n" + ArrancarJournald + """

                    printf 'MESSAGE=entrada ajena a la unidad\n' | logger --journald
                    i=0; until journalctl --no-pager -q 2>/dev/null | grep -q 'entrada ajena'; do [ $i -gt 100 ] && break; sleep 0.1; i=$((i+1)); done
                    """ + "\n" + PararJournald + """

                    f=$(find /run/log/journal -name system.journal | head -n 1)
                    mv "$f" "$(dirname "$f")/legible.journal"
                    """ + "\n" + ArrancarJournald + """

                    for n in 1 2 3; do printf 'OBJECT_SYSTEMD_UNIT=%s\nMESSAGE=linea %s del journal preparado\n' "$1" "$n" | logger --journald; done
                    i=0; until [ "$(journalctl --no-pager -q -u "$1" | wc -l)" -ge 3 ] || [ $i -gt 100 ]; do sleep 0.1; i=$((i+1)); done
                    command -v setfacl >/dev/null 2>&1 && setfacl -R -b /run/log/journal
                    chgrp -R systemd-journal /run/log/journal && chmod -R g+rX,o-rwx /run/log/journal
                    find /run/log/journal -type d -exec chmod o+rx {} +
                    find /run/log/journal -name legible.journal -exec chmod 644 {} +
                    """, unidad);
                string grupos = entorno.Servidor.ComoUsuario("id -Gn").Trim();
                string comoUsuario = entorno.Servidor.ComoUsuario("journalctl --no-pager -u \"$1\" 2>&1; echo \"codigo=$?\"", unidad);
                salida.WriteLine($"grupos: {grupos}\njournalctl como el usuario:\n{comoUsuario}");

                // Act
                string texto = await IntentoAsync(() => entorno.Herramientas().LeerLogsAsync(entorno.Destino, "systemd", unidad));

                // Assert
                salida.WriteLine(texto);
                _ = comoUsuario.Should().Contain("-- No entries --").And.Contain("codigo=0").And.NotContain("journal preparado");
                _ = texto.Should().Contain($"--- NO SE PUDO LEER el journal de '{unidad}': ").And.Contain("NO significa que no las haya ni que no haya errores")
                    .And.NotContain("-- No entries --").And.NotContain("journal preparado");
            }
            finally
            {
                _ = entorno.Root(PararJournald + "\nrm -rf /run/log/journal");
            }
        }
    }
}

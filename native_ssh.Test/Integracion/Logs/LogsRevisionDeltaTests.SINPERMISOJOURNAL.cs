using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Logs
{
    // Con un usuario que no puede leer el journal de la unidad, journalctl sale con 0 y da
    // «-- No entries --», que un modelo leyó como «sin errores». La causa se detecta por el aviso de journalctl en stderr o
    // por los grupos del usuario (id -Gn), y la respuesta dice que no se pudo leer. Un journalctl del PATH de la prueba hace de
    // journalctl de un usuario sin grupo (el de esta máquina sí puede leer el journal: wheel) y, en una, un id del PATH da
    // un usuario sin grupos. La unidad existe aquí, para que systemctl show responda: el sshd, con la vista del anfitrión
    // (systemctl show usa el bus del sistema, que el confinamiento tapa).
    public sealed partial class LogsRevisionDeltaTests
    {
        private const string UnidadLocal = "systemd-journald.service";

        private const string AvisoJournalctl = "Hint: You are currently not seeing messages from other users and the system.\\n      Users in groups adm, systemd-journal can see all messages.\\n      Pass -q to turn off this notice.\\n";

        // bin con un journalctl que da 'salidaJournal' en stdout ('aviso' en stderr) y sale con 0 y, si 'isSinGrupos', un id
        // cuyo -Gn da un grupo que no es de journal.
        private string PrepararJournalSinPermiso(string salidaJournal, string aviso, bool isSinGrupos)
        {
            string bin = Dir("bin");
            Ejecutable(Path.Combine(bin, "journalctl"), $"#!/bin/sh\nprintf '{aviso}' >&2\nprintf '{salidaJournal}'\nexit 0\n");
            if (isSinGrupos)
                Ejecutable(Path.Combine(bin, "id"), "#!/bin/sh\n[ \"$1\" = -Gn ] && { echo nadie; exit 0; }\nexec /usr/bin/id \"$@\"\n");
            return bin;
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task F6_SinPermisoDeJournalYSinEntradas_DiceQueNoSePudoLeer(bool isConAviso, bool isSinGrupos)
        {
            // Arrange
            string bin = PrepararJournalSinPermiso("-- No entries --\\n", isConAviso ? AvisoJournalctl : string.Empty, isSinGrupos);
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PATH={bin}:/usr/bin:/bin", isVistaDelAnfitrion: true);

            // Act
            string texto = await Intento(() => herramientas.LeerLogsAsync(Destino, "systemd", UnidadLocal, lineas: 10));
            string filtrado = await Intento(() => herramientas.LeerLogsAsync(Destino, "systemd", UnidadLocal, filtro: "ERROR"));

            // Assert
            salida.WriteLine($"{texto}\n\n{filtrado}");
            string causa = isSinGrupos ? "tu usuario no es root ni está en los grupos systemd-journal, adm o wheel" : "journalctl avisó de que no ves los mensajes de otros usuarios ni del sistema";
            foreach (string respuesta in (string[])[texto, filtrado])
                _ = respuesta.Should().Contain($"--- NO SE PUDO LEER el journal de '{UnidadLocal}': {causa}. Que no salga ninguna entrada NO significa que no las haya ni que no haya errores. ---")
                    .And.NotContain("-- No entries --").And.NotContain("recibidas)");
        }

        // Con guardarLocal, lo mismo: la respuesta no da el archivo vacío como si fuera el log.
        [Fact]
        public async Task F6_SinPermisoDeJournal_GuardarLocal_DiceQueNoSePudoLeer()
        {
            // Arrange
            string bin = PrepararJournalSinPermiso("-- No entries --\\n", AvisoJournalctl, isSinGrupos: false);
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PATH={bin}:/usr/bin:/bin", isVistaDelAnfitrion: true);

            // Act
            string texto = await Intento(() => herramientas.LeerLogsAsync(Destino, "systemd", UnidadLocal, guardarLocal: true));

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().Contain($"--- NO SE PUDO LEER el journal de '{UnidadLocal}': journalctl avisó de que no ves los mensajes de otros usuarios ni del sistema.");
        }

        // Si llegan entradas (las propias del usuario, p. ej. de una unidad que corre con su usuario), se dan, con el aviso de
        // siempre: no es «no se pudo leer».
        [Fact]
        public async Task F6_SinPermisoDeJournalConEntradas_LasDaConElAviso()
        {
            // Arrange
            string bin = PrepararJournalSinPermiso("2026-11-05T01:00:00+0100 srv app[1]: ERROR propio\\n", AvisoJournalctl, isSinGrupos: true);
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PATH={bin}:/usr/bin:/bin", isVistaDelAnfitrion: true);

            // Act
            string texto = await Intento(() => herramientas.LeerLogsAsync(Destino, "systemd", UnidadLocal, lineas: 10));

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().Contain("ERROR propio").And.Contain("(1 recibidas) ---").And.Contain("Tu usuario no es root ni está en los grupos systemd-journal, adm o wheel")
                .And.NotContain("NO SE PUDO LEER");
        }
    }
}

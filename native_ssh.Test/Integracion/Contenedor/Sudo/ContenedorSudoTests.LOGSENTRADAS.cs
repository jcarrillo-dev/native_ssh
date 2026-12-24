using System.Linq;
using FluentAssertions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Con el journalctl real de cada distribución: journalctl -n cuenta ENTRADAS, y una entrada con saltos de
    // línea sale en varias (las de continuación, con espacios delante). Con guardarLocal y lineas=2, (A) tres entradas de dos
    // líneas: había más, se guardan las dos últimas entradas enteras y se dice TRUNCADO; (B) exactamente dos entradas, la
    // primera de dos líneas: no había más, se guardan las dos sin tocar. Antes se contaban líneas: en A no se decía TRUNCADO y
    // se guardaban tres entradas; en B se quitaba media entrada y se decía TRUNCADO. Las entradas multilínea van al socket
    // nativo de journald con un campo binario (logger --journald no las admite), con el python3 de CentOS y UBI o el perl de
    // Debian. Journal preparado como en Logs_Systemd_DesdeYHasta_LaVentanaExacta. Alpine no trae journalctl.
    public sealed partial class ContenedorSudoTests
    {
        // $1: la unidad; $2: cuántas entradas (todas de dos líneas salvo la última, de una).
        private const string EnviarEntradasMultilinea = """
            if command -v python3 >/dev/null 2>&1; then
              python3 -c '
            import socket, struct, sys
            s = socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM)
            n = int(sys.argv[2])
            for i in range(1, n + 1):
                m = ("entrada %d l1\nentrada %d l2" % (i, i) if i < n else "entrada %d" % i).encode()
                s.sendto(b"OBJECT_SYSTEMD_UNIT=" + sys.argv[1].encode() + b"\nMESSAGE\n" + struct.pack("<Q", len(m)) + m + b"\n", "/run/systemd/journal/socket")
            ' "$1" "$2"
            else
              perl -MSocket -e '
            socket(my $s, AF_UNIX, SOCK_DGRAM, 0) or die "socket: $!";
            my $a = pack_sockaddr_un("/run/systemd/journal/socket");
            my $n = $ARGV[1];
            for my $i (1 .. $n) {
                my $m = $i < $n ? "entrada $i l1\nentrada $i l2" : "entrada $i";
                send($s, "OBJECT_SYSTEMD_UNIT=$ARGV[0]\nMESSAGE\n" . pack("Q<", length $m) . $m . "\n", 0, $a) or die "send: $!";
            }' "$1" "$2"
            fi
            i=0; until [ "$(journalctl --no-pager -q -o short-iso -u "$1" | grep -c '^[0-9]')" -ge "$2" ] || [ $i -gt 100 ]; do sleep 0.1; i=$((i+1)); done
            systemd-tmpfiles --create --prefix=/run/log/journal >/dev/null 2>&1
            chgrp -R systemd-journal /run/log/journal && chmod -R g+rX /run/log/journal
            """;

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, 3)]
        [InlineData(ContenedorSudo.Debian, 2)]
        [InlineData(ContenedorSudo.Alpine, 3, Skip = "La imagen alpine no trae journalctl (pruebas/contenedor/Containerfile.alpine, que no se cambia: cambiaría el hash de la imagen): en ella esta prueba no tiene nada que comprobar.")]
        [InlineData(ContenedorSudo.CentOs, 3)]
        [InlineData(ContenedorSudo.CentOs, 2)]
        [InlineData(ContenedorSudo.Ubi, 3)]
        [InlineData(ContenedorSudo.Ubi, 2)]
        public async Task Logs_Systemd_GuardarLocalConLineas_CuentaEntradasMultilinea(string distro, int entradas)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            if (entorno.Servidor.ComoUsuario("command -v journalctl >/dev/null 2>&1 && echo si || echo no").Trim() != "si")
                throw new InvalidOperationException($"Requisito que falta: el contenedor {distro} no trae journalctl, y esta prueba no puede comprobar nada sin él (el error veraz sin journalctl lo cubre Logs_Systemd_JournalPreparadoOErrorVeraz).");

            string unidad = $"ns-entr-{Guid.NewGuid():N}"[..20] + ".service";
            // Lo guardado en local va a la bandeja de la prueba, no a la de serie en el temporal de las pruebas.
            string bandeja = NuevaBandeja();
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { RutaBandeja = bandeja };
            try
            {
                _ = entorno.Root(PararJournald + "\nrm -rf /run/log/journal\n" + ArrancarJournald + "\n" + EnviarEntradasMultilinea, unidad, entradas.ToString(System.Globalization.CultureInfo.InvariantCulture));
                _ = entorno.Root("usermod -a -G systemd-journal \"$1\" 2>/dev/null || gpasswd -a \"$1\" systemd-journal >/dev/null", entorno.Servidor.Usuario);
                await using GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
                HerramientasSsh herramientas = new(gestor, opciones);

                // Act
                string respuesta = await herramientas.LeerLogsAsync(entorno.Destino, "systemd", unidad, lineas: 2, guardarLocal: true);
                // En línea, lo recibido también se cuenta por entradas (las 2 últimas ocupan 3 líneas).
                string enLinea = await herramientas.LeerLogsAsync(entorno.Destino, "systemd", unidad, lineas: 2);

                // Assert
                salida.WriteLine(entorno.Root("journalctl --version | head -n 1; journalctl --no-pager -o short-iso -u \"$1\"", unidad));
                salida.WriteLine(respuesta);
                salida.WriteLine(enLinea);
                _ = enLinea.Should().Contain("--- las últimas 2 entradas (2 recibidas) ---");
                string ruta = respuesta.Split('\n').Single(l => l.StartsWith("archivo local: ", StringComparison.Ordinal))["archivo local: ".Length..];
                string[] guardadas = (await File.ReadAllTextAsync(ruta)).TrimEnd('\n').Split('\n');
                _ = respuesta.Should().Contain("--- las últimas 2 entradas:");
                if (entradas == 3)
                {
                    _ = guardadas.Should().HaveCount(3);
                    _ = guardadas[0].Should().EndWith("entrada 2 l1");
                    _ = guardadas[1].Should().StartWith(" ").And.EndWith("entrada 2 l2");
                    _ = guardadas[2].Should().EndWith("entrada 3");
                    _ = respuesta.Should().Contain("2 entradas del journal (3 líneas)").And.Contain("TRUNCADO: había más entradas que las 2 pedidas y se guardaron las últimas 2");
                }
                else
                {
                    _ = guardadas.Should().HaveCount(3);
                    _ = guardadas[0].Should().EndWith("entrada 1 l1");
                    _ = guardadas[1].Should().StartWith(" ").And.EndWith("entrada 1 l2");
                    _ = guardadas[2].Should().EndWith("entrada 2");
                    _ = respuesta.Should().Contain("2 entradas del journal (3 líneas)").And.NotContain("TRUNCADO");
                }
            }
            finally
            {
                _ = entorno.Root("gpasswd -d \"$1\" systemd-journal >/dev/null 2>&1 || true", entorno.Servidor.Usuario);
                _ = entorno.Root(PararJournald + "\nrm -rf /run/log/journal");
                Directory.Delete(bandeja, recursive: true);
            }
        }
    }
}

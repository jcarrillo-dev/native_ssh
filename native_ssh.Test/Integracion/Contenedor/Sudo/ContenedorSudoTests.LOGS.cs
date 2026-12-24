using System.Linq;
using FluentAssertions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // ssh_logs en las cuatro distribuciones, una prueba por fuente: pm2 con archivos en ~/.pm2/logs; systemd con un journal
    // preparado (systemd-journald arrancado a mano como root, sin systemd de PID 1; entradas de root con OBJECT_SYSTEMD_UNIT,
    // que journalctl -u casa; y los permisos del journal que pone la configuración de systemd-tmpfiles de la distribución:
    // grupo systemd-journal) donde la imagen trae journalctl, y el error veraz donde no (Alpine); docker
    // sin instalar o sin acceso al socket (las imágenes no lo traen). Y el destino de solo lectura: ssh_logs se permite y no
    // escribe nada en el servidor (lo que cambia en el sistema de archivos es lo mismo que con una ssh_read_file).
    public sealed partial class ContenedorSudoTests
    {
        // bandeja: la de la prueba (NuevaBandeja), no la de serie en el temporal de las pruebas, que quedaría tras ellas.
        private static HerramientasSsh HerramientasSoloLectura(Entorno entorno, string bandeja, out GestorSesiones gestor)
        {
            _ = DestinosSoloLectura.TryParsear("127.0.0.1", out DestinosSoloLectura soloLectura, out _).Should().BeTrue();
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { SoloLectura = soloLectura, RutaBandeja = bandeja };
            gestor = entorno.Servidor.Gestor(opciones);
            return new HerramientasSsh(gestor, opciones);
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Logs_Pm2_LeeLosArchivosDeLaApp(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string app = $"app_{Guid.NewGuid():N}"[..16];
            string archivo = app.Replace('_', '-');
            _ = entorno.Servidor.ComoUsuario("mkdir -p ~/.pm2/logs && printf 'uno\\ndos ERROR\\ntres\\n' > ~/.pm2/logs/\"$1\"-out.log && printf 'fallo\\n' > ~/.pm2/logs/\"$1\"-error.log && printf 'instancia\\n' > ~/.pm2/logs/\"$1\"-out-1.log", archivo);
            HerramientasSsh herramientas = entorno.Herramientas();
            try
            {
                // Act
                string texto = await herramientas.LeerLogsAsync(entorno.Destino, "pm2", app, lineas: 2);
                string filtrado = await herramientas.LeerLogsAsync(entorno.Destino, "pm2", app, filtro: "ERROR");

                // Assert
                salida.WriteLine(texto);
                _ = texto.Should().Contain($"(el de por defecto, ~/.pm2 (PM2_HOME no está definido en los comandos sin terminal)): «{archivo}-out.log», «{archivo}-error.log», «{archivo}-out-1.log»")
                    .And.EndWith($"==> «{archivo}-out.log» <==\ndos ERROR\ntres\n==> «{archivo}-error.log» <==\nfallo\n==> «{archivo}-out-1.log» <==\ninstancia\n");
                _ = filtrado.Should().EndWith($"==> «{archivo}-out.log» <==\ndos ERROR\n==> «{archivo}-error.log» <==\n==> «{archivo}-out-1.log» <==\n");
            }
            finally
            {
                _ = entorno.Servidor.ComoUsuario("rm -f ~/.pm2/logs/\"$1\"-*.log", archivo);
            }
        }

        // systemd: sin journalctl (Alpine), el error veraz; con él, un journal preparado. Como el usuario de prueba, sin grupo:
        // vacío y el aviso de que solo ve sus entradas; en el grupo systemd-journal, las líneas. Sin systemd de PID 1 no hay
        // estado de la unidad, y la respuesta lo dice.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Logs_Systemd_JournalPreparadoOErrorVeraz(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            bool isJournalctl = entorno.Servidor.ComoUsuario("command -v journalctl >/dev/null 2>&1 && echo si || echo no").Trim() == "si";
            string unidad = $"ns-logs-{Guid.NewGuid():N}"[..20] + ".service";
            string grupos = $" {entorno.Servidor.ComoUsuario("id -Gn").Trim()} ";
            bool isWheelOAdm = grupos.Contains(" wheel ", StringComparison.Ordinal) || grupos.Contains(" adm ", StringComparison.Ordinal);
            if (!isJournalctl)
            {
                // Solo la imagen alpine no trae journalctl: en las demás, que no esté es lo que falta, y la fila lo dice en lugar de
                // salir como correcta sin comprobar el journal (docs/pruebas.md).
                _ = distro.Should().Be(ContenedorSudo.Alpine, $"requisito que falta: journalctl en el contenedor {distro}, que debería traerlo");

                // Act
                string error = await IntentoAsync(() => entorno.Herramientas().LeerLogsAsync(entorno.Destino, "systemd", unidad));

                // Assert
                _ = error.Should().StartWith("ERROR: journalctl no está en el PATH del servidor: no hay journal de systemd que leer (systemd no es el gestor del sistema).");
                return;
            }

            _ = entorno.Root("""
                if [ ! -S /run/systemd/journal/socket ]; then
                  mkdir -p /run/systemd/journal
                  j=/usr/lib/systemd/systemd-journald; [ -x "$j" ] || j=/lib/systemd/systemd-journald
                  (setsid "$j" </dev/null >/dev/null 2>&1 &)
                  i=0; until [ -S /run/systemd/journal/socket ] || [ $i -gt 100 ]; do sleep 0.1; i=$((i+1)); done
                fi
                for n in 1 2 3; do printf 'OBJECT_SYSTEMD_UNIT=%s\nMESSAGE=linea %s del journal preparado\n' "$1" "$n" | logger --journald; done
                i=0; until [ "$(journalctl --no-pager -q -u "$1" | wc -l)" -ge 3 ] || [ $i -gt 100 ]; do sleep 0.1; i=$((i+1)); done
                systemd-tmpfiles --create --prefix=/run/log/journal >/dev/null 2>&1
                # Donde no se aplica entera (UBI 9 sin /etc/machine-id: el journal va suelto en /run/log/journal), lo mismo a mano.
                chgrp -R systemd-journal /run/log/journal && chmod -R g+rX /run/log/journal
                """, unidad);
            try
            {
                // Act
                string sinGrupo = await IntentoAsync(() => entorno.Herramientas().LeerLogsAsync(entorno.Destino, "systemd", unidad));
                _ = entorno.Root("usermod -a -G systemd-journal \"$1\" 2>/dev/null || gpasswd -a \"$1\" systemd-journal >/dev/null", entorno.Servidor.Usuario);
                await using GestorSesiones gestor = entorno.Servidor.Gestor();
                string conGrupo = await entorno.Servidor.Herramientas(gestor).LeerLogsAsync(entorno.Destino, "systemd", unidad, lineas: 2);

                // Assert
                salida.WriteLine(sinGrupo);
                salida.WriteLine(conGrupo);
                // Con wheel o adm (el usuario de prueba de CentOS y UBI está en wheel), la ACL de la distribución puede dar el journal.
                _ = isWheelOAdm && !sinGrupo.StartsWith("ERROR: ", StringComparison.Ordinal)
                    ? sinGrupo.Should().Contain("Tu acceso al journal completo depende del grupo").And.Contain("linea 3 del journal preparado")
                    : sinGrupo.Should().StartWith("ERROR: journalctl no pudo abrir ningún archivo del journal (código 1)").And.Contain("insufficient permissions").And.Contain("native_ssh no usa sudo").And.NotContain("journal preparado");
                _ = conGrupo.Should().NotContain("tus propias entradas").And.Contain("--- las últimas 2 entradas (2 recibidas) ---\n")
                    .And.Contain("linea 2 del journal preparado").And.Contain("linea 3 del journal preparado").And.NotContain("linea 1 del");
            }
            finally
            {
                _ = entorno.Root("gpasswd -d \"$1\" systemd-journal >/dev/null 2>&1 || true", entorno.Servidor.Usuario);
                // El journald de la prueba y su journal no se quedan para las demás pruebas del contenedor.
                _ = entorno.Root("for p in /proc/[0-9]*; do [ \"$(cat \"$p/comm\" 2>/dev/null)\" = systemd-journal ] && kill \"${p#/proc/}\"; done; rm -rf /run/log/journal /run/systemd/journal");
            }
        }

        // docker: no está en las imágenes (el error veraz); con un docker en el PATH y un socket de root sin permiso (Debian, con
        // perl para crear el socket), «sin acceso al socket».
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Logs_Docker_SinInstalarOSinAccesoAlSocket(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();

            // Act
            string sinDocker = await IntentoAsync(() => herramientas.LeerLogsAsync(entorno.Destino, "docker", "web"));

            // Assert
            _ = sinDocker.Should().Be("ERROR: docker no está en el PATH del servidor. Para otras fuentes, mira ssh_info. No se ha leído nada.");
            if (distro != ContenedorSudo.Debian)
                return;

            _ = entorno.Root("printf '#!/bin/sh\\necho NO-DEBE-LLAMARSE\\n' > /usr/local/bin/docker && chmod 755 /usr/local/bin/docker && perl -MIO::Socket::UNIX -e 'IO::Socket::UNIX->new(Local => \"/var/run/docker.sock\", Listen => 1) or die' && chmod 660 /var/run/docker.sock");
            try
            {
                string sinAcceso = await IntentoAsync(() => herramientas.LeerLogsAsync(entorno.Destino, "docker", "web"));
                _ = sinAcceso.Should().StartWith("ERROR: Sin acceso al socket de docker «/var/run/docker.sock» («srw-rw----").And.Contain("native_ssh no usa sudo").And.NotContain("NO-DEBE-LLAMARSE");
            }
            finally
            {
                _ = entorno.Root("rm -f /usr/local/bin/docker /var/run/docker.sock");
            }
        }

        // Solo lectura: ssh_logs se permite, ssh_exec no, y lo que cambia en el sistema de archivos del servidor con ssh_logs es lo
        // mismo que con una ssh_read_file (el inicio de sesión), nada más.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Logs_SoloLectura_SePermiteYNoEscribeNada(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string archivo = $"ro-{Guid.NewGuid():N}"[..14];
            _ = entorno.Servidor.ComoUsuario("mkdir -p ~/.pm2/logs && printf 'solo lectura\\n' > ~/.pm2/logs/\"$1\"-out.log", archivo);
            const string Cambios = "sleep 1.1; find / -xdev -newer \"$1\" \\( -path /proc -o -path /sys -o -path /dev -o -path /run/log/journal \\) -prune -o -print 2>/dev/null | sort";
            string bandeja = NuevaBandeja();
            HerramientasSsh herramientas = HerramientasSoloLectura(entorno, bandeja, out GestorSesiones gestor);
            await using (gestor)
                try
                {
                    // Act: la referencia (una ssh_read_file con su conexión) y después ssh_logs con las tres fuentes.
                    _ = entorno.Root("touch /tmp/ns_marca_ref; sleep 1.1");
                    _ = await herramientas.LeerArchivoAsync(entorno.Destino, "/etc/hostname");
                    string referencia = entorno.Root(Cambios, "/tmp/ns_marca_ref");
                    _ = entorno.Root("touch /tmp/ns_marca_logs; sleep 1.1");
                    string pm2 = await herramientas.LeerLogsAsync(entorno.Destino, "pm2", archivo);
                    string systemd = await IntentoAsync(() => herramientas.LeerLogsAsync(entorno.Destino, "systemd", "sshd.service"));
                    string docker = await IntentoAsync(() => herramientas.LeerLogsAsync(entorno.Destino, "docker", "web"));
                    string local = await herramientas.LeerLogsAsync(entorno.Destino, "pm2", archivo, guardarLocal: true);
                    string cambios = entorno.Root(Cambios, "/tmp/ns_marca_logs");
                    string exec = await IntentoAsync(async () => (await herramientas.EjecutarAsync(entorno.Destino, "true")).ToString()!);

                    // Assert
                    salida.WriteLine($"referencia:\n{referencia}\ncambios:\n{cambios}");
                    _ = pm2.Should().Contain("solo lectura");
                    _ = local.Should().Contain("archivo local: ");
                    _ = systemd.Should().NotContain("Rechazado");
                    _ = docker.Should().NotContain("Rechazado");
                    _ = exec.Should().Contain("Rechazado");
                    string[] nuevos = [.. cambios.Split('\n', StringSplitOptions.RemoveEmptyEntries).Except(referencia.Split('\n', StringSplitOptions.RemoveEmptyEntries)).Where(r => r is not "/tmp/ns_marca_logs" and not "/tmp")];
                    _ = nuevos.Should().BeEmpty("ssh_logs no escribe nada en el servidor");
                }
                finally
                {
                    _ = entorno.Root("rm -f /tmp/ns_marca_ref /tmp/ns_marca_logs");
                    _ = entorno.Servidor.ComoUsuario("rm -f ~/.pm2/logs/\"$1\"-out.log", archivo);
                    Directory.Delete(bandeja, recursive: true);
                }
        }
    }
}

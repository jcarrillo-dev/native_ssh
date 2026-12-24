using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Ninguna sesión de un sshd propio de las pruebas llega a los programas privilegiados del anfitrión (pruebas/sshd-local.sh,
    // confinado por defecto). Se comprueba por efecto desde una sesión real (un canal exec por ssh, sin native_ssh), sin
    // ejecutar nunca ninguno: a qué resuelve cada nombre (type -ap y los directorios del sistema) y qué inodo hay (stat -L),
    // frente al del stub y al del programa real visto desde fuera; que el uid 0 del anfitrión no está mapeado (el núcleo no
    // aplica el setuid de un fichero de root); que el bus del sistema no es un socket (el camino de run0 y pkexec hacia systemd
    // y polkit; los demás sockets de /run, abajo); y que la sesión no tiene capacidades.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ConfinamientoSshdTests : IDisposable
    {
        private static readonly string[] Privilegiados = ["sudo", "su", "pkexec", "doas", "run0", "sudoedit", "systemd-run"];
        private static readonly string[] DirectoriosSistema = ["/usr/local/sbin", "/usr/local/bin", "/usr/sbin", "/usr/bin", "/sbin", "/bin"];

        private readonly SshdPropio _sshd = new(string.Empty);

        public void Dispose() => _sshd.Dispose();

        [Fact]
        public void SesionDelSshdDePruebas_CadaPrivilegiadoEsElStubYNadaDaPrivilegios()
        {
            // Arrange: desde fuera, el stub y los programas reales (solo stat: no se ejecuta ninguno).
            string stub = Inodo(Path.Combine(_sshd.Sshd.DirectorioEstado, "stub-privilegiado"));
            HashSet<string> reales = [];
            foreach (string nombre in Privilegiados)
                foreach (string directorio in DirectoriosSistema)
                    if (Path.Exists(Path.Combine(directorio, nombre)))
                        _ = reales.Add(Inodo(Path.Combine(directorio, nombre)));
            string orden = string.Concat(
                $"for n in {string.Join(' ', Privilegiados)}; do for p in $(type -ap \"$n\") {string.Join(' ', DirectoriosSistema.Select(d => $"{d}/$n"))}; do ",
                "[ -e \"$p\" ] && printf 'NSCONF %s %s %s\\n' \"$n\" \"$p\" \"$(stat -L -c %d:%i -- \"$p\")\"; done; done; ",
                "printf 'NSUID %s\\n' \"$(tr -s ' ' < /proc/self/uid_map | tr '\\n' ';')\"; ",
                "printf 'NSBUS %s\\n' \"$(stat -L -c %F /run/dbus/system_bus_socket 2>&1)\"; ",
                "printf 'NSCAP %s\\n' \"$(sed -n 's/^CapEff:[[:space:]]*//p' /proc/self/status)\"");

            // Act
            string[] visto = Sesion(orden).Split('\n', StringSplitOptions.RemoveEmptyEntries);

            // Assert
            string[] resueltos = [.. visto.Where(l => l.StartsWith("NSCONF ", StringComparison.Ordinal))];
            _ = reales.Should().NotBeEmpty("el anfitrión tiene al menos uno de esos programas: sin él la prueba no comprueba nada");
            _ = resueltos.Should().NotBeEmpty("la sesión ve los nombres (en el stub)");
            foreach (string linea in resueltos)
            {
                string inodo = linea.Split(' ')[3];
                _ = inodo.Should().Be(stub, $"todo programa privilegiado que encuentra la sesión es el stub ({linea})");
                _ = reales.Should().NotContain(inodo, linea);
            }

            foreach (string nombre in Privilegiados.Where(n => DirectoriosSistema.Any(d => Path.Exists(Path.Combine(d, n)))))
                _ = resueltos.Should().Contain(l => l.StartsWith($"NSCONF {nombre} ", StringComparison.Ordinal), $"{nombre} existe en el anfitrión y la sesión tiene que verlo en el stub");
            string mapa = visto.Single(l => l.StartsWith("NSUID ", StringComparison.Ordinal))["NSUID ".Length..];
            _ = mapa.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(m => m.Trim().Split(' ')).Should().NotContain(c => c.Length == 3 && c[1] == "0", $"el uid 0 del anfitrión no está mapeado ({mapa})");
            _ = visto.Single(l => l.StartsWith("NSBUS ", StringComparison.Ordinal)).Should().NotContain("socket");
            _ = visto.Single(l => l.StartsWith("NSCAP ", StringComparison.Ordinal)).Should().Be("NSCAP 0000000000000000");
            _ = File.Exists(Path.Combine(_sshd.Sshd.DirectorioEstado, "confinado")).Should().BeTrue("sshd-local.sh deja lo que comprobó en «confinado»");
        }

        // Lo que el confinamiento tapa por ruta, visto desde una sesión sin conectarse a nada (find -writable y test -w miran
        // los permisos con access(2); test -S y ls, el tipo y las entradas; find -type no basta para el tipo: lo toma de la
        // entrada del directorio, que sigue diciendo socket con /dev/null montado encima): ningún socket de /run al que la sesión pueda
        // conectarse (el gestor de systemd del usuario y su bus en /run/user/<uid>, el agente de gpg, systemd y sus servicios
        // por varlink, polkit, el sshd del sistema por un socket unix…), ni el agente de SSH_AUTH_SOCK, ni lo que hay en ~/.ssh y
        // en el directorio de gpg (GNUPGHOME); y el home real de la cuenta, de solo lectura salvo el directorio de estado del
        // sshd. Las variables de quien lanza las pruebas (SSH_AUTH_SOCK, GNUPGHOME) se le dan al script con sockets de la
        // prueba. El directorio de estado, dentro de pruebas/ (en el home real si el repositorio está en él, como el de las
        // colecciones).
        [Fact]
        public void SesionDelSshdDePruebas_NoLlegaAlGestorDelUsuarioNiAlAgenteNiEscribeEnElHomeReal()
        {
            // Arrange: desde fuera, lo que la sesión vería sin el confinamiento.
            using SocketsUnixCortos sockets = new();
            string agente = sockets.Escuchar("agente/agent.1");
            string gpg = Path.GetDirectoryName(sockets.Escuchar("gpg/S.gpg-agent.ssh"))!;
            string uid = BashLocal.Ejecutar("id -u");
            string homeReal = BashLocal.Ejecutar("getent passwd \"$(id -un)\" | cut -d: -f6");
            string ssh = Path.Combine(homeReal, ".ssh");
            string[] socketsFuera = BashLocal.Ejecutar("find /run -type s -writable 2>/dev/null; true").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            string estado = Path.Combine(SshdLocal.BuscarDirectorioPruebas(), $".estado-confinado-{Guid.NewGuid():N}");
            Dictionary<string, string> entorno = new() { ["SSH_AUTH_SOCK"] = agente, ["GNUPGHOME"] = gpg };
            SshdLocal sshd;
            try
            {
                sshd = SshdLocal.EnPuertoLibre(puerto => new SshdLocal(puerto, estado, null, null, isVistaDelAnfitrion: false, entorno));
            }
            catch (InvalidOperationException ex)
            {
                // Relanza: el sshd no arrancó (el script no lo pudo confinar); su directorio de estado no lo borra nadie más.
                NativeSsh.Comun.DepuracionInterna.Escribir($"el sshd de la prueba no arrancó: {ex.Message}");
                if (Directory.Exists(estado))
                    Directory.Delete(estado, recursive: true);
                throw;
            }

            string[] visto;
            try
            {
                string orden = string.Concat(
                    "printf 'NSRUN %s\\n' \"$(find /run -type s -writable 2>/dev/null | while IFS= read -r s; do [ -S \"$s\" ] && printf '%s ' \"$s\"; done)\"; ",
                    $"printf 'NSAGENTE %s\\n' \"$(test -S '{agente}' && echo socket || echo tapado)\"; ",
                    $"printf 'NSGPG %s\\n' \"$({Entradas(gpg)})\"; ",
                    Directory.Exists(ssh) ? $"printf 'NSSSH %s\\n' \"$({Entradas(ssh)})\"; " : string.Empty,
                    $"printf 'NSHOME %s\\n' \"$(test -w '{homeReal}' && echo escribible || echo solo-lectura)\"; ",
                    $"printf 'NSESTADO %s\\n' \"$(test -w '{sshd.DirectorioEstado}' && echo escribible || echo solo-lectura)\"");

                // Act
                visto = Sesion(sshd, orden).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            }
            finally
            {
                sshd.Dispose();
                Directory.Delete(estado, recursive: true);
            }

            // Assert
            _ = BashLocal.Ejecutar($"test -S /run/user/{uid}/bus && echo socket; true").Should().Be("socket", "el anfitrión tiene el bus del usuario (el camino al gestor de systemd): sin él, la prueba no comprueba nada de /run/user");
            _ = socketsFuera.Should().Contain(s => s.StartsWith($"/run/user/{uid}/", StringComparison.Ordinal), "fuera, la sesión podría conectarse a los sockets del usuario");
            _ = BashLocal.Ejecutar($"test -w '{homeReal}' && echo escribible; true").Should().Be("escribible", "fuera, el home real se puede escribir");
            _ = visto.Single(l => l.StartsWith("NSRUN", StringComparison.Ordinal)).Should().Be("NSRUN ", "dentro, ningún socket de /run admite la conexión de la sesión");
            _ = visto.Single(l => l.StartsWith("NSAGENTE ", StringComparison.Ordinal)).Should().Be("NSAGENTE tapado", "el agente de SSH_AUTH_SOCK está tapado");
            _ = visto.Single(l => l.StartsWith("NSGPG ", StringComparison.Ordinal)).Should().Be("NSGPG 0", "el directorio de gpg está vacío");
            if (Directory.Exists(ssh))
                _ = visto.Single(l => l.StartsWith("NSSSH ", StringComparison.Ordinal)).Should().Be("NSSSH 0", "~/.ssh del home real está vacío");
            _ = visto.Single(l => l.StartsWith("NSHOME ", StringComparison.Ordinal)).Should().Be("NSHOME solo-lectura", "el home real es de solo lectura");
            _ = visto.Single(l => l.StartsWith("NSESTADO ", StringComparison.Ordinal)).Should().Be("NSESTADO escribible", "el directorio de estado del sshd sigue escribible (su log y su pid)");
        }

        // El binario NativeSsh como subproceso solo se conecta a sshd confinados: con el directorio de ssh de un sshd que pidió
        // la vista del anfitrión (sin confinar), el cliente no lo arranca; sin directorio, le da uno vacío.
        [Fact]
        public async Task ClienteDelBinario_ConUnSshdSinConfinar_NoArranca()
        {
            // Arrange
            using SshdPropio sinConfinar = new(string.Empty, isVistaDelAnfitrion: true);

            // Act
            Func<Task> arrancar = async () => await (await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string> { ["NATIVE_SSH_DIRECTORIO_SSH"] = sinConfinar.Sshd.DirectorioEstado })).DisposeAsync();
            Func<Task> confinado = async () => await (await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string> { ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado })).DisposeAsync();

            // Assert
            _ = sinConfinar.Sshd.IsConfinado.Should().BeFalse();
            _ = await arrancar.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Arnés de pruebas cerrado*no es un sshd confinado*");
            _ = await confinado.Should().NotThrowAsync();
        }

        // Lo que el confinamiento tapa por la ruta de SSH_AUTH_SOCK y GNUPGHOME, con un espacio al final de la ruta (un nombre
        // válido): se tapa esa ruta exacta, no la recortada. El directorio de gpg lleva un archivo y la sesión lo ve vacío; el
        // agente no es un socket.
        [Fact]
        public void RutasConUnEspacioAlFinal_SeTapanTalCual()
        {
            // Arrange
            using SocketsUnixCortos sockets = new();
            string agente = sockets.Escuchar("agente/agent.1 ");
            string raiz = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_conf_{Guid.NewGuid():N}")).FullName;
            string gpg = Directory.CreateDirectory(Path.Combine(raiz, "gpg ")).FullName;
            File.WriteAllText(Path.Combine(gpg, "secring.gpg"), "clave de la prueba\n");
            try
            {
                string[] visto;
                using (SshdPropio sshd = new(string.Empty, entornoScript: new Dictionary<string, string> { ["SSH_AUTH_SOCK"] = agente, ["GNUPGHOME"] = gpg }))
                {
                    // Act
                    visto = Sesion(sshd.Sshd, string.Concat(
                        $"printf 'NSAGENTE %s\\n' \"$(test -S '{agente}' && echo socket || echo tapado)\"; ",
                        $"printf 'NSGPG %s\\n' \"$({Entradas(gpg)})\"")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                }

                // Assert
                _ = File.Exists(Path.Combine(gpg, "secring.gpg")).Should().BeTrue("fuera, el directorio de gpg tiene su archivo");
                _ = visto.Single(l => l.StartsWith("NSAGENTE ", StringComparison.Ordinal)).Should().Be("NSAGENTE tapado", "el agente de SSH_AUTH_SOCK, con su espacio al final, está tapado");
                _ = visto.Single(l => l.StartsWith("NSGPG ", StringComparison.Ordinal)).Should().Be("NSGPG 0", "GNUPGHOME, con su espacio al final, está vacío y se puede listar");
            }
            finally
            {
                File.Delete(Path.Combine(gpg, "secring.gpg"));
                Directory.Delete(gpg);
                Directory.Delete(raiz);
            }
        }

        // Con un salto de línea en la ruta de SSH_AUTH_SOCK o de GNUPGHOME, la lista de lo tapado (una línea por cosa) no
        // puede llevarla: el sshd no arranca y el error lo dice, en vez de dejarla sin tapar.
        [Theory]
        [InlineData("SSH_AUTH_SOCK")]
        [InlineData("GNUPGHOME")]
        public void RutaConUnSaltoDeLinea_ElSshdNoArranca(string variable)
        {
            // Arrange
            using SocketsUnixCortos sockets = new();
            string raiz = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_conf_{Guid.NewGuid():N}")).FullName;
            string ruta = variable == "SSH_AUTH_SOCK" ? sockets.Escuchar("agente/a\nb") : Directory.CreateDirectory(Path.Combine(raiz, "gpg\nx")).FullName;
            Exception? error;
            try
            {
                // Act
                error = Record.Exception(() => new SshdPropio(string.Empty, entornoScript: new Dictionary<string, string> { [variable] = ruta }).Dispose());
            }
            finally
            {
                if (variable == "GNUPGHOME")
                    Directory.Delete(ruta);
                Directory.Delete(raiz);
            }

            // Assert
            _ = error.Should().BeOfType<InvalidOperationException>($"con un salto de línea en {variable} el sshd no puede arrancar");
            _ = error!.Message.Should().Contain("salto de línea").And.Contain(variable);
        }

        // Un directorio de lo tapado que la sesión no puede listar no se da por vacío: el sshd no arranca. Aquí, un GNUPGHOME que
        // fuera es un directorio de /run/user/<uid> y dentro no existe (el confinamiento vació /run/user/<uid>): ls falla. Solo
        // se mira si es un directorio, sin leer nada de él. (Un enlace colgante no sirve: ls lo lista, con su nombre.)
        [Fact]
        public void DirectorioTapadoQueLaSesionNoPuedeListar_ElSshdNoArranca()
        {
            // Arrange
            string uid = BashLocal.Ejecutar("id -u");
            string? gpg = Directory.Exists($"/run/user/{uid}/systemd") ? $"/run/user/{uid}/systemd" : Directory.EnumerateDirectories($"/run/user/{uid}").Order(StringComparer.Ordinal).FirstOrDefault();
            _ = gpg.Should().NotBeNull("el anfitrión tiene algún directorio en /run/user/<uid>: sin él, la prueba no comprueba nada");

            // Act
            Exception? error = Record.Exception(() => new SshdPropio(string.Empty, entornoScript: new Dictionary<string, string> { ["GNUPGHOME"] = gpg! }).Dispose());

            // Assert
            _ = error.Should().BeOfType<InvalidOperationException>("la sesión no puede listar ese directorio: no se puede dar por vacío");
            _ = error!.Message.Should().Contain("no está confinado").And.Contain(gpg);
        }

        // El /var/tmp de las sesiones no es el del anfitrión: lo que el producto deja allí (los temporales de las subidas en
        // /var/tmp/native_ssh-<usuario>/subidas) no llega al directorio del usuario que pasa las pruebas. Por resolución:
        // dispositivo e inodo dentro y fuera, sin escribir nada.
        [Fact]
        public void VarTmpDeLaSesion_NoEsElDelAnfitrion()
        {
            // Arrange
            string fuera = Inodo("/var/tmp");

            // Act
            string[] visto = Sesion("printf 'NSVARTMP %s %s\\n' \"$(stat -c %d:%i /var/tmp)\" \"$(test -w /var/tmp && test -k /var/tmp && echo escribible-sticky || echo no)\"").Split('\n', StringSplitOptions.RemoveEmptyEntries);

            // Assert
            string linea = visto.Single(l => l.StartsWith("NSVARTMP ", StringComparison.Ordinal));
            _ = linea.Split(' ')[1].Should().NotBe(fuera, "el /var/tmp de la sesión es otro sistema de archivos que el del anfitrión");
            _ = linea.Split(' ')[2].Should().Be("escribible-sticky", "las sesiones escriben en él como en un /var/tmp");
        }

        // El /tmp de las sesiones tampoco es el del anfitrión: lo que el producto deja en /tmp/native_ssh-<usuario> desde una
        // sesión de las pruebas (las salidas de guardarSalida, y el barrido de 24 h que hace allí) no llega al del usuario que
        // pasa las pruebas, que es también su bandeja local. Por resolución: dispositivo e inodo dentro y fuera, sin escribir nada.
        [Fact]
        public void TmpDeLaSesion_NoEsElDelAnfitrion()
        {
            // Arrange
            string fuera = Inodo("/tmp");

            // Act
            string[] visto = Sesion("printf 'NSTMP %s %s\\n' \"$(stat -c %d:%i /tmp)\" \"$(test -w /tmp && test -k /tmp && echo escribible-sticky || echo no)\"").Split('\n', StringSplitOptions.RemoveEmptyEntries);

            // Assert
            string linea = visto.Single(l => l.StartsWith("NSTMP ", StringComparison.Ordinal));
            _ = linea.Split(' ')[1].Should().NotBe(fuera, "el /tmp de la sesión es otro sistema de archivos que el del anfitrión");
            _ = linea.Split(' ')[2].Should().Be("escribible-sticky", "las sesiones escriben en él como en un /tmp");
        }

        // Lo que las sesiones tienen que ver no puede estar dentro de /var/tmp, que en ellas es otro: con TMPDIR en /var/tmp, el
        // sshd no arranca y el error lo dice. El script para antes de crear nada en él.
        [Fact]
        public void TmpdirDentroDeVarTmp_ElSshdNoArranca()
        {
            // Act
            Exception? error = Record.Exception(() => new SshdPropio(string.Empty, entornoScript: new Dictionary<string, string> { ["TMPDIR"] = "/var/tmp" }).Dispose());

            // Assert
            _ = error.Should().BeOfType<InvalidOperationException>("las sesiones no verían lo que las pruebas preparan en TMPDIR");
            _ = error!.Message.Should().Contain("está dentro de /var/tmp");
        }

        // TMPDIR no puede ser /tmp: el /tmp de las sesiones es un tmpfs propio que solo deja ver directorios propios de /tmp, y
        // no verían lo que las pruebas preparan en TMPDIR.
        [Fact]
        public void TmpdirQueEsTmp_ElSshdNoArranca()
        {
            // Act
            Exception? error = Record.Exception(() => new SshdPropio(string.Empty, entornoScript: new Dictionary<string, string> { ["TMPDIR"] = "/tmp" }).Dispose());

            // Assert
            _ = error.Should().BeOfType<InvalidOperationException>("las sesiones no verían lo que las pruebas preparan en TMPDIR");
            _ = error!.Message.Should().Contain("es /tmp");
        }

        // Lo que las sesiones tienen que ver de /tmp tiene que existir al arrancar el sshd: lo que se cree después suelto en /tmp
        // no lo ven nunca.
        [Fact]
        public void DirectorioVisibleDeTmpQueNoExiste_ElSshdNoArranca()
        {
            // Arrange
            string noExiste = $"/tmp/ns_no_existe_{Guid.NewGuid():N}";

            // Act
            Exception? error = Record.Exception(() => new SshdPropio(string.Empty, entornoScript: new Dictionary<string, string> { ["NATIVE_SSH_SSHD_TMP_VISIBLES"] = noExiste }).Dispose());

            // Assert
            _ = error.Should().BeOfType<InvalidOperationException>("las sesiones no lo verían");
            _ = error!.Message.Should().Contain(noExiste).And.Contain("no existe");
        }

        // Lo que una sesión deja en su /tmp no aparece en el del anfitrión; desde fuera se ve por el espacio de nombres del sshd
        // (SshdLocal.RutaEnLasSesiones), que es por donde miran las pruebas que comprueban un archivo del servidor en /tmp.
        [Fact]
        public void ArchivoQueLaSesionDejaEnTmp_SoloSeVePorElEspacioDeNombresDelSshd()
        {
            // Arrange
            string ruta = $"/tmp/ns_marca_{Guid.NewGuid():N}";
            try
            {
                // Act
                _ = Sesion($"printf dentro > {ruta}");

                // Assert
                _ = File.Exists(ruta).Should().BeFalse("el /tmp de la sesión no es el del anfitrión");
                _ = File.ReadAllText(_sshd.Sshd.RutaEnLasSesiones(ruta)).Should().Be("dentro");
            }
            finally
            {
                // Si la marca cayera en el /tmp del anfitrión, no se deja allí.
                File.Delete(ruta);
            }
        }

        // Lo que el anfitrión tenga montado dentro de /tmp (un FUSE de AppImage en /tmp/.mount_*, p. ej.) llega bloqueado al espacio
        // de usuario del sshd confinado: la copia de paso de /tmp que hace confinar.sh no se puede desmontar por partes, y el sshd
        // tiene que arrancar igual. Se simula sin privilegios: sshd-local.sh corre dentro de otro espacio de usuario y de montaje
        // (unshare, como el propio script) con un tmpfs montado en un directorio de la raíz de los programas de las pruebas (en
        // /tmp, y visible para las sesiones): para el sshd confinado, ese tmpfs es un montaje del anfitrión dentro de /tmp.
        [Fact]
        public void ConUnMontajeDentroDeTmp_ElSshdConfinadoArranca()
        {
            // Arrange
            string montaje = Directory.CreateDirectory(Path.Combine(ArnesProgramas.Raiz, $"m_{Guid.NewGuid():N}"[..14])).FullName;
            string estado = Path.Combine(Path.GetTempPath(), $"ns_sshd_montaje_{Guid.NewGuid():N}");
            string home = Path.Combine(Path.GetTempPath(), $"ns_home_{Guid.NewGuid():N}");
            string script = Path.Combine(SshdLocal.BuscarDirectorioPruebas(), "sshd-local.sh");
            Dictionary<string, string> entorno = SshdLocal.EntornoScript(estado, PuertosPruebas.Libre().ToString(CultureInfo.InvariantCulture), null, null, home);
            try
            {
                // Act
                (int codigo, string salida) = EjecutarConEntorno(["unshare", "--user", "--map-current-user", "--mount", "--keep-caps", "bash", "-c", "mount -t tmpfs tmpfs \"$1\" && exec bash \"$2\" iniciar", "ns", montaje, script], entorno);

                // Assert
                _ = codigo.Should().Be(0, "el sshd confinado arranca aunque dentro de /tmp haya un montaje del anfitrión: {0}", salida);
                _ = File.Exists(Path.Combine(estado, "confinado")).Should().BeTrue();
            }
            finally
            {
                _ = EjecutarConEntorno(["bash", script, "parar"], entorno);
                foreach (string directorio in (string[])[estado, home])
                    if (Directory.Exists(directorio))
                        Directory.Delete(directorio, recursive: true);
                Directory.Delete(montaje);
            }
        }

        // Cuántas entradas tiene un directorio, como orden de shell: un ls que falla no cuenta como vacío (da «fallo»).
        private static string Entradas(string directorio) => $"if l=$(ls -A -- '{directorio}'); then printf '%s' \"$l\" | wc -c; else echo fallo; fi";

        private static string Inodo(string ruta)
        {
            (int codigo, string salida) = Ejecutar("stat", ["-L", "-c", "%d:%i", "--", ruta]);
            return codigo == 0 ? salida.Trim() : throw new InvalidOperationException($"stat de {ruta} falló: {salida}");
        }

        // Una orden por un canal exec del sshd de la prueba, con ssh y sin leer ~/.ssh (configuración vacía, la clave y el
        // known_hosts del sshd, sin agente).
        private string Sesion(string orden) => Sesion(_sshd.Sshd, orden);

        private static string Sesion(SshdLocal sshd, string orden)
        {
            (int codigo, string salida) = Ejecutar("ssh", ["-F", "/dev/null", "-i", sshd.RutaClave, "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none", "-o", $"UserKnownHostsFile={sshd.RutaKnownHosts}", "-o", "GlobalKnownHostsFile=/dev/null", "-o", "StrictHostKeyChecking=yes", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-p", sshd.Puerto.ToString(CultureInfo.InvariantCulture), $"{sshd.Usuario}@{sshd.Host}", orden]);
            return codigo == 0 ? salida : throw new InvalidOperationException($"La orden en la sesión falló ({codigo}): {salida}");
        }

        // Una orden (orden[0] con sus argumentos) con el entorno de sshd-local.sh encima del de las pruebas: su código y lo que
        // escribió. Si no termina en dos minutos, se mata (es hija de este proceso) y es un fallo.
        private static (int Codigo, string Salida) EjecutarConEntorno(string[] orden, IReadOnlyDictionary<string, string> entorno)
        {
            ProcessStartInfo inicio = new(orden[0], orden[1..]) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach ((string clave, string valor) in entorno)
                inicio.Environment[clave] = valor;
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            Task<string> salida = proceso.StandardOutput.ReadToEndAsync();
            if (!proceso.WaitForExit(TimeSpan.FromMinutes(2)))
            {
                proceso.Kill(entireProcessTree: true);
                proceso.WaitForExit();
                throw new TimeoutException($"'{string.Join(' ', orden)}' no terminó en dos minutos: {salida.Result}{errores.Result}");
            }

            return (proceso.ExitCode, salida.Result + errores.Result);
        }

        private static (int Codigo, string Salida) Ejecutar(string programa, string[] argumentos)
        {
            ProcessStartInfo inicio = new(programa, argumentos) { RedirectStandardOutput = true, RedirectStandardError = true };
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = proceso.StandardOutput.ReadToEnd();
            proceso.WaitForExit();
            return (proceso.ExitCode, proceso.ExitCode == 0 ? salida : salida + errores.Result);
        }
    }
}

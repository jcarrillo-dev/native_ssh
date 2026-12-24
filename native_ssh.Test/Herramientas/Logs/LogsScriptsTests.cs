using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Logs
{
    // Los scripts de ssh_logs, ejecutados con bash local y programas falsos (journalctl, systemctl, docker, podman, grep) que
    // apuntan cada argumento en un registro: la orden que llega es la fija, con cada valor como un único argumento y en su
    // forma --opcion=valor o detrás de '--', y lo que va en el filtro nunca se ejecuta. Ningún script escribe archivos.
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Design", "CA1063:Implement IDisposable Correctly", Justification = "Clase de prueba sellada sin finalizador.")]
    public sealed partial class LogsScriptsTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_logs_{Guid.NewGuid():N}")).FullName;

        public LogsScriptsTests()
        {
            string bin = Directory.CreateDirectory(Path.Combine(_directorio, "bin")).FullName;
            foreach (string programa in (string[])["journalctl", "systemctl", "docker", "podman"])
            {
                string ruta = Path.Combine(bin, programa);
                File.WriteAllText(ruta, $"#!/bin/bash\n{{ printf 'PROG:%s\\n' {programa}; for a in \"$@\"; do printf 'ARG:%s\\n' \"$a\"; done; }} >> \"$NS_REGISTRO\"\nprintf 'linea uno ERROR\\nlinea dos\\n'\n");
                ArchivoEjecutable.Reinstalar(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        private string Registro => Path.Combine(_directorio, "registro.txt");

        private (int Codigo, string Salida, string Errores) Ejecutar(string script, string? pm2Home = null)
        {
            ProcessStartInfo inicio = new("bash", ["--noprofile", "--norc", "-c", script])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = _directorio
            };
            inicio.Environment["PATH"] = Path.Combine(_directorio, "bin") + ":/usr/bin:/bin";
            inicio.Environment["NS_REGISTRO"] = Registro;
            inicio.Environment["HOME"] = _directorio;
            _ = inicio.Environment.Remove("PM2_HOME");
            if (pm2Home is not null)
                inicio.Environment["PM2_HOME"] = pm2Home;
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = proceso.StandardOutput.ReadToEnd();
            proceso.WaitForExit();
            return (proceso.ExitCode, salida, errores.Result);
        }

        // Lo que la prueba escribió (o copió y marcó) para ejecutarlo, reinstalado con su modo por install
        // (ArchivoEjecutable.Reinstalar): el que se ejecuta no lo ha abierto para escribir el proceso de pruebas.
        private static void Reinstalado(string ruta) => ArchivoEjecutable.Reinstalar(ruta, File.GetUnixFileMode(ruta));

        private string[] Llamadas() => File.Exists(Registro) ? File.ReadAllLines(Registro) : [];

        [Fact]
        public void CuerpoSystemd_LaOrdenEsLaFija()
        {
            // Arrange
            HerramientasSsh.DesdeLogs? desde = HerramientasSsh.ValidarDesdeLogs("2h");
            string script = HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Systemd, "nginx.service", 50, desde, null, "0123456789abcdef0123456789abcdef");

            // Act
            (int codigo, string salida, _) = Ejecutar(script);

            // Assert
            _ = codigo.Should().Be(0);
            _ = salida.Should().StartWith("__NS_LOGS_0123456789abcdef0123456789abcdef__\n").And.Contain("linea dos");
            _ = Llamadas().Should().Equal("PROG:journalctl", "ARG:--no-pager", "ARG:--all", "ARG:-o", "ARG:short-iso", "ARG:--unit=nginx.service", "ARG:--since=-2h", "ARG:-n", "ARG:50");
        }

        // El filtro con texto de ataque llega a grep como un solo patrón literal detrás de -e, y no se ejecuta nada.
        [Theory]
        [InlineData("$(touch canario)")]
        [InlineData("`touch canario`")]
        [InlineData("'; touch canario; '")]
        [InlineData("--vacuum-time=1s")]
        [InlineData("-k")]
        public void Filtro_EsUnPatronLiteralYNoSeEjecuta(string filtro)
        {
            // Arrange
            string script = HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Systemd, "x", 10, null, HerramientasSsh.ValidarFiltroLogs(filtro), null);
            string canario = Path.Combine(_directorio, "canario");

            // Act
            (int codigo, string salida, string errores) = Ejecutar(script);

            // Assert
            _ = codigo.Should().Be(0, errores);
            _ = salida.Should().BeEmpty("ninguna línea del falso contiene el filtro");
            _ = File.Exists(canario).Should().BeFalse();
            _ = Llamadas().Should().Equal("PROG:journalctl", "ARG:--no-pager", "ARG:--all", "ARG:-o", "ARG:short-iso", "ARG:--unit=x");
        }

        [Fact]
        public void Filtro_SeleccionaLasLineasQueLoContienen()
        {
            // Arrange
            string script = HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Docker, "web", 5, HerramientasSsh.ValidarDesdeLogs("1d"), "ERROR", null);

            // Act
            (int codigo, string salida, _) = Ejecutar(script);

            // Assert
            _ = codigo.Should().Be(0);
            _ = salida.Should().Be("linea uno ERROR\n");
            _ = Llamadas().Should().Equal("PROG:docker", "ARG:logs", "ARG:--timestamps", "ARG:--since=24h", "ARG:--", "ARG:web");
        }

        [Theory]
        [InlineData("systemd")]
        [InlineData("pm2")]
        [InlineData("docker")]
        [InlineData("podman")]
        public void Cuerpo_AnulaGrepOptionsAntesDelFiltro(string programa)
        {
            // Act
            string script = HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.ValidarFuenteLogs(programa), "web", 5, null, "casa", "abc");

            // Assert
            int anulada = script.IndexOf("unset GREP_OPTIONS\n", StringComparison.Ordinal);
            _ = anulada.Should().BeGreaterThan(-1);
            _ = script.IndexOf("grep -a", StringComparison.Ordinal).Should().BeGreaterThan(anulada);
        }

        [Theory]
        [InlineData("docker")]
        [InlineData("podman")]
        public void CuerpoContenedor_LaOrdenEsLaFija(string programa)
        {
            // Arrange
            string script = HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.ValidarFuenteLogs(programa), "web-1", 20, HerramientasSsh.ValidarDesdeLogs("2026-10-29 14:00"), null, null);

            // Act
            (int codigo, _, _) = Ejecutar(script);

            // Assert
            _ = codigo.Should().Be(0);
            _ = Llamadas().Should().Equal($"PROG:{programa}", "ARG:logs", "ARG:--timestamps", "ARG:--since=2026-10-29T14:00:00", "ARG:--tail=20", "ARG:--", "ARG:web-1");
        }

        // El código del programa del log manda (un journalctl que falla no se tapa con el de tail).
        [Fact]
        public void CuerpoSystemd_ConFiltro_ElCodigoEsElDeJournalctl()
        {
            // Arrange
            File.WriteAllText(Path.Combine(_directorio, "bin", "journalctl"), "#!/bin/bash\necho 'Failed to parse timestamp' >&2\nexit 1\n");
            Reinstalado(Path.Combine(_directorio, "bin", "journalctl"));
            string script = HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Systemd, "x", 10, null, "a", null);

            // Act
            (int codigo, _, string errores) = Ejecutar(script);

            // Assert
            _ = codigo.Should().Be(1);
            _ = errores.Should().Contain("Failed to parse timestamp");
        }

        [Fact]
        public void CabeceraSystemd_SoloShowConLasPropiedadesFijas()
        {
            // Arrange
            File.WriteAllText(Path.Combine(_directorio, "bin", "systemctl"), "#!/bin/bash\n{ for a in \"$@\"; do printf 'ARG:%s\\n' \"$a\"; done; } >> \"$NS_REGISTRO\"\nprintf 'LoadState=loaded\\nActiveState=active\\nOtra=x\\nNRestarts=3\\n'\n");
            Reinstalado(Path.Combine(_directorio, "bin", "systemctl"));
            string script = HerramientasSsh.ConstruirCabeceraLogs(HerramientasSsh.FuenteLogsEnum.Systemd, "nginx.service", "0123456789abcdef0123456789abcdef");

            // Act
            (int codigo, string salida, string errores) = Ejecutar(script);

            // Assert
            _ = codigo.Should().Be(0, errores);
            string sinMarca = salida[(salida.IndexOf('\n', StringComparison.Ordinal) + 1)..];
            Dictionary<string, string> datos = HerramientasSsh.InterpretarSondeo(sinMarca, "prueba");
            // /run/systemd/system en esta máquina decide si se llama: si no se llamó, no hay datos de show.
            _ = datos.ContainsKey("showcodigo").Should().Be(Directory.Exists("/run/systemd/system"));
            if (datos.ContainsKey("showcodigo"))
            {
                _ = Llamadas().Should().Equal("ARG:show", "ARG:--no-pager", "ARG:-p", "ARG:" + HerramientasSsh.PropiedadesSystemd, "ARG:--", "ARG:nginx.service");
                _ = datos["p_LoadState"].Should().Be("loaded");
                _ = datos["p_NRestarts"].Should().Be("3");
                _ = datos.Should().NotContainKey("p_Otra");
            }
        }

        [Fact]
        public void Pm2_LeeOutErrorYLosDeCadaInstancia_ConElNombreDeArchivoDePm2()
        {
            // Arrange
            string home = Path.Combine(_directorio, "pm2home");
            string logs = Directory.CreateDirectory(Path.Combine(home, "logs")).FullName;
            File.WriteAllText(Path.Combine(logs, "api-v2-out.log"), "o1\no2\no3\n");
            File.WriteAllText(Path.Combine(logs, "api-v2-error.log"), "e1\n");
            File.WriteAllText(Path.Combine(logs, "api-v2-out-0.log"), "c0\n");
            File.WriteAllText(Path.Combine(logs, "otra-out.log"), "NO\n");
            File.WriteAllText(Path.Combine(logs, "api-v2-outx.log"), "NO\n");

            // Act
            (int codigo, string salida, string errores) = Ejecutar(HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Pm2, "api_v2", 2, null, null, null), home);
            (int codigoCabecera, string cabecera, _) = Ejecutar(HerramientasSsh.ConstruirCabeceraLogs(HerramientasSsh.FuenteLogsEnum.Pm2, "api_v2", "0123456789abcdef0123456789abcdef"), home);

            // Assert
            _ = codigo.Should().Be(0, errores);
            _ = salida.Should().Be("==> «api-v2-out.log» <==\no2\no3\n==> «api-v2-error.log» <==\ne1\n==> «api-v2-out-0.log» <==\nc0\n");
            _ = codigoCabecera.Should().Be(0);
            Dictionary<string, string> datos = HerramientasSsh.InterpretarSondeo(cabecera[(cabecera.IndexOf('\n', StringComparison.Ordinal) + 1)..], "prueba");
            _ = datos["pm2archivos"].Should().Be("3");
            _ = datos["pm2home"].Should().Be(home);
            _ = datos["pm2var"].Should().Be("si");
            _ = datos["pm2logs"].Should().Be("si");
            _ = datos["f0"].Should().Be("api-v2-out.log");
        }

        // pm2 no admite desde ni hasta, así que sin 'lineas' siempre hay filtro (LeerLogsAsync): un cuerpo de pm2 sin ninguno de
        // los dos no se construye (antes tenía una rama con cat que nada alcanzaba).
        [Fact]
        public void Pm2_SinLineasNiFiltro_NoSeConstruye()
        {
            // Act
            Action construir = () => HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Pm2, "app", null, null, null, null);

            // Assert
            _ = construir.Should().Throw<InvalidOperationException>().WithMessage("*pm2*");
        }

        // Un archivo de pm2 que no termina en salto de línea no pega la cabecera del siguiente a su última línea (se añade el
        // salto que falta).
        [Fact]
        public void Pm2_ArchivoSinSaltoFinal_LaCabeceraSiguienteVaEnSuLinea()
        {
            // Arrange
            string home = Path.Combine(_directorio, "pm2home");
            string logs = Directory.CreateDirectory(Path.Combine(home, "logs")).FullName;
            File.WriteAllText(Path.Combine(logs, "app-out.log"), "o1\no2\no3");
            File.WriteAllText(Path.Combine(logs, "app-error.log"), "e1\n");

            // Act
            (int codigo, string salida, string errores) = Ejecutar(HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Pm2, "app", 2, null, null, null), home);

            // Assert
            _ = codigo.Should().Be(0, errores);
            _ = errores.Should().BeEmpty();
            _ = salida.Should().Be("==> «app-out.log» <==\no2\no3\n==> «app-error.log» <==\ne1\n");
        }

        [Fact]
        public void Pm2_SinPm2Home_UsaElDePorDefecto()
        {
            // Act
            (_, string cabecera, _) = Ejecutar(HerramientasSsh.ConstruirCabeceraLogs(HerramientasSsh.FuenteLogsEnum.Pm2, "app", "0123456789abcdef0123456789abcdef"));

            // Assert
            Dictionary<string, string> datos = HerramientasSsh.InterpretarSondeo(cabecera[(cabecera.IndexOf('\n', StringComparison.Ordinal) + 1)..], "prueba");
            _ = datos["pm2home"].Should().Be(Path.Combine(_directorio, ".pm2"));
            _ = datos["pm2var"].Should().BeEmpty();
            _ = datos["pm2logs"].Should().Be("no");
            _ = datos["pm2archivos"].Should().Be("0");
        }

        // Con el directorio de partida de la conexión, pm2 se busca en él aunque el canal tenga otro HOME (el que deja un
        // ~/.bashrc); sin directorio de partida (y sin PM2_HOME), no se sabe dónde: pm2home vacío, no '/.pm2'.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Pm2_ConElHomeDeLaConexion_NoUsaElDelCanal(bool isConHome)
        {
            // Arrange
            string cuenta = Directory.CreateDirectory(Path.Combine(_directorio, "cuenta")).FullName;
            _ = Directory.CreateDirectory(Path.Combine(cuenta, ".pm2", "logs"));
            File.WriteAllText(Path.Combine(cuenta, ".pm2", "logs", "app-out.log"), "o1\n");
            _ = Directory.CreateDirectory(Path.Combine(_directorio, ".pm2", "logs"));

            // Act
            (_, string cabecera, _) = Ejecutar(HerramientasSsh.ConstruirCabeceraLogs(HerramientasSsh.FuenteLogsEnum.Pm2, "app", "0123456789abcdef0123456789abcdef", isConHome: true, home: isConHome ? cuenta : null));
            (_, string cuerpo, _) = isConHome ? Ejecutar(HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Pm2, "app", 5, null, null, null, isConHome: true, home: cuenta)) : (0, string.Empty, string.Empty);

            // Assert
            Dictionary<string, string> datos = HerramientasSsh.InterpretarSondeo(cabecera[(cabecera.IndexOf('\n', StringComparison.Ordinal) + 1)..], "prueba");
            _ = datos["pm2home"].Should().Be(isConHome ? Path.Combine(cuenta, ".pm2") : string.Empty);
            _ = datos["pm2logs"].Should().Be(isConHome ? "si" : "no");
            if (isConHome)
                _ = cuerpo.Should().Contain("o1");
        }

        // Sin PM2_HOME ni directorio de partida (pm2home vacío): ssh_logs lo dice en lugar de buscar en «/logs», y ssh_info dice
        // que no se sabe dónde estarían los archivos.
        [Fact]
        public void Pm2_SinDirectorioNiPm2Home_LoDiceElError()
        {
            // Arrange
            Dictionary<string, string> datos = new() { ["pm2home"] = string.Empty, ["pm2var"] = string.Empty, ["pm2logs"] = "no", ["pm2"] = string.Empty };

            // Act
            Action cabecera = () => _ = HerramientasSsh.CabeceraPm2("app", datos);
            string info = HerramientasSsh.DescribirPm2(datos);

            // Assert
            _ = cabecera.Should().Throw<NativeSsh.Comun.NativeSshException>().Which.Message.Should().StartWith("No se sabe dónde están los logs de pm2: PM2_HOME no está definido en los comandos sin terminal y la conexión no tiene directorio de partida");
            _ = info.Should().StartWith("no se sabe dónde estarían sus archivos: PM2_HOME no está definido y la conexión no tiene directorio de partida;");
        }

        // docker sin socket accesible: la cabecera no llega a llamar a inspect; con DOCKER_HOST remoto, sí.
        [Fact]
        public void CabeceraDocker_SinSocket_NoLlamaAInspect()
        {
            // Act
            (int codigo, string cabecera, _) = Ejecutar("DOCKER_HOST=unix:///no/existe.sock\n" + HerramientasSsh.ConstruirCabeceraLogs(HerramientasSsh.FuenteLogsEnum.Docker, "web", "0123456789abcdef0123456789abcdef"));
            (_, string remota, _) = Ejecutar("export DOCKER_HOST=tcp://10.0.0.1:2375\n" + HerramientasSsh.ConstruirCabeceraLogs(HerramientasSsh.FuenteLogsEnum.Docker, "web", "0123456789abcdef0123456789abcdef"));

            // Assert
            _ = codigo.Should().Be(0);
            Dictionary<string, string> datos = HerramientasSsh.InterpretarSondeo(cabecera[(cabecera.IndexOf('\n', StringComparison.Ordinal) + 1)..], "prueba");
            _ = datos["dockeracceso"].Should().Be("sin_socket");
            _ = datos["dockersocket"].Should().Be("/no/existe.sock");
            _ = datos.Should().NotContainKey("inspcodigo");
            Dictionary<string, string> datosRemota = HerramientasSsh.InterpretarSondeo(remota[(remota.IndexOf('\n', StringComparison.Ordinal) + 1)..], "prueba");
            _ = datosRemota["dockeracceso"].Should().Be("remoto");
            _ = datosRemota["inspcodigo"].Should().Be("0");
            _ = Llamadas().Should().Equal("PROG:docker", "ARG:container", "ARG:inspect", "ARG:--format", "ARG:{{.State.Status}}|{{.RestartCount}}|{{.State.StartedAt}}", "ARG:--", "ARG:web");
        }

        // Qué es el docker del PATH. Un script (como el de podman-docker) o un enlace a podman cuentan como
        // podman; un ELF que no es podman, como binario. En solo lectura, la cabecera no llama a un docker que no sea binario.
        [Fact]
        public void TipoDocker_ScriptEnlaceAPodmanYBinario()
        {
            // Arrange: el docker falso del constructor es un script; un 'podman' (copia de /bin/true, ELF) con un enlace 'docker'.
            string otro = Directory.CreateDirectory(Path.Combine(_directorio, "otro")).FullName;
            File.Copy("/bin/true", Path.Combine(otro, "podman"));
            Reinstalado(Path.Combine(otro, "podman"));
            _ = File.CreateSymbolicLink(Path.Combine(otro, "docker"), Path.Combine(otro, "podman"));
            string elf = Directory.CreateDirectory(Path.Combine(_directorio, "elf")).FullName;
            File.Copy("/bin/true", Path.Combine(elf, "docker"));
            Reinstalado(Path.Combine(elf, "docker"));
            // Un ELF con la marca del cliente de docker (la ruta de módulo de Go que lleva el binario real).
            string marcado = Directory.CreateDirectory(Path.Combine(_directorio, "marcado")).FullName;
            File.Copy("/bin/true", Path.Combine(marcado, "docker"));
            File.AppendAllText(Path.Combine(marcado, "docker"), "github.com/docker/cli");
            Reinstalado(Path.Combine(marcado, "docker"));
            // El mismo archivo que el podman del PATH (un enlace duro) y un ELF con la marca de podman.
            string duro = Directory.CreateDirectory(Path.Combine(_directorio, "duro")).FullName;
            File.Copy(Path.Combine(marcado, "docker"), Path.Combine(duro, "podman"));
            Reinstalado(Path.Combine(duro, "podman"));
            using (Process ln = Process.Start("ln", [Path.Combine(duro, "podman"), Path.Combine(duro, "docker")]))
                ln.WaitForExit();
            string conMarcaPodman = Directory.CreateDirectory(Path.Combine(_directorio, "mmarca")).FullName;
            File.Copy(Path.Combine(marcado, "docker"), Path.Combine(conMarcaPodman, "docker"));
            File.AppendAllText(Path.Combine(conMarcaPodman, "docker"), "github.com/containers/podman/v5");
            Reinstalado(Path.Combine(conMarcaPodman, "docker"));
            string cabecera = HerramientasSsh.ConstruirCabeceraLogs(HerramientasSsh.FuenteLogsEnum.Docker, "web", "0123456789abcdef0123456789abcdef", isSoloLectura: true);

            // Act
            Dictionary<string, string> script = Datos(Ejecutar("export DOCKER_HOST=tcp://10.0.0.1:2375\n" + cabecera).Salida);
            Dictionary<string, string> enlace = Datos(Ejecutar($"export PATH={otro}:$PATH\n" + cabecera).Salida);
            // Con un socket usable (propio): así solo la marca, el -ef o la de podman pueden parar la ejecución en la cabecera.
            using SocketsUnixCortos sockets = new();
            string rutaSocket = sockets.Escuchar("d.sock");
            string conSocket = $"export DOCKER_HOST=unix://{rutaSocket}\n";
            Dictionary<string, string> binario = Datos(Ejecutar($"{conSocket}export PATH={elf}:$PATH\n" + cabecera).Salida);
            Dictionary<string, string> conMarca = Datos(Ejecutar($"{conSocket}export PATH={marcado}:$PATH\n" + cabecera).Salida);
            Dictionary<string, string> enlaceDuro = Datos(Ejecutar($"{conSocket}export PATH={duro}:$PATH\n" + cabecera).Salida);
            Dictionary<string, string> marcaPodman = Datos(Ejecutar($"{conSocket}export PATH={conMarcaPodman}:$PATH\n" + cabecera).Salida);

            // Assert
            _ = script["dockertipo"].Should().Be("script");
            _ = script.Should().NotContainKey("inspcodigo", "en solo lectura no se llama a un docker que es un script");
            _ = Llamadas().Should().BeEmpty();
            _ = HerramientasSsh.DockerComoPodman(script).Should().Contain("es un script");
            _ = enlace["dockertipo"].Should().Be("podman");
            _ = HerramientasSsh.DockerComoPodman(enlace).Should().Contain("es podman");
            _ = binario["dockertipo"].Should().Be("binario");
            _ = HerramientasSsh.DockerComoPodman(binario).Should().Contain("no lleva la marca del cliente de docker", "H-B: un ELF sin la marca no se sabe si es docker");
            // La cabecera no llega a ejecutar docker en ninguno de estos casos (la condición del
            // script, no solo el mensaje de C# después).
            foreach (Dictionary<string, string> rechazado in (Dictionary<string, string>[])[script, enlace, binario, enlaceDuro, marcaPodman])
                _ = rechazado.Should().NotContainKey("inspcodigo");
            _ = HerramientasSsh.DockerComoPodman(conMarca).Should().BeNull("un ELF con la marca del cliente de docker, sin la de podman, sin DOCKER_HOST remoto ni socket de podman");
            _ = conMarca["inspcodigo"].Should().Be("0", "el control: con la marca y el socket usable, la cabecera sí lo ejecuta");
            _ = HerramientasSsh.DockerComoPodman(enlaceDuro).Should().Contain("es el mismo archivo que el podman del PATH");
            _ = HerramientasSsh.DockerComoPodman(marcaPodman).Should().Contain("lleva dentro la marca de podman");
        }

        private string ElfDockerConSocket(SocketsUnixCortos sockets, out string prefijo)
        {
            string marcado = Directory.CreateDirectory(Path.Combine(_directorio, "marcado")).FullName;
            string docker = Path.Combine(marcado, "docker");
            File.Copy("/bin/true", docker);
            File.AppendAllText(docker, "github.com/docker/cli");
            Reinstalado(docker);
            string rutaSocket = sockets.Escuchar("d.sock");
            prefijo = $"export DOCKER_HOST=unix://{rutaSocket}\nexport PATH={marcado}:$PATH\n";
            return docker;
        }

        // El cuerpo vuelve a mirar la identidad en su propio canal: si el binario ya no es el que comprobó la cabecera, no lo
        // ejecuta aunque la ruta sea la misma y sin leerlo; si es el mismo, tampoco lo lee y lo ejecuta.
        [Fact]
        public void CuerpoDocker_ConOtraIdentidad_SaleSinEjecutar_YConLaMisma_NoLeeElBinario()
        {
            // Arrange
            using SocketsUnixCortos sockets = new();
            string docker = ElfDockerConSocket(sockets, out string prefijo);
            string grep = Path.Combine(_directorio, "bin", "grep");
            File.WriteAllText(grep, "#!/bin/sh\n: >> \"$NS_REGISTRO\"\nexec /usr/bin/grep \"$@\"\n");
            ArchivoEjecutable.Reinstalar(grep, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string cabecera = HerramientasSsh.ConstruirCabeceraLogs(HerramientasSsh.FuenteLogsEnum.Docker, "web", "0123456789abcdef0123456789abcdef", isSoloLectura: true);
            Dictionary<string, string> datos = Datos(Ejecutar(prefijo + cabecera).Salida);
            MarcasDockerGuardadas marcas = HerramientasSsh.MarcasDelSondeo(datos, "huella")!;
            File.Delete(Registro);
            string mismas = HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Docker, "web", 5, null, null, null, datos["dockerreal"], marcas);
            string otras = HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Docker, "web", 5, null, null, null, datos["dockerreal"], marcas with { Identidad = marcas.Identidad + "1" });

            // Act
            int codigoMismas = Ejecutar(prefijo + mismas).Codigo;
            bool isLeido = File.Exists(Registro);
            (int codigoOtras, _, string errores) = Ejecutar(prefijo + otras);

            // Assert
            _ = marcas.RutaReal.Should().Be(docker);
            _ = codigoMismas.Should().Be(0);
            _ = isLeido.Should().BeFalse("con la misma identidad no se lee el binario");
            _ = codigoOtras.Should().Be(HerramientasSsh.CodigoDockerNoCuadraLogs, errores);
        }

        // Un perfil puede exportar variables con los nombres que usan los scripts. Todos los que deciden sobre docker asignan las
        // suyas antes de leerlas: un ELF sin la marca del cliente de docker sigue sin pasar por bueno.
        [Fact]
        public void VariablesDelEntorno_NoHacenPasarPorBuenoUnElfSinMarca()
        {
            // Arrange
            string elf = Directory.CreateDirectory(Path.Combine(_directorio, "elf")).FullName;
            string docker = Path.Combine(elf, "docker");
            File.Copy("/bin/true", docker);
            Reinstalado(docker);
            using SocketsUnixCortos sockets = new();
            string rutaSocket = sockets.Escuchar("d.sock");
            string entorno = $"export DOCKER_HOST=unix://{rutaSocket}\nexport PATH={elf}:$PATH\n";
            string cabecera = HerramientasSsh.ConstruirCabeceraLogs(HerramientasSsh.FuenteLogsEnum.Docker, "web", "0123456789abcdef0123456789abcdef", isSoloLectura: true);
            string identidad = Ejecutar($"TZ=UTC stat -L -c '%d:%i:%s:%y:%z' -- '{docker}'").Salida.TrimEnd();
            string precargadas = $"{entorno}export ckr='{docker}' cki='{identidad}' ckm=si ckp=no dkm=si dkp=no dke=no dkc=defecto dt=binario dr='{docker}' de='{docker}' da=si sr=/x sock={rutaSocket}\n";

            // Act
            Dictionary<string, string> enCabecera = Datos(Ejecutar(precargadas + cabecera).Salida);
            Dictionary<string, string> enInfo = HerramientasSsh.InterpretarSondeo(Ejecutar(precargadas + HerramientasSsh.ConstruirSondeo(HerramientasSsh.SeccionInfoEnum.Logs, isEscribible: false, [])).Salida, "prueba");
            int codigoCuerpo = Ejecutar(precargadas + HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Docker, "web", 5, null, null, null, docker)).Codigo;

            // Assert
            _ = enCabecera["dockermarca"].Should().Be("no");
            _ = enCabecera.Should().NotContainKey("inspcodigo");
            _ = enInfo["dockermarca"].Should().Be("no");
            _ = codigoCuerpo.Should().Be(HerramientasSsh.CodigoDockerNoCuadraLogs);
        }

        // El candado tampoco se fía de lo que traiga el entorno: 'flock_sin_e' salta la prueba de flock y 'anexar' abre (y crea) el
        // archivo. ssh_write_file con append pone 'anexar' después de esta definición.
        [Fact]
        public void DefinicionCandado_NoHeredaSusVariablesDelEntorno()
        {
            // Act
            (int codigo, string texto, _) = Ejecutar($"export anexar=si flock_sin_e=si\n{HerramientasSsh.DefinicionCandado.ReplaceLineEndings("\n")}\nprintf '[%s][%s]' \"$anexar\" \"$flock_sin_e\"");

            // Assert
            _ = codigo.Should().Be(0);
            _ = texto.Should().Be("[][]");
        }

        // Lo que no sea un resultado claro de un binario con identidad estable no se guarda.
        [Theory]
        [InlineData("dockermarca", "error")]
        [InlineData("dockermarcapodman", "error")]
        [InlineData("dockermarca", "")]
        [InlineData("dockeridentidad", "")]
        [InlineData("dockerreal", "")]
        [InlineData("dockertipo", "script")]
        public void MarcasDelSondeo_SinResultadoClaro_NoSeGuarda(string clave, string valor)
        {
            // Arrange
            Dictionary<string, string> datos = new(StringComparer.Ordinal) { [HerramientasSsh.ClaveCruda("dockerreal")] = "/usr/bin/docker", ["dockerreal"] = "/usr/bin/docker", ["dockertipo"] = "binario", ["dockermarca"] = "si", ["dockermarcapodman"] = "no", ["dockeridentidad"] = "1:2:3:4:5" };
            MarcasDockerGuardadas? control = HerramientasSsh.MarcasDelSondeo(datos, "huella");
            datos[clave == "dockerreal" ? HerramientasSsh.ClaveCruda(clave) : clave] = valor;

            // Act
            MarcasDockerGuardadas? marcas = HerramientasSsh.MarcasDelSondeo(datos, "huella");

            // Assert
            _ = control.Should().NotBeNull();
            _ = marcas.Should().BeNull();
        }

        [Fact]
        public void MarcasVigentes_SoloConLaMismaClaveDeHost()
        {
            // Arrange
            MarcasDockerGuardadas marcas = new("/usr/bin/docker", "1:2:3:4:5", "si", "no", "huella");

            // Act / Assert
            _ = HerramientasSsh.MarcasVigentes(marcas, "huella").Should().BeSameAs(marcas);
            _ = HerramientasSsh.MarcasVigentes(marcas, "otra").Should().BeNull();
            _ = HerramientasSsh.MarcasVigentes(marcas, null).Should().BeNull();
            _ = HerramientasSsh.MarcasVigentes(null, "huella").Should().BeNull();
        }

        // Lo guardado son datos del servidor: una ruta con comillas y órdenes no se ejecuta.
        [Fact]
        public void PrefijoMarcasDocker_EscapaLoQueVinoDelServidor()
        {
            // Arrange
            string marca = Path.Combine(_directorio, "inyectado");
            MarcasDockerGuardadas marcas = new($"/x'; touch {marca}; '", "1:2", "si", "no", "huella");

            // Act
            (int codigo, string salida, _) = Ejecutar(HerramientasSsh.PrefijoMarcasDocker(marcas) + "printf '%s' \"$ckr\"");

            // Assert
            _ = codigo.Should().Be(0);
            _ = salida.Should().Be(marcas.RutaReal);
            _ = File.Exists(marca).Should().BeFalse();
        }

        // journalctl sin --all cambia por «[NB blob data]» un mensaje con bytes no UTF-8 o NUL y,
        // con filtro, esas entradas se perdían. Journal propio hecho con systemd-journal-remote (sin tocar el del sistema); el
        // journalctl falso llama al real con --file delante de los argumentos del script.
        [FactRequisito(RequisitoEnum.JournalRemoto, RequisitoEnum.Journalctl)]
        public void Systemd_ConFiltro_NoPierdeMensajesBinarios()
        {
            const string Remoto = RequisitosPrueba.JournalRemotoRuta;

            // Arrange
            string journal = Path.Combine(_directorio, "j.journal");
            using (MemoryStream exportado = new())
            {
                long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
                byte[][] crudos = [Encoding.ASCII.GetBytes("ERROR uno"), [.. Encoding.ASCII.GetBytes("ERROR dos "), 0xff, 0xfd, .. Encoding.ASCII.GetBytes(" latin1")], Encoding.ASCII.GetBytes("ERROR tres"), [.. Encoding.ASCII.GetBytes("ERROR cuatro "), 0, .. Encoding.ASCII.GetBytes(" nul")], Encoding.ASCII.GetBytes("ERROR cinco")];
                for (int i = 0; i < crudos.Length; i++)
                {
                    exportado.Write(Encoding.ASCII.GetBytes($"__REALTIME_TIMESTAMP={t + i}\n__MONOTONIC_TIMESTAMP={i + 1}\n_BOOT_ID=0123456789abcdef0123456789abcdef\n_SYSTEMD_UNIT=web.service\n_HOSTNAME=h\nSYSLOG_IDENTIFIER=web\nMESSAGE\n"));
                    exportado.Write(BitConverter.GetBytes((ulong)crudos[i].Length));
                    exportado.Write(crudos[i]);
                    exportado.Write("\n\n"u8);
                }

                ProcessStartInfo inicio = new(Remoto, ["-o", journal, "-"]) { RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true };
                using Process remoto = Process.Start(inicio)!;
                remoto.StandardInput.BaseStream.Write(exportado.ToArray());
                remoto.StandardInput.Close();
                remoto.WaitForExit();
            }

            File.WriteAllText(Path.Combine(_directorio, "bin", "journalctl"), $"#!/bin/bash\nexec /usr/bin/journalctl --file '{journal}' \"$@\"\n");
            Reinstalado(Path.Combine(_directorio, "bin", "journalctl"));
            string script = HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Systemd, "web.service", 10, null, "ERROR", null);

            // Act
            (int codigo, string salida, string errores) = Ejecutar(script);

            // Assert
            _ = codigo.Should().Be(0, errores);
            _ = salida.Should().Contain("ERROR uno").And.Contain("ERROR dos").And.Contain("ERROR tres").And.Contain("ERROR cuatro").And.Contain("ERROR cinco").And.NotContain("blob data");
        }

        // En solo lectura la cabecera no ejecuta un docker, aunque sea el
        // cliente de docker, si su socket es el de podman o DOCKER_HOST es remoto; con un socket propio, sí (el control de que la
        // prueba ve la ejecución). El docker es una copia de env con la marca del cliente de docker: '"$dr" container inspect'
        // ejecuta el 'container' del PATH, que lo apunta en el registro.
        [Fact]
        public void CabeceraDockerSoloLectura_NoEjecutaDockerConElSocketDePodmanNiRemoto()
        {
            // Arrange
            string marcado = Directory.CreateDirectory(Path.Combine(_directorio, "marcado")).FullName;
            File.Copy("/usr/bin/env", Path.Combine(marcado, "docker"));
            File.AppendAllText(Path.Combine(marcado, "docker"), "github.com/docker/cli");
            Reinstalado(Path.Combine(marcado, "docker"));
            string bin = Path.Combine(_directorio, "bin");
            File.WriteAllText(Path.Combine(bin, "container"), "#!/bin/bash\necho \"CONTAINER:$*\" >> \"$NS_REGISTRO\"\necho 'running|0|ahora'\n");
            ArchivoEjecutable.Reinstalar(Path.Combine(bin, "container"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using SocketsUnixCortos sockets = new();
            string propio = sockets.Escuchar("d.sock");
            string dePodman = sockets.Escuchar(Path.Combine("podman", "podman.sock"));
            string cabecera = $"export PATH={marcado}:$PATH\n" + HerramientasSsh.ConstruirCabeceraLogs(HerramientasSsh.FuenteLogsEnum.Docker, "web", "0123456789abcdef0123456789abcdef", isSoloLectura: true);

            // Act
            Dictionary<string, string> conPodman = Datos(Ejecutar($"export DOCKER_HOST=unix://{dePodman}\n" + cabecera).Salida);
            Dictionary<string, string> remoto = Datos(Ejecutar("export DOCKER_HOST=tcp://10.0.0.1:2375\n" + cabecera).Salida);
            string[] llamadasSinEjecutar = Llamadas();
            Dictionary<string, string> conPropio = Datos(Ejecutar($"export DOCKER_HOST=unix://{propio}\n" + cabecera).Salida);

            // Assert
            _ = llamadasSinEjecutar.Should().BeEmpty("con el socket de podman o un DOCKER_HOST remoto la cabecera no ejecuta docker");
            _ = conPodman.Should().NotContainKey("inspcodigo");
            _ = remoto.Should().NotContainKey("inspcodigo");
            _ = HerramientasSsh.DockerComoPodman(conPodman).Should().Contain("el socket de docker es el de podman");
            _ = HerramientasSsh.DockerComoPodman(remoto).Should().Contain("no se puede saber si es podman");
            _ = conPropio["inspcodigo"].Should().Be("0", "con un socket propio, el cliente de docker sí se ejecuta");
            _ = Llamadas().Should().ContainSingle().Which.Should().StartWith("CONTAINER:inspect --format");
        }

        // Lo que el servidor escribe en stderr se cita línea a línea.
        [Fact]
        public void AvisoErrores_CitaCadaLineaPorSeparado() =>
            HerramientasSsh.AvisoErroresLogs(new HerramientasSsh.ErroresCanal("grep: a: binary file matches\ngrep: b: binary file matches\n", false)).Should().Be("el servidor escribió en la salida de errores: «grep: a: binary file matches»; «grep: b: binary file matches».");

        // En solo lectura, un contexto de docker distinto del de por defecto (DOCKER_CONTEXT o el
        // currentContext de config.json) puede llevar al socket de podman: cuenta como podman.
        [Fact]
        public void ContextoDocker_DistintoDelDePorDefecto_CuentaComoPodman()
        {
            // Arrange
            string marcado = Directory.CreateDirectory(Path.Combine(_directorio, "marcado")).FullName;
            File.Copy("/bin/true", Path.Combine(marcado, "docker"));
            File.AppendAllText(Path.Combine(marcado, "docker"), "github.com/docker/cli");
            Reinstalado(Path.Combine(marcado, "docker"));
            string config = Directory.CreateDirectory(Path.Combine(_directorio, ".docker")).FullName;
            using SocketsUnixCortos sockets = new();
            string rutaSocket = sockets.Escuchar("d.sock");
            string cabecera = $"export DOCKER_HOST=unix://{rutaSocket}\nexport PATH={marcado}:$PATH\n" + HerramientasSsh.ConstruirCabeceraLogs(HerramientasSsh.FuenteLogsEnum.Docker, "web", "0123456789abcdef0123456789abcdef", isSoloLectura: true);

            // Act
            Dictionary<string, string> sinContexto = Datos(Ejecutar(cabecera).Salida);
            Dictionary<string, string> variable = Datos(Ejecutar("export DOCKER_CONTEXT=remoto\n" + cabecera).Salida);
            File.WriteAllText(Path.Combine(config, "config.json"), "{\n  \"auths\": {},\n  \"currentContext\": \"podman\"\n}\n");
            Dictionary<string, string> archivo = Datos(Ejecutar(cabecera).Salida);
            File.WriteAllText(Path.Combine(config, "config.json"), "{ \"currentContext\": \"default\" }");
            Dictionary<string, string> porDefecto = Datos(Ejecutar(cabecera).Salida);

            // Assert
            _ = HerramientasSsh.DockerComoPodman(sinContexto).Should().BeNull();
            // Con el contexto, la cabecera no llega a ejecutar docker (con el socket usable, solo el contexto lo para).
            _ = sinContexto["inspcodigo"].Should().Be("0", "el control: sin contexto y con el socket usable, la cabecera sí lo ejecuta");
            _ = variable.Should().NotContainKey("inspcodigo");
            _ = archivo.Should().NotContainKey("inspcodigo");
            _ = Llamadas().Should().BeEmpty();
            _ = HerramientasSsh.DockerComoPodman(variable).Should().Contain("contexto de docker distinto del de por defecto");
            _ = HerramientasSsh.DockerComoPodman(archivo).Should().Contain("contexto de docker distinto del de por defecto");
            _ = HerramientasSsh.DockerComoPodman(porDefecto).Should().BeNull();
        }

        private static Dictionary<string, string> Datos(string salida) => HerramientasSsh.InterpretarSondeo(salida[(salida.IndexOf('\n', StringComparison.Ordinal) + 1)..], "prueba");

        // Ningún script de ssh_logs lleva una orden que escriba o siga, ni sudo, ni redirige a un archivo.
        [Fact]
        public void NingunScript_LlevaOrdenesQueEscriban()
        {
            foreach (HerramientasSsh.FuenteLogsEnum fuente in Enum.GetValues<HerramientasSsh.FuenteLogsEnum>())
            {
                // Arrange
                string[] scripts =
                [
                    HerramientasSsh.ConstruirCabeceraLogs(fuente, "x", "0123456789abcdef0123456789abcdef"),
                    HerramientasSsh.ConstruirCuerpoLogs(fuente, "x", 10, fuente == HerramientasSsh.FuenteLogsEnum.Pm2 ? null : HerramientasSsh.ValidarDesdeLogs("1h"), "f", "0123456789abcdef0123456789abcdef"),
                    HerramientasSsh.ConstruirCuerpoLogs(fuente, "x", 10, null, null, null)
                ];

                foreach (string script in scripts)
                {
                    // Assert
                    StringBuilder palabras = new();
                    foreach (string vetada in (string[])["sudo", "vacuum", "--rotate", "--flush", "--follow", " exec ", " rm ", " stop", "restart", "mktemp", "tee ", "> /", ">/tmp", ">>"])
                        if (script.Contains(vetada, StringComparison.Ordinal))
                            _ = palabras.Append(vetada).Append(' ');
                    _ = palabras.ToString().Should().BeEmpty($"el script de {fuente} no debe llevarlas:\n{script}");
                }
            }
        }
    }
}

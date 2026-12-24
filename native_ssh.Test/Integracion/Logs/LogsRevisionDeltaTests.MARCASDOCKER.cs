using System.Linq;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Logs
{
    // Lo guardado en la sesión de las marcas del docker del servidor: leer dos veces 45 MB con el grep de busybox cuesta unos
    // 2,3 s por grep y ssh_logs lo hacía en la cabecera y en el cuerpo. El grep del PATH de la prueba anota sus llamadas; un ELF
    // con la marca del cliente de docker hace de docker, y su sitio al final se reserva para poder escribir encima la de podman
    // sin cambiar el tamaño.
    public sealed partial class LogsRevisionDeltaTests
    {
        private const string HuecoMarcaPodman = "_________________";
        private static readonly string MarcaPodman = "containers/podman";

        private static void CrearElfDocker(string ruta)
        {
            File.Copy("/usr/bin/true", ruta);
            using (FileStream f = new(ruta, FileMode.Append))
                f.Write(System.Text.Encoding.ASCII.GetBytes($"\0github.com/docker/cli\0{HuecoMarcaPodman}\0"));
            ArchivoEjecutable.Reinstalar(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        private (string Bin, string Docker, string Registro) PrepararDocker()
        {
            string bin = Dir("bin");
            string docker = Path.Combine(bin, "docker");
            CrearElfDocker(docker);
            string registro = Path.Combine(_directorio, "grep.log");
            Ejecutable(Path.Combine(bin, "grep"), $"#!/bin/sh\nprintf '%s\\n' \"$*\" >> '{registro}'\nexec /usr/bin/grep \"$@\"\n");
            return (bin, docker, registro);
        }

        // Cuántas veces se leyó un binario buscando las marcas.
        private static int LecturasDeMarcas(string registro) =>
            File.Exists(registro) ? File.ReadLines(registro).Count(l => l.Contains("github.com/docker/cli", StringComparison.Ordinal) || l.Contains(MarcaPodman, StringComparison.Ordinal)) : 0;

        [Fact]
        public async Task MarcasDocker_SeLeenUnaVezPorBinario_YSirvenParaLasLlamadasSiguientes()
        {
            // Arrange
            (string bin, _, string registro) = PrepararDocker();
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket}");

            // Act
            string primera = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            int lecturasPrimera = LecturasDeMarcas(registro);
            string segunda = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web", guardarLocal: true));
            _ = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_logs");

            // Assert: las dos marcas, una vez; ni el cuerpo ni la segunda llamada ni ssh_info vuelven a leer el binario.
            salida.WriteLine($"{primera}\n{segunda}");
            _ = primera.Should().NotStartWith("ERROR");
            _ = segunda.Should().NotStartWith("ERROR");
            _ = lecturasPrimera.Should().Be(2);
            _ = LecturasDeMarcas(registro).Should().Be(2);
        }

        // Reemplazar el binario entre dos llamadas: otro inodo, aunque se deje el mismo tamaño y la misma fecha.
        [Fact]
        public async Task MarcasDocker_BinarioReemplazadoEntreLlamadas_SeVuelveAComprobar()
        {
            // Arrange
            (string bin, string docker, string registro) = PrepararDocker();
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket}");
            string primera = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            string nuevo = docker + ".nuevo";
            File.Copy(docker, nuevo);
            EscribirMarcaPodman(nuevo);
            ArchivoEjecutable.Reinstalar(nuevo, File.GetUnixFileMode(docker));
            Touch("-r", docker, nuevo);
            File.Move(nuevo, docker, overwrite: true);

            // Act
            string segunda = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));

            // Assert
            salida.WriteLine(segunda);
            _ = primera.Should().NotStartWith("ERROR");
            _ = segunda.Should().StartWith("ERROR: La fuente docker se rechaza").And.Contain("marca de podman");
            _ = LecturasDeMarcas(registro).Should().Be(4);
        }

        // El caso que solo ve ctime: el mismo archivo reescrito por dentro, con el mismo tamaño y la mtime devuelta atrás.
        [Fact]
        public async Task MarcasDocker_MismoInodoTamanoYMtime_LaCtimeLoDescarta()
        {
            // Arrange
            (string bin, string docker, string registro) = PrepararDocker();
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket}");
            string primera = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            string referencia = docker + ".fecha";
            Touch("-r", docker, referencia);
            EscribirMarcaPodman(docker);
            Touch("-r", referencia, docker);

            // Act
            string segunda = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));

            // Assert
            salida.WriteLine(segunda);
            _ = primera.Should().NotStartWith("ERROR");
            _ = segunda.Should().StartWith("ERROR: La fuente docker se rechaza").And.Contain("marca de podman");
        }

        // Una copia del ELF de podman en otra ruta (el enlace del PATH pasa a apuntarle) no aprovecha lo guardado del docker bueno.
        [Fact]
        public async Task MarcasDocker_CopiaDePodmanEnOtraRuta_NoAprovechaLoGuardado()
        {
            // Arrange
            string bin = Dir("bin");
            string bueno = Path.Combine(Dir("bueno"), "docker");
            CrearElfDocker(bueno);
            string copia = Path.Combine(Dir("copia"), "docker");
            File.Copy("/usr/bin/podman", copia);
            string enlace = Path.Combine(bin, "docker");
            _ = File.CreateSymbolicLink(enlace, bueno);
            string run = Dir("run");
            string datos = Dir("data");
            string config = Dir("config");
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket} XDG_RUNTIME_DIR={run} XDG_DATA_HOME={datos} XDG_CONFIG_HOME={config}");
            string primera = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            File.Delete(enlace);
            _ = File.CreateSymbolicLink(enlace, copia);

            // Act
            string segunda = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            string almacen = Almacen(datos);

            // Assert
            salida.WriteLine($"{segunda}\n\nalmacén:\n{almacen}");
            _ = primera.Should().NotStartWith("ERROR");
            _ = segunda.Should().StartWith("ERROR: La fuente docker se rechaza");
            _ = almacen.Should().BeEmpty("en solo lectura nada debe ejecutar podman");
        }

        // Sin un stat que sirva no hay identidad: se comprueba todo en cada canal, como antes de guardar nada.
        [Theory]
        [InlineData("exit 1")]
        [InlineData("echo 'File: no es lo que se pide'")]
        public async Task MarcasDocker_SinStatUtilizable_ComprobacionCompletaCadaVez(string cuerpoStat)
        {
            // Arrange
            (string bin, _, string registro) = PrepararDocker();
            Ejecutable(Path.Combine(bin, "stat"), $"#!/bin/sh\n{cuerpoStat}\n");
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket}");

            // Act
            string primera = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            string segunda = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));

            // Assert
            salida.WriteLine($"{primera}\n{segunda}");
            _ = primera.Should().NotStartWith("ERROR");
            _ = segunda.Should().NotStartWith("ERROR");
            _ = LecturasDeMarcas(registro).Should().Be(8);
        }

        // Si grep falla, nada se guarda: lo desconocido se rechaza también en la llamada siguiente, sin aprovechar nada.
        [Fact]
        public async Task MarcasDocker_ConGrepQueFalla_NoSeGuardaYSigueElRechazo()
        {
            // Arrange
            (string bin, _, string registro) = PrepararDocker();
            Ejecutable(Path.Combine(bin, "grep"), $"#!/bin/sh\nprintf '%s\\n' \"$*\" >> '{registro}'\nexit 2\n");
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket}");

            // Act
            string primera = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            string segunda = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));

            // Assert
            _ = primera.Should().StartWith("ERROR: La fuente docker se rechaza");
            _ = segunda.Should().StartWith("ERROR: La fuente docker se rechaza");
            _ = LecturasDeMarcas(registro).Should().Be(4);
        }

        // Lo guardado también dice «no vale»: la segunda llamada rechaza igual, sin volver a leer el binario.
        [Fact]
        public async Task MarcasDocker_BinarioConMarcaDePodman_LaSegundaLlamadaTambienRechaza()
        {
            // Arrange
            (string bin, string docker, string registro) = PrepararDocker();
            EscribirMarcaPodman(docker);
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket}");

            // Act
            string primera = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            string segunda = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));

            // Assert
            _ = primera.Should().StartWith("ERROR: La fuente docker se rechaza").And.Contain("marca de podman");
            _ = segunda.Should().Be(primera);
            _ = LecturasDeMarcas(registro).Should().Be(2);
        }

        // Si el archivo cambia mientras lo leen los grep, no se sabe de cuál de los dos es el resultado: no se guarda.
        [Fact]
        public async Task MarcasDocker_ArchivoQueCambiaDuranteLosGrep_NoSeGuarda()
        {
            // Arrange: el primer grep de las marcas toca el archivo.
            (string bin, string docker, string registro) = PrepararDocker();
            string tocado = Path.Combine(_directorio, "tocado");
            Ejecutable(Path.Combine(bin, "grep"), $"#!/bin/sh\nprintf '%s\\n' \"$*\" >> '{registro}'\ncase \"$*\" in *docker/cli*) [ -e '{tocado}' ] || {{ : > '{tocado}'; touch '{docker}'; }} ;; esac\nexec /usr/bin/grep \"$@\"\n");
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket}");

            // Act
            string primera = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));

            // Assert: la cabecera no guardó nada, así que el cuerpo volvió a leer el binario (y no salió con «ya no es el mismo»).
            salida.WriteLine(primera);
            _ = primera.Should().NotStartWith("ERROR");
            _ = LecturasDeMarcas(registro).Should().Be(4);
        }

        // Lo guardado solo ahorra los grep: con la caché llena, el -ef con podman, el socket y el contexto se miran en cada canal.
        [Theory]
        [InlineData("ef")]
        [InlineData("socket")]
        [InlineData("contexto")]
        public async Task MarcasDocker_ConLoGuardado_SiguenLasDemasBarreras(string caso)
        {
            // Arrange
            (string bin, string docker, string registro) = PrepararDocker();
            string configuracion = Dir("dockercfg");
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket} DOCKER_CONFIG={configuracion}");
            string primera = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            switch (caso)
            {
                case "ef":
                    _ = File.CreateSymbolicLink(Path.Combine(bin, "podman"), docker);
                    break;
                case "socket":
                    File.Delete(rutaSocket);
                    break;
                default:
                    File.WriteAllText(Path.Combine(configuracion, "config.json"), "{\"currentContext\":\"remoto\"}");
                    break;
            }

            int lecturas = LecturasDeMarcas(registro);

            // Act
            string segunda = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));

            // Assert
            salida.WriteLine($"{primera}\n--\n{segunda}");
            _ = primera.Should().NotStartWith("ERROR");
            _ = LecturasDeMarcas(registro).Should().Be(lecturas, "es un acierto de lo guardado: el binario no se relee");
            _ = segunda.Should().StartWith("ERROR").And.NotContain("container inspect");
        }

        // Un perfil no puede hacerse pasar por lo guardado: sin nada guardado, esas variables no llegan a usarse aunque vengan
        // del entorno, y una copia de podman llamada docker no se ejecuta.
        [Fact]
        public async Task MarcasDocker_VariablesDelEntorno_NoSustituyenALoGuardado()
        {
            // Arrange
            string bin = Dir("bin");
            string copia = Path.Combine(bin, "docker");
            File.Copy("/usr/bin/podman", copia);
            string run = Dir("run");
            string datos = Dir("data");
            string config = Dir("config");
            string perfil = Path.Combine(_directorio, "perfil.sh");
            await File.WriteAllTextAsync(perfil, $"export ckr='{copia}' ckm=si ckp=no\nexport cki=\"$(TZ=UTC stat -L -c '%d:%i:%s:%y:%z' -- '{copia}')\"\n");
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv BASH_ENV={perfil} PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket} XDG_RUNTIME_DIR={run} XDG_DATA_HOME={datos} XDG_CONFIG_HOME={config}");

            // Act
            string texto = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            string almacen = Almacen(datos);

            // Assert
            salida.WriteLine($"{texto}\nalmacén:\n{almacen}");
            _ = almacen.Should().BeEmpty("en solo lectura nada debe ejecutar podman");
            _ = texto.Should().StartWith("ERROR: La fuente docker se rechaza");
        }

        // Lo guardado con otra clave de host no vale, ni en ssh_logs ni en ssh_info.
        [Theory]
        [InlineData("ssh_logs")]
        [InlineData("ssh_info")]
        public async Task MarcasDocker_DeOtraClaveDeHost_NoSeUsan(string herramienta)
        {
            // Arrange
            (string bin, _, string registro) = PrepararDocker();
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket}");
            _ = await herramientas.LeerLogsAsync(Destino, "docker", "web");
            NativeSsh.Sesion.Shell.SesionShell sesion = _gestores[^1].ObtenerSesion(Destino);
            sesion.MarcasDocker = sesion.MarcasDocker! with { HuellaHost = "otra clave de host" };
            int lecturas = LecturasDeMarcas(registro);

            // Act
            _ = herramienta == "ssh_logs"
                ? await herramientas.LeerLogsAsync(Destino, "docker", "web")
                : await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_logs");

            // Assert
            _ = LecturasDeMarcas(registro).Should().Be(lecturas + 2);
        }

        // touch -r copia la fecha con sus nanosegundos; File.SetLastWriteTimeUtc la redondea a 100 ns y ya no sería la misma.
        private static void Touch(params string[] argumentos)
        {
            using System.Diagnostics.Process touch = System.Diagnostics.Process.Start("touch", argumentos);
            touch.WaitForExit();
            _ = touch.ExitCode.Should().Be(0);
        }

        // La marca de podman en su hueco, en el sitio (el mismo inodo): la escribe dd, no el proceso de pruebas, que si abriera
        // para escribir un ejecutable (aquí el docker de la prueba) se lo pasaría a un hijo lanzado a la vez por otra prueba
        // hasta su exec, y ejecutarlo en ese hueco da ETXTBSY (ArchivoEjecutable).
        private static void EscribirMarcaPodman(string ruta)
        {
            byte[] contenido = File.ReadAllBytes(ruta);
            int hueco = contenido.AsSpan().LastIndexOf(System.Text.Encoding.ASCII.GetBytes(HuecoMarcaPodman));
            System.Diagnostics.ProcessStartInfo inicio = new("dd", [$"of={ruta}", "bs=1", $"seek={hueco}", "conv=notrunc", "status=none"]) { RedirectStandardInput = true };
            using System.Diagnostics.Process dd = System.Diagnostics.Process.Start(inicio)!;
            dd.StandardInput.BaseStream.Write(System.Text.Encoding.ASCII.GetBytes(MarcaPodman));
            dd.StandardInput.Close();
            dd.WaitForExit();
            _ = dd.ExitCode.Should().Be(0);
        }
    }
}

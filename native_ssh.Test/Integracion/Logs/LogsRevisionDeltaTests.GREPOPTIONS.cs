using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Logs
{
    // GREP_OPTIONS en el entorno del servidor: un grep anterior a 3.6 la sigue leyendo, y el de la máquina de las pruebas ya no.
    // El grep del PATH de la prueba hace de grep antiguo (la pasa como opciones al de verdad) y anota lo que le llegó: con -v, los
    // grep de las marcas de docker y los filtros darían lo contrario si la variable llegara hasta ellos.
    public sealed partial class LogsRevisionDeltaTests
    {
        private const string SinVariable = "ausente";

        private (string Bin, string Registro) PrepararGrepAntiguo()
        {
            string bin = Dir("bin");
            string registro = Path.Combine(_directorio, "grep.log");
            Ejecutable(Path.Combine(bin, "grep"), $"#!/bin/sh\nprintf '%s\\n' \"${{GREP_OPTIONS-{SinVariable}}}\" >> '{registro}'\nexec /usr/bin/grep $GREP_OPTIONS \"$@\"\n");
            return (bin, registro);
        }

        private static void ExigirSinVariable(string registro)
        {
            string[] llamadas = File.ReadAllLines(registro);
            _ = llamadas.Should().NotBeEmpty().And.OnlyContain(l => l == SinVariable);
        }

        // Un PATH con solo el grep antiguo y lo demás de /usr/bin, sin rg: ssh_search usa grep.
        private async Task<(string Bin, string Registro, string Datos)> PrepararBusquedaConGrepAntiguo()
        {
            (string bin, string registro) = PrepararGrepAntiguo();
            foreach (string archivo in Directory.GetFiles("/usr/bin"))
                if (Path.GetFileName(archivo) is not ("rg" or "grep" or "egrep" or "fgrep"))
                    _ = File.CreateSymbolicLink(Path.Combine(bin, Path.GetFileName(archivo)), archivo);

            string datos = Dir("datos");
            await File.WriteAllTextAsync(Path.Combine(datos, "a.txt"), "linea que casa\nlinea distinta\n");
            return (bin, registro, datos);
        }

        [Fact]
        public async Task GrepOptions_SshSearch_SoloDevuelveLoQueCasa()
        {
            // Arrange
            (string bin, string registro, string datos) = await PrepararBusquedaConGrepAntiguo();
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PATH={bin} GREP_OPTIONS=-v");

            // Act
            string enArchivo = await Intento(() => herramientas.BuscarAsync(Destino, "casa", Path.Combine(datos, "a.txt")));
            string enDirectorio = await Intento(() => herramientas.BuscarAsync(Destino, "casa", datos));

            // Assert
            salida.WriteLine($"{enArchivo}\n{enDirectorio}");
            _ = enArchivo.Should().Contain("linea que casa").And.NotContain("linea distinta");
            _ = enDirectorio.Should().Contain("linea que casa").And.NotContain("linea distinta");
            ExigirSinVariable(registro);
        }

        [Fact]
        public async Task GrepOptions_InfoYSshSearch_DicenElMismoMotor()
        {
            // Arrange: con esta opción, inválida para el grep antiguo, sin anularla los dos dirían que no hay grep de GNU.
            (string bin, string registro, string datos) = await PrepararBusquedaConGrepAntiguo();
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PATH={bin} GREP_OPTIONS=--opcion-que-no-existe");

            // Act
            string info = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search");
            string busqueda = await Intento(() => herramientas.BuscarAsync(Destino, "casa", datos));

            // Assert: sigue siendo el grep de GNU en las dos, y la variable no llega a ningún grep.
            salida.WriteLine($"{info}\n{busqueda}");
            _ = info.Should().NotContain("recorrido con find");
            _ = busqueda.Should().Contain("linea que casa").And.Contain("[motor: grep -");
            ExigirSinVariable(registro);
        }

        [Fact]
        public async Task GrepOptions_NoCambiaLasLineasDelFiltro()
        {
            // Arrange
            (string bin, string registro) = PrepararGrepAntiguo();
            string pm2 = Dir("pm2");
            await File.WriteAllTextAsync(Path.Combine(Dir("pm2/logs"), "api-out.log"), "linea que casa\nlinea distinta\n");
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PM2_HOME={pm2} PATH={bin}:/usr/bin:/bin GREP_OPTIONS=-v");

            // Act
            string texto = await Intento(() => herramientas.LeerLogsAsync(Destino, "pm2", "api", filtro: "casa"));

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().Contain("linea que casa").And.NotContain("linea distinta");
            ExigirSinVariable(registro);
        }

        [Fact]
        public async Task GrepOptions_NoCambiaLasMarcasDeDocker_NiElFiltroDelCuerpo()
        {
            // Arrange
            (string bin, string registro) = PrepararGrepAntiguo();
            CrearElfDocker(Path.Combine(bin, "docker"));
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket} GREP_OPTIONS=-v");

            // Act
            string texto = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web", filtro: "casa"));

            // Assert: con -v las dos marcas saldrían al revés y el binario, rechazado.
            salida.WriteLine(texto);
            _ = texto.Should().NotStartWith("ERROR");
            ExigirSinVariable(registro);
        }

        [Fact]
        public async Task GrepOptions_NoLlegaALasMarcasDelSondeoDeInfo()
        {
            // Arrange
            (string bin, string registro) = PrepararGrepAntiguo();
            CrearElfDocker(Path.Combine(bin, "docker"));
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket} GREP_OPTIONS=-v");

            // Act
            string texto = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_logs");

            // Assert
            salida.WriteLine(texto);
            ExigirSinVariable(registro);
        }
    }
}

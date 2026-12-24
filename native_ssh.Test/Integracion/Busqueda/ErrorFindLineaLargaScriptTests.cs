using System.Diagnostics;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // El recorte del error de find en los scripts de ssh_find y de ssh_list_dir: una línea de hasta 1000 bytes llega entera y se
    // cita, con cualquier código de find; si se corta, es que tiene más, como dice la respuesta. Con un recorte más corto, una de
    // 999 o de 1000 se perdía y la respuesta decía que tenía más. Y un find que falla no es un directorio vacío. Con bash local y un
    // find falso en el PATH.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ErrorFindLineaLargaScriptTests : IDisposable
    {
        private readonly string _raiz = Path.Combine(Path.GetTempPath(), $"ns_find_linea_{Guid.NewGuid():N}");

        public ErrorFindLineaLargaScriptTests()
        {
            string falsos = Directory.CreateDirectory(Path.Combine(_raiz, "falsos")).FullName;
            _ = Directory.CreateDirectory(Path.Combine(_raiz, "datos"));
            string find = Path.Combine(falsos, "find");
            // NS_NOMBRES: cuántos nombres de 200 caracteres da. NS_ERROR vacío: no escribe nada en stderr. Con 137, lo mata SIGKILL.
            File.WriteAllText(find, """
                #!/bin/bash
                for ((i = 0; i < ${NS_NOMBRES:-0}; i++)); do printf './d%0199d\0' "$i"; done
                [ -z "$NS_ERROR" ] || printf '%s\n' "$NS_ERROR" >&2
                [ "$NS_CODIGO" != 137 ] || kill -KILL "$$"
                exit "$NS_CODIGO"

                """.ReplaceLineEndings("\n"));
            ArchivoEjecutable.Reinstalar(find, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose()
        {
            if (Directory.Exists(_raiz))
                Directory.Delete(_raiz, recursive: true);
        }

        [Theory]
        [InlineData(1, 999, true)]
        [InlineData(1, 1000, true)]
        [InlineData(1, 1003, false)]
        [InlineData(1, 5000, false)]
        [InlineData(2, 1000, true)]
        [InlineData(126, 1000, true)]
        [InlineData(126, 1001, false)]
        public async Task ErrorDeUnaSolaLinea_SeCitaEnteraODiceQueTieneMasDe1000Bytes(int codigo, int largo, bool isCitada)
        {
            // Arrange
            string id = HerramientasSsh.CrearIdMarca();
            string ruta = Path.Combine(_raiz, "datos");
            string linea = "p" + new string('x', largo - 2) + "f";
            ProcessStartInfo inicio = new("/usr/bin/bash", ["-c", HerramientasSsh.ConstruirComandoBusquedaNombre("f*", ruta, "-type f ", 3, 100, true, id)]) { RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.Environment["PATH"] = $"{Path.Combine(_raiz, "falsos")}:{Environment.GetEnvironmentVariable("PATH")}";
            inicio.Environment["NS_ERROR"] = linea;
            inicio.Environment["NS_CODIGO"] = $"{codigo}";

            // Act
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = await proceso.StandardOutput.ReadToEndAsync();
            _ = proceso.WaitForExit(30_000).Should().BeTrue();
            string textoErrores = await errores;
            string respuesta = string.Empty;
            Exception? error = Record.Exception(() => respuesta = HerramientasSsh.InterpretarBusquedaNombre(MarcasLecturaFalsas.QuitarFin(salida, id), id, "f*", ruta, 3, 100, true));

            // Assert
            _ = codigo == 1
                ? respuesta.Should().EndWith(isCitada ? $"\n\n{HerramientasSsh.InicioAvisoFind}: {linea}]" : $"\n\n{HerramientasSsh.InicioAvisoFind}. Su error no se cita: acaba en una línea de más de 1000 bytes.]", textoErrores)
                : error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(isCitada ? $"no se devuelve ninguna: {linea}. " : "no se devuelve ninguna: su error no se cita (acaba en una línea de más de 1000 bytes). ", textoErrores);
        }

        // ssh_list_dir, con su propio recorte: detrás de la línea van los códigos de los tres elementos de su tubería.
        [Theory]
        [InlineData(999, true)]
        [InlineData(1000, true)]
        [InlineData(1009, false)]
        [InlineData(5000, false)]
        public async Task ListDir_ErrorDeUnaSolaLinea_SeCitaEnteraODiceQueTieneMasDe1000Bytes(int largo, bool isCitada)
        {
            // Arrange
            string linea = "p" + new string('x', largo - 2) + "f";
            await using HerramientasEnBashLocal bash = new(Path.Combine(_raiz, "falsos"), entorno: [("NS_ERROR", linea), ("NS_CODIGO", "1")]);

            // Act
            string respuesta = await bash.PedirAsync(h => h.ListarDirectoriosAsync(HerramientasEnBashLocal.Destino, Path.Combine(_raiz, "datos")));

            // Assert
            _ = respuesta.Should().StartWith("No se encontraron subdirectorios").And.EndWith(isCitada ? $"\n\n{HerramientasSsh.InicioAvisoFind}: {linea}]" : $"\n\n{HerramientasSsh.InicioAvisoFind}. Su error no se cita: acaba en una línea de más de 1000 bytes.]");
        }

        // Los códigos más largos de una lista que vale: sort muere por SIGPIPE (141) porque quien la recorta no pudo leer lo que sobra
        // (un cat que sale sin leer). La línea de 1000 bytes cabe también con ellos.
        [Fact]
        public async Task ListDir_LineaDe1000BytesConSortMuertoPorSigpipe_SeCitaEntera()
        {
            // Arrange
            string cat = Path.Combine(_raiz, "falsos", "cat");
            File.WriteAllText(cat, "#!/bin/bash\nexit 1\n");
            ArchivoEjecutable.Reinstalar(cat, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string linea = "p" + new string('x', 998) + "f";
            await using HerramientasEnBashLocal bash = new(Path.Combine(_raiz, "falsos"), entorno: [("NS_NOMBRES", "600"), ("NS_ERROR", linea), ("NS_CODIGO", "1")]);

            // Act
            string respuesta = await bash.PedirAsync(h => h.ListarDirectoriosAsync(HerramientasEnBashLocal.Destino, Path.Combine(_raiz, "datos"), maxResultados: 5));

            // Assert
            _ = respuesta.Should().Contain("[Límite alcanzado: se muestran 5 ").And.EndWith($"\n\n{HerramientasSsh.InicioAvisoFind}: {linea}]");
        }

        // Un find que falla (2) o que bash no pudo ejecutar (126) o no encontró (127) no es un directorio vacío: ssh_list_dir da el
        // error con su código, y no «No se encontraron subdirectorios» con cinco dentro.
        [Theory]
        [InlineData(2)]
        [InlineData(126)]
        [InlineData(127)]
        public async Task ListDir_FindQueFallaONoSeEjecuta_ErrorYNoUnDirectorioVacio(int codigo)
        {
            // Arrange
            string ruta = Path.Combine(_raiz, "datos");
            for (int i = 1; i <= 5; i++)
                _ = Directory.CreateDirectory(Path.Combine(ruta, $"d{i}"));
            await using HerramientasEnBashLocal conElFalso = new(Path.Combine(_raiz, "falsos"), entorno: [("NS_ERROR", "find: no se pudo"), ("NS_CODIGO", $"{codigo}")]);
            await using HerramientasEnBashLocal conElDeVerdad = new();

            // Act
            string respuesta = await conElFalso.PedirAsync(Listar);
            string listado = await conElDeVerdad.PedirAsync(Listar);

            // Assert
            _ = respuesta.Should().StartWith("ERROR: ").And.Contain($"find terminó con el código {codigo}: el listado no está completo y no se devuelve.");
            _ = listado.Should().Be("d1\nd2\nd3\nd4\nd5");

            Task<string> Listar(HerramientasSsh h) => h.ListarDirectoriosAsync(HerramientasEnBashLocal.Destino, ruta);
        }

        // Un find que muere sin escribir nada (el OOM killer) no dejó ningún mensaje: el error lo dice así, y no que acabara en una
        // línea demasiado larga.
        [Fact]
        public async Task FindQueMuereCallado_ElErrorDiceQueNoHayMensaje()
        {
            // Arrange
            await using HerramientasEnBashLocal bash = new(Path.Combine(_raiz, "falsos"), entorno: [("NS_ERROR", ""), ("NS_CODIGO", "137")]);

            // Act
            string respuesta = await bash.PedirAsync(h => h.BuscarPorNombreAsync(HerramientasEnBashLocal.Destino, "f*", Path.Combine(_raiz, "datos")));

            // Assert
            _ = respuesta.Should().StartWith("ERROR: Error en búsqueda por nombre: find no terminó bien (código 137) y su lista no es fiable, así que no se devuelve ninguna: sin mensaje. ");
        }
    }
}

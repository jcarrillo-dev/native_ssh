using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Ssh;

namespace NativeSsh.Test.Integracion.Sesion
{
    public partial class SesionShellIntegracionTests
    {
        [Fact]
        public async Task Buscar_ExcluyeDirectoriosRuidososComoNodeModules()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"test_search_excl_{Guid.NewGuid():N}");
            string subNodeModules = Path.Combine(dirTemporal, "node_modules");
            string archivoRaiz = Path.Combine(dirTemporal, "archivo_raiz.js");
            string archivoOculto = Path.Combine(subNodeModules, "modulo.js");

            try
            {
                _ = Directory.CreateDirectory(subNodeModules);
                await File.WriteAllTextAsync(archivoRaiz, "const CLAVE_SECRETA = \"val1\";\n");
                await File.WriteAllTextAsync(archivoOculto, "const CLAVE_SECRETA = \"val2\";\n");

                // Act
                string res = await herramientas.BuscarAsync(sshd.Destino.Clave, "CLAVE_SECRETA", dirTemporal);

                // Assert
                _ = res.Should().Contain("archivo_raiz.js");
                _ = res.Should().NotContain("node_modules");
                _ = res.Should().NotContain("modulo.js");
            }
            finally
            {
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }

        [Fact]
        public async Task Buscar_SinCoincidencias_DevuelveMensajeInformativoSinError()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"test_search_vacio_{Guid.NewGuid():N}");
            try
            {
                _ = Directory.CreateDirectory(dirTemporal);
                string archivo = Path.Combine(dirTemporal, "archivo.txt");
                await File.WriteAllTextAsync(archivo, "hola mundo\n");

                // Act
                string res = await herramientas.BuscarAsync(sshd.Destino.Clave, "patron_inexistente_xyz_123", dirTemporal);

                // Assert
                _ = res.Should().StartWith($"No se encontraron coincidencias para el patrón: 'patron_inexistente_xyz_123' en '{dirTemporal}'.\n\n[motor: ");
            }
            finally
            {
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }

        [Fact]
        public async Task Buscar_RutaInexistente_LanzaExcepcion()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string rutaInexistente = $"/tmp/ruta_inexistente_{Guid.NewGuid():N}";

            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() =>
                herramientas.BuscarAsync(sshd.Destino.Clave, "patron", rutaInexistente))
                .Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().Contain("la ruta de búsqueda no existe");
        }

        [Fact]
        public async Task Buscar_SuperaLimite_AnexaAviso()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"test_search_limite_{Guid.NewGuid():N}");
            try
            {
                _ = Directory.CreateDirectory(dirTemporal);
                string contenido = "coincidencia 1\ncoincidencia 2\ncoincidencia 3\n";
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "archivo.txt"), contenido);

                // Act
                string res = await herramientas.BuscarAsync(sshd.Destino.Clave, "coincidencia", dirTemporal, maxResultados: 2);

                // Assert
                _ = res.Should().Contain("[Límite alcanzado: se muestran 2 coincidencias.");
                _ = res.Should().Contain("coincidencia 2");
                _ = res.Should().NotContain("coincidencia 3");
            }
            finally
            {
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }

        [Fact]
        public async Task Buscar_PatronQueIniciaConGuion_NoInterpretaComoFlagYEncuentraCoincidencias()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"test_search_guion_{Guid.NewGuid():N}");
            try
            {
                _ = Directory.CreateDirectory(dirTemporal);
                string contenido = "ejecutar --version para ver version\nconfigurar --config=prod.json ahora\n";
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "archivo.txt"), contenido);

                // Act
                string res = await herramientas.BuscarAsync(sshd.Destino.Clave, "--version", dirTemporal);

                // Assert
                _ = res.Should().Contain("ejecutar --version para ver version");
                _ = res.Should().NotContain("GNU grep");
            }
            finally
            {
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }

        [Fact]
        public async Task Buscar_MultiplesArchivos_TruncadoEnCSharpEntregaExactamenteLimiteLineas()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"test_search_truncado_{Guid.NewGuid():N}");
            try
            {
                _ = Directory.CreateDirectory(dirTemporal);
                // 3 archivos, cada uno con 3 coincidencias = 9 coincidencias en total
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "a1.txt"), "marca 1\nmarca 2\nmarca 3\n");
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "a2.txt"), "marca 4\nmarca 5\nmarca 6\n");
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "a3.txt"), "marca 7\nmarca 8\nmarca 9\n");

                // Act: pedimos límite de 4 resultados
                const int limite = 4;
                string res = await herramientas.BuscarAsync(sshd.Destino.Clave, "marca", dirTemporal, maxResultados: limite);

                // Assert
                _ = res.Should().Contain($"[Límite alcanzado: se muestran {limite} coincidencias.");
                string textoCoincidencias = res.Split("\n\n[Límite alcanzado")[0];
                string[] lineas = textoCoincidencias.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                _ = lineas.Length.Should().Be(limite);
            }
            finally
            {
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }

        [Fact]
        public async Task Buscar_RegexInvalido_LanzaExcepcionConDiagnosticoDeGrep()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"test_search_regex_invalido_{Guid.NewGuid():N}");
            try
            {
                _ = Directory.CreateDirectory(dirTemporal);
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "archivo.txt"), "texto de prueba\n");

                // Act & Assert
                NativeSshException error = (await FluentActions.Awaiting(() =>
                    herramientas.BuscarAsync(sshd.Destino.Clave, "[unclosed", dirTemporal))
                    .Should().ThrowAsync<NativeSshException>()).Which;

                _ = error.Message.Should().ContainAny("grep:", "rg:");
                _ = error.Message.Should().Contain("[unclosed");
                _ = error.Message.Should().Contain("[motor: ");
            }
            finally
            {
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }

        [Fact]
        public async Task ListarDirectorios_ExcluyeDirectoriosRuidososYDevuelveRutasRelativas()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"ns_tree_test_{Guid.NewGuid():N}");
            try
            {
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "src", "models"));
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "src", "views"));
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "node_modules", "pkg"));
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, ".git", "objects"));
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "__pycache__"));
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "src", "__pycache__"));

                // Act
                string res = await herramientas.ListarDirectoriosAsync(sshd.Destino.Clave, dirTemporal, 3, 100);

                // Assert
                _ = res.Should().Contain(".git");
                _ = res.Should().NotContain(".git/objects");
                _ = res.Should().Contain("node_modules");
                _ = res.Should().NotContain("node_modules/pkg");
                _ = res.Should().NotContain("__pycache__");
                _ = res.Should().Contain("src");
                _ = res.Should().Contain("src/models");
                _ = res.Should().Contain("src/views");
            }
            finally
            {
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }

        [Fact]
        public async Task Buscar_ConExtension_FiltraPorExtensionCorrecta()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"ns_ext_test_{Guid.NewGuid():N}");
            try
            {
                _ = Directory.CreateDirectory(dirTemporal);
                string f1 = Path.Combine(dirTemporal, "f1.py");
                string f2 = Path.Combine(dirTemporal, "f2.txt");
                await File.WriteAllTextAsync(f1, "CLAVE_MAGICA\n");
                await File.WriteAllTextAsync(f2, "CLAVE_MAGICA\n");

                // Act
                string res = await herramientas.BuscarAsync(sshd.Destino.Clave, "CLAVE_MAGICA", dirTemporal, extension: "py");

                // Assert
                _ = res.Should().Contain("f1.py");
                _ = res.Should().NotContain("f2.txt");
            }
            finally
            {
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }

        [Fact]
        public async Task BuscarPorNombre_EncuentraArchivosPorPatronGlob()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"ns_find_test_{Guid.NewGuid():N}");
            try
            {
                _ = Directory.CreateDirectory(dirTemporal);
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "node_modules"));
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "docker-compose.yml"), "version: '3'\n");
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "app.service"), "[Unit]\n");
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "node_modules", "bad.service"), "[Unit]\n");

                // Act
                string res = await herramientas.BuscarPorNombreAsync(sshd.Destino.Clave, "*.service", dirTemporal, tipo: "file");

                // Assert
                _ = res.Should().Contain("app.service");
                _ = res.Should().NotContain("bad.service");
                _ = res.Should().NotContain("docker-compose.yml");
            }
            finally
            {
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }

        [Fact]
        public async Task BuscarPorNombre_CarpetasExcluidas_LocalizaConPrintPrune()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"ns_find_prune_{Guid.NewGuid():N}");
            try
            {
                _ = Directory.CreateDirectory(dirTemporal);
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, ".git"));
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "node_modules"));
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, ".venv"));
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "__pycache__"));
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "src"));

                await File.WriteAllTextAsync(Path.Combine(dirTemporal, ".git", "config"), "test");
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "node_modules", "package.json"), "{}");
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "src", "app.cs"), "class App {}");

                // Act 1: Buscar .git como directorio debe devolver .git pero no su contenido
                string resGit = await herramientas.BuscarPorNombreAsync(sshd.Destino.Clave, ".git", dirTemporal, tipo: "dir");
                // Assert
                _ = resGit.Should().Be(".git");

                // Act 2: Buscar node_modules como directorio
                string resNodeModules = await herramientas.BuscarPorNombreAsync(sshd.Destino.Clave, "node_modules", dirTemporal, tipo: "dir");
                // Assert
                _ = resNodeModules.Should().Be("node_modules");

                // Act 3: Buscar .venv como directorio
                string resVenv = await herramientas.BuscarPorNombreAsync(sshd.Destino.Clave, ".venv", dirTemporal, tipo: "dir");
                // Assert
                _ = resVenv.Should().Be(".venv");

                // Act 4: Buscar __pycache__ como directorio
                string resPycache = await herramientas.BuscarPorNombreAsync(sshd.Destino.Clave, "__pycache__", dirTemporal, tipo: "dir");
                // Assert
                _ = resPycache.Should().Be("__pycache__");

                // Act 5: Buscar archivos normales excluyendo el contenido de carpetas podadas
                string resCs = await herramientas.BuscarPorNombreAsync(sshd.Destino.Clave, "*.cs", dirTemporal, tipo: "file");
                // Assert
                _ = resCs.Should().Be("src/app.cs");
                _ = resCs.Should().NotContain(".git");
                _ = resCs.Should().NotContain("node_modules");
            }
            finally
            {
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }

        [Fact]
        public async Task ListarDirectorios_ConIncluirArchivos_DevuelveArchivosYCarpetas()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"ns_list_dir_{Guid.NewGuid():N}");
            try
            {
                _ = Directory.CreateDirectory(dirTemporal);
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "src"));
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, ".git"));
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "node_modules"));
                _ = Directory.CreateDirectory(Path.Combine(dirTemporal, "__pycache__"));

                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "README.md"), "# Test");
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "src", "app.cs"), "class App {}");
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, ".git", "config"), "test");
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "node_modules", "dep.js"), "test");
                await File.WriteAllTextAsync(Path.Combine(dirTemporal, "__pycache__", "module.cpython-312.pyc"), "bytecode");

                // Act 1: Por defecto (solo directorios, excluyendo podados)
                string resDirs = await herramientas.ListarDirectoriosAsync(sshd.Destino.Clave, dirTemporal, incluirArchivos: false);
                // Assert
                _ = resDirs.Should().Be(".git\nnode_modules\nsrc");
                _ = resDirs.Should().NotContain(".git/config");
                _ = resDirs.Should().NotContain("node_modules/dep.js");
                _ = resDirs.Should().NotContain("__pycache__");
                _ = resDirs.Should().NotContain("README.md");

                // Act 2: Con incluirArchivos = true
                string resTodos = await herramientas.ListarDirectoriosAsync(sshd.Destino.Clave, dirTemporal, incluirArchivos: true);
                // Assert
                _ = resTodos.Should().Be(".git/\nnode_modules/\nREADME.md\nsrc/\nsrc/app.cs");
                _ = resTodos.Should().Contain(".git");
                _ = resTodos.Should().Contain("node_modules");
                _ = resTodos.Should().Contain("README.md");
                _ = resTodos.Should().Contain("src");
                _ = resTodos.Should().Contain("src/app.cs");
                _ = resTodos.Should().NotContain(".git/config");
                _ = resTodos.Should().NotContain("node_modules/dep.js");
                _ = resTodos.Should().NotContain("__pycache__");
            }
            finally
            {
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }
    }
}

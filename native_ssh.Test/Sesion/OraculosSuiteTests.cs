using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Ssh;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace NativeSsh.Test.Sesion
{
    // Oráculos cerrados de la suite: configurar solo uno de GrabadorEnv/GrabadorBash falla en vez de abrir el shell con las
    // rutas reales y pasar en falso; LineaMasLarga mide la ruta real de bash antes de sustituirla por el grabador; y las
    // violaciones huérfanas de GuardianGramaticaPty hacen fallar el cierre del ensamblado.
    [Collection(ColeccionEntornoProceso.Nombre)]
    public sealed class OraculosSuiteTests
    {
        private sealed class SumideroMensajes : LongLivedMarshalByRefObject, IMessageSink
        {
            public List<IMessageSinkMessage> Mensajes { get; } = [];

            public bool OnMessage(IMessageSinkMessage message)
            {
                Mensajes.Add(message);
                return true;
            }
        }

        private sealed class OpcionesEjecucionVacias : LongLivedMarshalByRefObject, ITestFrameworkExecutionOptions
        {
            public TValue? GetValue<TValue>(string name) => default;

            public void SetValue<TValue>(string name, TValue value)
            {
            }
        }

        private sealed class FabricaConBashMedido(IFabricaConexion interna, string bashMedido) : IFabricaConexion
        {
            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new ConexionConBashMedido(await interna.ConectarAsync(destino, cancellationToken), bashMedido);
        }

        private sealed class ConexionConBashMedido(IConexionSsh interna, string bashMedido) : IConexionSsh
        {
            public bool IsConectada => interna.IsConectada;
            public IPAddress? DireccionRemota => interna.DireccionRemota;
            public bool IsServidorWindows => interna.IsServidorWindows;
            public string? HuellaHost => interna.HuellaHost;
            public string? DescripcionSsh => interna.DescripcionSsh;

            public ICanalShell AbrirShell(bool isSinPerfil) => new CanalConBashMedido(interna.AbrirShell(isSinPerfil), bashMedido);

            public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);

            public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

            public ICanalSftp AbrirSftp() => interna.AbrirSftp();

            public void Dispose() => interna.Dispose();
        }

        private sealed class CanalConBashMedido(ICanalShell interno, string bashMedido) : ICanalShell
        {
            private readonly Queue<byte> _pendientes = new();
            private readonly byte[] _temporal = new byte[65536];

            public int Leer(Span<byte> destino)
            {
                if (_pendientes.Count == 0)
                {
                    int leidos = interno.Leer(_temporal);
                    if (leidos <= 0)
                        return leidos;

                    string texto = Encoding.UTF8.GetString(_temporal.AsSpan(0, leidos));
                    if (texto.Contains("__NSE_", StringComparison.Ordinal))
                        texto = texto.Replace("\n/usr/bin/bash\n", $"\n{bashMedido}\n", StringComparison.Ordinal);
                    foreach (byte b in Encoding.UTF8.GetBytes(texto))
                        _pendientes.Enqueue(b);
                }

                int escritos = 0;
                while (escritos < destino.Length && _pendientes.Count > 0)
                    destino[escritos++] = _pendientes.Dequeue();
                return escritos;
            }

            public void Escribir(ReadOnlySpan<byte> datos) => interno.Escribir(datos);

            public void Dispose() => interno.Dispose();
        }

        [SupportedOSPlatform("linux")]
        [Theory]
        [Trait("Categoria", "SoloLinux")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task UnSoloGrabadorConfigurado_FallaCerradoEnComprobarYAlAbrirShell(bool isSoloEnv)
        {
            // Arrange
            string dirStubs = ArnesProgramas.NuevoDirectorio();
            ProgramasPrueba programas = ArnesProgramas.Para(dirStubs);
            if (isSoloEnv)
                programas.GrabadorEnv = Path.Combine(dirStubs, "env");
            else
                programas.GrabadorBash = Path.Combine(dirStubs, "bash");

            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", ProgramasPrueba = programas };
            RutasShell rutas = new("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", "500:5", Path.Combine(dirStubs, "sudo"), "ana");

            // Act
            string? rechazoDirecto = ArnesProgramas.Comprobar(opciones, rutas);
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("ok\n", 0));
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            ResultadoComando resultado = await herramientas.EjecutarAsync("servidor", "echo NO_CORRE", 10, 10).ComoComando();

            // Assert
            _ = rechazoDirecto.Should().NotBeNull().And.Contain("Arnés de pruebas cerrado");
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = resultado.Aviso.Should().Contain("Arnés de pruebas cerrado");
        }

        [SupportedOSPlatform("linux")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task LineaMasLarga_ConBashRealDemasiadoLargoYGrabadoresCortos_RechazaPorLaRutaRealMedida()
        {
            // Arrange
            string bashLargo = "/" + string.Join('/', Enumerable.Range(0, 38).Select(i => $"d{i:D2}xxxxx")) + "/bin/bash";
            string dirStubs = ArnesProgramas.NuevoDirectorio();
            ProgramasPrueba programas = ArnesProgramas.Para(dirStubs);
            programas.GrabadorEnv = "/usr/bin/env";
            programas.GrabadorBash = "/usr/bin/bash";
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", ProgramasPrueba = programas };
            IFabricaConexion fabrica = new FabricaConBashMedido(new FabricaFalsa(_ => new RespuestaFalsa("ok\n", 0), tamanoTrozo: 65536), bashLargo);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            // Act
            ResultadoComando resultado = await herramientas.EjecutarAsync("servidor", "true", 10, 10).ComoComando();

            // Assert
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = resultado.Aviso.Should().Contain("el bash de la sesión está en una ruta demasiado larga").And.Contain("d00xxxxx");
        }

        // La raíz de los stubs y de los grabadores no depende de la longitud de TMPDIR (sus rutas van en cada línea del
        // protocolo): en /tmp, con un nombre corto, sea cual sea el temporal de las pruebas.
        [SupportedOSPlatform("linux")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void RaizDeLosStubs_EnTmpConUnNombreCorto_SeaCualSeaElTemporal()
        {
            // Act
            string raiz = ArnesProgramas.Raiz;

            // Assert
            _ = Path.GetDirectoryName(raiz).Should().Be("/tmp");
            _ = raiz.Length.Should().BeLessThanOrEqualTo(32, $"la raíz no crece con TMPDIR ({Path.GetTempPath()})");
            _ = File.GetUnixFileMode(raiz).Should().HaveFlag(UnixFileMode.OtherExecute, "la cuenta de pruebas tiene que poder atravesarla");
        }

        [SupportedOSPlatform("linux")]
        [Theory]
        [Trait("Categoria", "SoloLinux")]
        [InlineData("g", false)]
        [InlineData("gs", false)]
        [InlineData("mx", true)]
        public void NuevoDirectorioGrabador_CreaDirectorio755BajoRaizYCabeEnLineaMasLarga(string prefijo, bool isConSubdirectorioCelda)
        {
            // Arrange
            string directorio = ArnesProgramas.NuevoDirectorioGrabador(prefijo);
            try
            {
                string carpetaGrabadores = isConSubdirectorioCelda ? Path.Combine(directorio, "abcdef") : directorio;
                string dirStubs = ArnesProgramas.NuevoDirectorio();
                RutasShell rutas = new(Path.Combine(carpetaGrabadores, "bash"), Path.Combine(carpetaGrabadores, "env"), "/usr/bin/base64", "/usr/bin/stty", "500:5", Path.Combine(dirStubs, "sudo"), "ana");
                IdentidadShell identidad = new(4242, 4200, IdentidadShell.NuevoTestigo());

                // Act
                UnixFileMode modo = File.GetUnixFileMode(directorio);
                int lineaMasLarga = ConstructorComando.LineaMasLarga(rutas, identidad);

                // Assert
                _ = Path.GetDirectoryName(directorio).Should().Be(ArnesProgramas.Raiz);
                _ = Path.GetFileName(directorio).Should().StartWith(prefijo + "_");
                _ = modo.Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                _ = lineaMasLarga.Should().BeLessThanOrEqualTo(ConstructorComando.MaxBytesLineaTerminal, $"los grabadores en '{carpetaGrabadores}' deben caber en una línea del terminal");
            }
            finally
            {
                Directory.Delete(directorio, recursive: true);
            }
        }

        [Fact]
        public async Task GuardianGramaticaPty_ConViolacionHuerfana_EmiteFalloAlCerrarElEnsamblado()
        {
            // Arrange
            SumideroMensajes diagnostico = new();
            SumideroMensajes ejecucion = new();
            TestAssembly ensamblado = new(Reflector.Wrap(typeof(OraculosSuiteTests).Assembly));
            ITestFrameworkExecutionOptions opcionesEjecucion = new OpcionesEjecucionVacias();
            ConcurrentQueue<GramaticaPty.Violacion> huerfanas = new();
            huerfanas.Enqueue(new GramaticaPty.Violacion("Comando", "sitio_huerfano_p6", "regla_huerfana_p6", "fragmento_p6"));

            // Act
            using MarcoConGuardianPty.EjecutorEnsamblado corredor = new(ensamblado, [], diagnostico, ejecucion, opcionesEjecucion, huerfanas, isVolcarArchivo: false, restosSubidas: static () => null);
            _ = await corredor.RunAsync();

            // Assert
            ITestAssemblyCleanupFailure fallo = ejecucion.Mensajes.OfType<ITestAssemblyCleanupFailure>().Should().ContainSingle().Subject;
            _ = string.Join("\n", fallo.Messages).Should().Contain("sitio_huerfano_p6").And.Contain("regla_huerfana_p6");
        }

        // Lo que quede en el directorio de subidas es un fallo del cierre del ensamblado, uno solo y con su texto; sin restos
        // ni violaciones huérfanas, ninguno. El ejecutor anidado recibe lo que «queda» (no mira el directorio de la cuenta).
        [Theory]
        [InlineData("Las pruebas dejaron 1 temporal(es) de subida: resto_de_prueba.parcial")]
        [InlineData(null)]
        public async Task GuardianSubidas_SegunLoQueQuedeEnElDirectorioDeSubidas_EmiteUnFalloAlCerrarElEnsambladoONinguno(string? restos)
        {
            // Arrange
            SumideroMensajes diagnostico = new();
            SumideroMensajes ejecucion = new();
            TestAssembly ensamblado = new(Reflector.Wrap(typeof(OraculosSuiteTests).Assembly));
            ITestFrameworkExecutionOptions opcionesEjecucion = new OpcionesEjecucionVacias();

            // Act
            using MarcoConGuardianPty.EjecutorEnsamblado corredor = new(ensamblado, [], diagnostico, ejecucion, opcionesEjecucion, huerfanas: new ConcurrentQueue<GramaticaPty.Violacion>(), isVolcarArchivo: false, restosSubidas: () => restos);
            _ = await corredor.RunAsync();

            // Assert
            IEnumerable<ITestAssemblyCleanupFailure> fallos = ejecucion.Mensajes.OfType<ITestAssemblyCleanupFailure>();
            if (restos is null)
                _ = fallos.Should().BeEmpty();
            else
                _ = string.Join("\n", fallos.Should().ContainSingle().Subject.Messages).Should().Contain(restos);
        }

        [ModuleInitializer]
        [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "Siembra opcional de una violación huérfana previa al arranque del marco cuando la subejecución de prueba la pide por variable de entorno.")]
        internal static void SembrarHuerfanaDePrueba()
        {
            if (Environment.GetEnvironmentVariable("NATIVE_SSH_SEMBRAR_HUERFANA_PRUEBA") is { Length: > 0 } etiqueta)
                GuardianGramaticaPty.Huerfanas.Enqueue(new GramaticaPty.Violacion("Comando", $"sitio_real_{etiqueta}", $"regla_real_{etiqueta}", "fragmento_real"));
        }

        private static string ResolverEjecutableDotnet()
        {
            if (Environment.ProcessPath is { Length: > 0 } actual && Path.GetFileNameWithoutExtension(actual).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                return actual;
            string nombre = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
            return Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } raiz && File.Exists(Path.Combine(raiz, nombre))
                ? Path.Combine(raiz, nombre)
                : nombre;
        }

        [Fact]
        public async Task GuardianGramaticaPty_ConViolacionSembradaAntes_LaSuiteConLaPruebaDeHuerfanasSaleConError()
        {
            // Arrange
            ProcessStartInfo inicio = new(
                ResolverEjecutableDotnet(),
                ["vstest", typeof(OraculosSuiteTests).Assembly.Location, "/Tests:NativeSsh.Test.Sesion.OraculosSuiteTests.GuardianGramaticaPty_ConViolacionHuerfana_EmiteFalloAlCerrarElEnsamblado", "/logger:console;verbosity=normal"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            inicio.Environment["NATIVE_SSH_SEMBRAR_HUERFANA_PRUEBA"] = "previa";
            _ = inicio.Environment.Remove("NATIVE_SSH_GUARDIAN_PTY");

            // Act
            using Process proceso = Process.Start(inicio)!;
            Task<string> tareaStdout = proceso.StandardOutput.ReadToEndAsync();
            Task<string> tareaStderr = proceso.StandardError.ReadToEndAsync();
            await proceso.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            string salidaCompleta = $"{await tareaStdout}\n{await tareaStderr}";

            // Assert
            _ = proceso.ExitCode.Should().NotBe(0, "una violación huérfana previa no debe perderse al ejecutar la prueba del propio guardián");
            _ = salidaCompleta.Should().Contain("Cleanup Failure").And.Contain("sitio_real_previa").And.Contain("regla_real_previa");
        }

        [Fact]
        public async Task GuardianGramaticaPty_PruebaDeHuerfanas_NoReescribeArchivoGuardianAMitadDeSuite()
        {
            // Arrange
            string rutaArchivo = Path.Combine(Path.GetTempPath(), $"ns_guardian_pty_{Guid.NewGuid():N}.txt");
            const string Centinela = "CENTINELA_GUARDIAN_EN_CURSO\n";
            await File.WriteAllTextAsync(rutaArchivo, Centinela);
            string? valorPrevio = Environment.GetEnvironmentVariable("NATIVE_SSH_GUARDIAN_PTY");
            Environment.SetEnvironmentVariable("NATIVE_SSH_GUARDIAN_PTY", rutaArchivo);
            try
            {
                // Act
                await GuardianGramaticaPty_ConViolacionHuerfana_EmiteFalloAlCerrarElEnsamblado();
                string contenidoTrasPrueba = await File.ReadAllTextAsync(rutaArchivo);

                // Assert
                _ = contenidoTrasPrueba.Should().Be(Centinela, "el ejecutor anidado de la prueba no debe pisar NATIVE_SSH_GUARDIAN_PTY a mitad de suite");
            }
            finally
            {
                Environment.SetEnvironmentVariable("NATIVE_SSH_GUARDIAN_PTY", valorPrevio);
                if (File.Exists(rutaArchivo))
                    File.Delete(rutaArchivo);
            }
        }
    }
}

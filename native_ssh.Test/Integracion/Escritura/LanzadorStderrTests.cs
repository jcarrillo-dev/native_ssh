using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Escritura
{
    // Lo que escriben por su stderr el env y el bash de los procesos limpios antes de llegar al script (el cargador dinámico
    // con un LD_PRELOAD que no carga, el 'shell-init' de bash con el shell en un directorio borrado) no es del script: no
    // llega al error de una herramienta ni a la respuesta de un guardarSalida. Lo que el script dice por su stderr sí llega,
    // también con el stderr del shell de la sesión cerrado o redirigido por un comando anterior (el script lo manda a su
    // salida, que es el terminal). Con sshd propio (bash real).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class LanzadorStderrTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string YaExiste = "Error: el archivo ya existe";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_stderr_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private HerramientasSsh Herramientas()
        {
            _sshd = new SshdPropio(string.Empty);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { PrefijoGuardado = Path.Combine(_directorio, "native_ssh") };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones) { TimeoutForzado = TimeSpan.FromSeconds(30) };
        }

        private string Destino => _sshd!.Sshd.Destino.Clave;

        // estado: lo que un comando anterior deja en el shell de la sesión. ruido: lo que env o bash escriben entonces por su
        // stderr al arrancar.
        [Theory]
        [InlineData("export LD_PRELOAD=/no/existe/ns_lib.so", "ld.so")]
        [InlineData("mkdir «d» && cd «d» && rmdir «d»", "shell-init")]
        public async Task EnvOBashHablanAlArrancar_NoLlegaAlErrorDeLaHerramientaNiAGuardarSalida(string estado, string ruido)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string existente = Path.Combine(_directorio, "existente.txt");
            await File.WriteAllTextAsync(existente, "x=VIEJO\n");
            ResultadoComando previo = await h.EjecutarAsync(Destino, estado.Replace("«d»", Path.Combine(_directorio, "borrado"), StringComparison.Ordinal), 20, 20).ComoComando();
            _ = previo.Estado.Should().Be(EstadoPeticionEnum.Completado, previo.Aviso);

            // Act
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, existente, "otro\n"));
            Exception? reemplazo = await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync(Destino, existente, "NO_ESTA", "NUEVO"));
            ResultadoComando guardado = await h.EjecutarAsync(Destino, "builtin echo hola", esperarSegundos: 20, guardarSalida: true).ComoComando();
            ResultadoEscritura escrito = await h.EscribirArchivoAsync(Destino, Path.Combine(_directorio, "nuevo.txt"), "nuevo\n");

            // Assert
            salida.WriteLine($"escritura: {escritura?.Message}\nreemplazo: {reemplazo?.Message}\nguardado: {guardado.Estado} '{guardado.Salida}' '{guardado.Aviso}'");
            _ = escritura.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(YaExiste).And.NotContain(ruido);
            _ = reemplazo.Should().BeOfType<NativeSshException>().Which.Message.Should().NotContain(ruido);
            _ = guardado.Estado.Should().Be(EstadoPeticionEnum.Completado, guardado.Aviso);
            _ = $"{guardado.Salida}{guardado.Aviso}".Should().NotContain(ruido);
            _ = guardado.Archivo.Should().NotBeNull();
            _ = (escrito.Bytes, await File.ReadAllTextAsync(Path.Combine(_directorio, "nuevo.txt"))).Should().Be((6, "nuevo\n"));
            _ = (await File.ReadAllTextAsync(existente)).Should().Be("x=VIEJO\n");
        }

        // El stderr del shell de la sesión, cerrado o a /dev/null por un comando anterior: el error del script llega igual (antes
        // se perdía su texto), las herramientas siguen funcionando (una forma que duplicara el descriptor 2 de la sesión no
        // arrancaría con él cerrado: medido) y guardarSalida guarda.
        [Theory]
        [InlineData("exec 2>&-")]
        [InlineData("exec 2>/dev/null")]
        public async Task StderrDeLaSesionCerradoORedirigido_ElErrorDelScriptLlegaYLasHerramientasVan(string estado)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string existente = Path.Combine(_directorio, "existente.txt");
            await File.WriteAllTextAsync(existente, "x=VIEJO\n");
            ResultadoComando previo = await h.EjecutarAsync(Destino, estado, 20, 20).ComoComando();
            _ = previo.Estado.Should().Be(EstadoPeticionEnum.Completado, previo.Aviso);

            // Act
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, existente, "otro\n"));
            ResultadoEscritura escrito = await h.EscribirArchivoAsync(Destino, Path.Combine(_directorio, "nuevo.txt"), "nuevo\n");
            ResultadoEscritura reemplazado = await h.ReemplazarContenidoArchivoAsync(Destino, existente, "VIEJO", "NUEVO");
            ResultadoComando guardado = await h.EjecutarAsync(Destino, "builtin echo hola", esperarSegundos: 20, guardarSalida: true).ComoComando();

            // Assert
            salida.WriteLine($"escritura: {escritura?.Message}\nguardado: {guardado.Estado} '{guardado.Salida}' '{guardado.Aviso}'");
            _ = escritura.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(YaExiste);
            _ = (escrito.Bytes, reemplazado.Reemplazos).Should().Be((6, 1));
            _ = (await File.ReadAllTextAsync(existente)).Should().Be("x=NUEVO\n");
            _ = (guardado.Estado, guardado.Salida).Should().Be((EstadoPeticionEnum.Completado, "hola\n"), guardado.Aviso);
            _ = guardado.Archivo.Should().NotBeNull();
        }

        // guardarSalida que no puede preparar su archivo (el directorio base, ocupado por un archivo), con el stderr de la
        // sesión cerrado: el motivo viaja en una marca que la preparación da por su stderr, y llega igual (antes se perdía con
        // el descriptor: la respuesta no decía por qué no se ejecutó).
        [Fact]
        public async Task StderrDeLaSesionCerrado_GuardarSalidaQueNoSePrepara_DiceElMotivo()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string testigo = Path.Combine(_directorio, "ejecutado");
            await File.WriteAllTextAsync($"{Path.Combine(_directorio, "native_ssh")}-{Environment.UserName}", "ocupado");
            ResultadoComando previo = await h.EjecutarAsync(Destino, "exec 2>&-", 20, 20).ComoComando();
            _ = previo.Estado.Should().Be(EstadoPeticionEnum.Completado, previo.Aviso);

            // Act
            ResultadoComando guardado = await h.EjecutarAsync(Destino, $"touch '{testigo}'", esperarSegundos: 20, guardarSalida: true).ComoComando();

            // Assert
            salida.WriteLine($"guardado: {guardado.Estado} '{guardado.Salida}' '{guardado.Aviso}'");
            _ = guardado.Estado.Should().Be(EstadoPeticionEnum.Error, guardado.Aviso);
            _ = guardado.Aviso.Should().Contain("ya existe y no es un directorio propio con permisos 700");
            _ = File.Exists(testigo).Should().BeFalse("sin archivo donde guardar, el comando no se ejecuta");
        }

        // Un LD_PRELOAD que no carga, exportado por el perfil (una biblioteca desinstalada que el perfil sigue precargando), y un
        // directorio propio en el PATH del perfil. La captura de la apertura corre en el bash de la sesión, con ese entorno, y
        // escribe su base64 en el terminal: el error del cargador dinámico de base64 y de tr, que sale por el mismo terminal,
        // caía entre sus marcadores y la conexión se quedaba sin directorio de partida (ssh_exec sin ssh_set_cwd, '~' y las
        // rutas relativas fallaban, también tras ssh_disconnect) y los canales exec y los procesos limpios, sin el PATH del
        // login (ssh_search usaba el grep del PATH de sshd aunque el del perfil tuviera rg). El perfil AÑADE su biblioteca a la
        // que ya precarga el sshd de pruebas (la que da a la cuenta el home de pruebas): sin aquella, '~usuario' sería el home
        // real. Por eso el directorio de partida se comprueba antes de escribir nada por una ruta relativa.
        [Fact]
        public async Task PerfilConLdPreloadQueNoCarga_LaConexionTieneSuDirectorioDePartidaYElPathDelLogin()
        {
            // Arrange
            _ = File.Exists("/usr/bin/rg").Should().BeTrue("el rg del perfil pasa la búsqueda al rg del sistema");
            HerramientasSsh h = Herramientas();
            string home = _sshd!.Sshd.HomePruebas;
            _ = home.Should().StartWith(Path.GetTempPath(), "el perfil va en el home de pruebas, nunca en el real");
            string bin = Directory.CreateDirectory(Path.Combine(_directorio, "bin")).FullName;
            string rgCorrio = Path.Combine(_directorio, "rg_corrio");
            string wcCorrio = Path.Combine(_directorio, "wc_corrio");
            foreach ((string nombre, string testigo) in new[] { ("rg", rgCorrio), ("wc", wcCorrio) })
            {
                string programa = Path.Combine(bin, nombre);
                File.WriteAllText(programa, $"#!/bin/sh\nprintf '{nombre}\\n' >> '{testigo}'\nexec /usr/bin/{nombre} \"$@\"\n");
                ArchivoEjecutable.Reinstalar(programa, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            File.WriteAllText(Path.Combine(home, ".bash_profile"), $"export LD_PRELOAD=\"${{LD_PRELOAD:+$LD_PRELOAD:}}/no/existe/ns_lib.so\"\nexport PATH=\"{bin}:$PATH\"\n");
            string pajar = Path.Combine(_directorio, "pajar.txt");
            await File.WriteAllTextAsync(pajar, "uno\naguja_ld\ndos\n");

            // Act
            ResultadoComando partida = await h.EjecutarAsync(Destino, "builtin pwd -P; case $LD_PRELOAD in */no/existe/ns_lib.so) builtin echo PERFIL_LD;; esac", 20, 20).ComoComando();
            salida.WriteLine($"partida: {partida.Estado} '{partida.Salida}' '{partida.Aviso}'");
            _ = (partida.Estado, partida.Salida).Should().Be((EstadoPeticionEnum.Completado, $"{home}\nPERFIL_LD\n"), "el directorio de partida es el home de pruebas y la sesión tiene el LD_PRELOAD del perfil: " + partida.Aviso);
            ResultadoMetadatos casa = await h.ConsultarMetadatosAsync(Destino, "~");
            ResultadoEscritura relativa = await h.EscribirArchivoAsync(Destino, "rel_ld.txt", "R\n");
            ResultadoEscritura sobrescrita = await h.EscribirArchivoAsync(Destino, "rel_ld.txt", "RR\n", overwrite: true);
            string busqueda = await h.BuscarAsync(Destino, "aguja_ld", pajar);

            // Assert
            salida.WriteLine($"stat ~: {casa}\nrelativa: {relativa.Mensaje}\nsobrescrita: {sobrescrita.Mensaje}\nbusqueda: {busqueda}");
            _ = (casa.Ruta, casa.Existe, casa.Tipo).Should().Be((home, true, "directorio"));
            _ = (relativa.Bytes, sobrescrita.Bytes, await File.ReadAllTextAsync(Path.Combine(home, "rel_ld.txt"))).Should().Be((2, 3, "RR\n"));
            _ = busqueda.Should().Contain($"{pajar}:2:aguja_ld").And.Contain("[motor: rg]");
            _ = File.Exists(rgCorrio).Should().BeTrue("el canal exec de ssh_search busca rg con el PATH del login");
            _ = File.Exists(wcCorrio).Should().BeTrue("el proceso limpio de ssh_write_file, al sobrescribir, cuenta con el wc del PATH del login");
            _ = $"{partida.Aviso}{relativa.Mensaje}{sobrescrita.Mensaje}{busqueda}{casa.Mensaje}{casa.Error}".Should().NotContain("ld.so");
        }
    }
}

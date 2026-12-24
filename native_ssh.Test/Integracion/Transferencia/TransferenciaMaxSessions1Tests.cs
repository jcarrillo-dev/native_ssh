using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // ssh_upload_file y ssh_download_file contra un sshd con MaxSessions 1 (sin sftp: la vía exec, como las demás pruebas de
    // MaxSessions). Con el shell de ssh_exec abierto, el shell ocupa la única sesión de la conexión y la transferencia no
    // tiene canal: falla sin tocar el destino, y el error dice lo que ocupa la sesión, que reintentar no sirve y la receta
    // medida (ssh_reset_shell y repetirla antes de volver a usar ssh_exec), con lo que se pierde en negrita. Sin el shell (una
    // conexión nueva) va por la única sesión y termina. La receta, de principio a fin.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class TransferenciaMaxSessions1Tests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const int Trozo = 64 * 1024;

        // Lo que se pierde con ssh_reset_shell, medido (el estado del shell: variables, funciones y alias; lo que corre en él y las
        // salidas de guardarSalida; no la conexión ni el directorio de ssh_set_cwd), en negrita para que no se pase por alto.
        private const string FraseLoQueSePierde = "**ssh_reset_shell cierra el shell: se pierde el estado actual del shell (sus variables, funciones y alias), lo que corre en él y las salidas de guardarSalida; la conexión y el directorio de ssh_set_cwd se conservan**";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_max1_{Guid.NewGuid():N}")).FullName;
        private readonly SshdPropio _sshd = new("MaxSessions 1");
        private GestorSesiones? _gestor;
        private readonly byte[] _datos = Aleatorio((3 * Trozo) + 5);

        public Task InitializeAsync()
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with
            {
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns"),
                TamanoTrozoTransferencia = Trozo,
                CanalesTransferencia = 3,
                PrefijoGuardado = Path.Combine(_directorio, "guardado", "native_ssh")
            };
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "guardado"));
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "remoto"));
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            Bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            Bandeja.Asegurar();
            H = new HerramientasSsh(_gestor, opciones);
            File.WriteAllBytes(Path.Combine(Bandeja.Envio, "s.bin"), _datos);
            File.WriteAllBytes(Remoto("b.bin"), _datos);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
            _sshd.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        private string Destino => _sshd.Sshd.Destino.Clave;
        private HerramientasSsh H { get; set; } = null!;
        private BandejaLocal Bandeja { get; set; } = null!;

        // La respuesta de la herramienta, o el error con que responde.
        private sealed record Respuesta(ResultadoComando? Resultado, string? Error);
        private string Remoto(string nombre) => Path.Combine(_directorio, "remoto", nombre);

        private static byte[] Aleatorio(int bytes)
        {
            byte[] datos = new byte[bytes];
            Random.Shared.NextBytes(datos);
            return datos;
        }

        // La respuesta, o el error con que responde la herramienta (una transferencia que falla dentro de esperarSegundos
        // responde con él).
        private async Task<Respuesta> ResponderAsync(Task<ResultadoComando> llamada)
        {
            try
            {
                ResultadoComando resultado = await llamada;
                salida.WriteLine($"respuesta {resultado.Estado}: {resultado.Salida}");
                return new Respuesta(resultado, null);
            }
            catch (NativeSshException ex)
            {
                salida.WriteLine($"error: {ex.Message}");
                return new Respuesta(null, ex.Message);
            }
        }

        private Task<Respuesta> SubirAsync(string ruta) =>
            ResponderAsync(H.SubirArchivoAsync(Destino, "s.bin", ruta, overwrite: true, esperarSegundos: 120).ComoComando());

        private Task<Respuesta> BajarAsync(string ruta, string nombreLocal) =>
            ResponderAsync(H.BajarArchivoAsync(Destino, ruta, nombreLocal, overwrite: true, esperarSegundos: 120).ComoComando());

        private async Task AbrirElShellAsync()
        {
            ResultadoComando shell = await H.EjecutarAsync(Destino, "echo shell", esperarSegundos: 30).ComoComando();
            _ = shell.Estado.Should().Be(EstadoPeticionEnum.Completado);
        }

        private static void ComprobarRechazoPorElShell(Respuesta r, bool isSubida)
        {
            _ = r.Resultado.Should().BeNull("sin canal no hay transferencia");
            _ = r.Error.Should().Contain("el shell de ssh_exec (1 sesión").And.Contain("MaxSessions 1").And.Contain("reintentar no sirve")
                .And.Contain("ssh_reset_shell").And.Contain("antes de volver a usar ssh_exec").And.Contain("Si hay comandos esperando en la cola del shell, el primero lo volvería a abrir: usa vaciarCola=true, que los quita sin ejecutarlos.").And.NotContain("córtalos antes con ssh_cancel").And.Contain(FraseLoQueSePierde)
                .And.NotContain("reintenta en unos segundos").And.NotContain("reintenta cuando terminen").And.NotContain("con ssh_exec en el shell")
                .And.NotContain("lanza las lecturas");
            _ = isSubida
                ? r.Error.Should().Contain("Esta llamada no ha creado nada en el servidor").And.NotContain("No se pudo comprobar si la preparación")
                : r.Error.Should().Contain("No queda nada a medias en la bandeja.");
        }

        [Fact]
        public async Task Subida_ConElShellAbierto_FallaSinTocarElDestino_YDiceLaReceta()
        {
            // Arrange
            await AbrirElShellAsync();

            // Act
            Respuesta r = await SubirAsync(Remoto("s.bin"));

            // Assert
            ComprobarRechazoPorElShell(r, isSubida: true);
            _ = File.Exists(Remoto("s.bin")).Should().BeFalse();
        }

        [Fact]
        public async Task Bajada_ConElShellAbierto_FallaSinTocarElDestino_YDiceLaReceta()
        {
            // Arrange
            await AbrirElShellAsync();

            // Act
            Respuesta r = await BajarAsync(Remoto("b.bin"), "b.bin");

            // Assert
            ComprobarRechazoPorElShell(r, isSubida: false);
            _ = File.Exists(Path.Combine(Bandeja.Recepcion, "b.bin")).Should().BeFalse();
            _ = Directory.GetFiles(Bandeja.ParcialesRecepcion).Should().BeEmpty();
        }

        // Sin el shell, la transferencia va por la única sesión y termina. La respuesta no dice un número de canales: native_ssh
        // no sabe cuántos tuvo el servidor a la vez (con carga, los trabajadores se turnan la sesión y antes decía 2 o 3).
        [Fact]
        public async Task Subida_SinElShellAbierto_TerminaSinDecirUnNumeroDeCanales()
        {
            // Act
            Respuesta r = await SubirAsync(Remoto("s.bin"));

            // Assert
            _ = r.Error.Should().BeNull();
            _ = r.Resultado!.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Resultado.Salida);
            _ = r.Resultado.Salida.Should().Contain("Vía exec").And.NotContain("canal(es)");
            _ = File.ReadAllBytes(Remoto("s.bin")).Should().Equal(_datos);
        }

        [Fact]
        public async Task Bajada_SinElShellAbierto_TerminaSinDecirUnNumeroDeCanales()
        {
            // Act
            Respuesta r = await BajarAsync(Remoto("b.bin"), "b.bin");

            // Assert
            _ = r.Error.Should().BeNull();
            _ = r.Resultado!.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Resultado.Salida);
            _ = r.Resultado.Salida.Should().Contain("Vía exec").And.NotContain("canal(es)");
            _ = File.ReadAllBytes(Path.Combine(Bandeja.Recepcion, "b.bin")).Should().Equal(_datos);
        }

        // La receta del error, de principio a fin: el shell abierto, la transferencia rechazada, ssh_reset_shell y la misma
        // transferencia, que ahora termina. La subida vuelve a abrir el shell al colocar.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Receta_SshResetShellYRepetir_LaTransferenciaTermina(bool isSubida)
        {
            // Arrange
            await AbrirElShellAsync();
            Respuesta rechazada = isSubida ? await SubirAsync(Remoto("s.bin")) : await BajarAsync(Remoto("b.bin"), "b.bin");

            // Act
            ResultadoAccion reinicio = H.ReiniciarShell(Destino);
            Respuesta repetida = isSubida ? await SubirAsync(Remoto("s.bin")) : await BajarAsync(Remoto("b.bin"), "b.bin");

            // Assert
            ComprobarRechazoPorElShell(rechazada, isSubida);
            _ = reinicio.IsHecho.Should().BeTrue();
            _ = repetida.Error.Should().BeNull();
            _ = repetida.Resultado!.Estado.Should().Be(EstadoPeticionEnum.Completado, repetida.Resultado.Salida);
            _ = File.ReadAllBytes(isSubida ? Remoto("s.bin") : Path.Combine(Bandeja.Recepcion, "b.bin")).Should().Equal(_datos);
        }

        // La receta con una salida de guardarSalida en la sesión: ssh_reset_shell la borra por un canal exec, que necesita la
        // única sesión, y la transferencia repetida justo después también. Las dos tienen que terminar: la transferencia, y el
        // directorio de la salida, borrado.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Receta_ConUnaSalidaDeGuardarSalida_LaTransferenciaYElBorradoTerminan(bool isSubida)
        {
            // Arrange
            ResultadoComando guardado = await H.EjecutarAsync(Destino, "echo hola", esperarSegundos: 30, guardarSalida: true).ComoComando();
            string directorio = Path.GetDirectoryName(guardado.Archivo!)!;
            Respuesta rechazada = isSubida ? await SubirAsync(Remoto("s.bin")) : await BajarAsync(Remoto("b.bin"), "b.bin");

            // Act
            ResultadoAccion reinicio = H.ReiniciarShell(Destino);
            Respuesta repetida = isSubida ? await SubirAsync(Remoto("s.bin")) : await BajarAsync(Remoto("b.bin"), "b.bin");
            bool isBorrado = true;
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => !Directory.Exists(directorio), TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException ex)
            {
                // Flujo de la prueba: el directorio sigue ahí; lo dice la aserción de abajo.
                salida.WriteLine($"sin borrar: {ex.Message}");
                isBorrado = false;
            }

            ResultadoAccion siguiente = H.ReiniciarShell(Destino);

            // Assert
            salida.WriteLine($"reset '{reinicio.Mensaje}'; borrado={isBorrado}; reset siguiente '{siguiente.Mensaje}'");
            ComprobarRechazoPorElShell(rechazada, isSubida);
            _ = repetida.Error.Should().BeNull();
            _ = repetida.Resultado!.Estado.Should().Be(EstadoPeticionEnum.Completado, repetida.Resultado.Salida);
            _ = File.ReadAllBytes(isSubida ? Remoto("s.bin") : Path.Combine(Bandeja.Recepcion, "b.bin")).Should().Equal(_datos);
            _ = isBorrado.Should().BeTrue("el borrado del reset no se queda sin la sesión");
            _ = siguiente.Mensaje.Should().NotContain("no se completó");
        }

        // Tras ssh_disconnect (que no es la receta), una subida con ruta relativa abre antes el shell (para saber de dónde parte:
        // el directorio de la cuenta) y su preparación se queda sin canal; su error da la receta. La bajada con ruta relativa no
        // abre el shell (su directorio de partida sale de un canal exec) y termina.
        [Fact]
        public async Task TrasDesconectar_LaSubidaRelativaSeRechaza_YLaBajadaRelativaTermina()
        {
            // Arrange
            await AbrirElShellAsync();
            string casa = (await H.EjecutarAsync(Destino, "pwd", esperarSegundos: 30).ComoComando()).Salida.Trim();
            string relativa = $"ns_max1_{Guid.NewGuid():N}.bin";
            await File.WriteAllBytesAsync(Path.Combine(casa, relativa), _datos);
            _ = await H.DesconectarAsync(Destino);

            // Act
            Respuesta bajada = await BajarAsync(relativa, "rel.bin");
            _ = await H.DesconectarAsync(Destino);
            Respuesta subida = await SubirAsync($"ns_max1_sub_{Guid.NewGuid():N}.bin");

            // Assert (primero el error, para que un rechazo salga con su mensaje y no como una referencia nula)
            _ = bajada.Error.Should().BeNull("la bajada con ruta relativa no abre el shell");
            _ = bajada.Resultado!.Estado.Should().Be(EstadoPeticionEnum.Completado, bajada.Resultado.Salida);
            _ = File.ReadAllBytes(Path.Combine(Bandeja.Recepcion, "rel.bin")).Should().Equal(_datos);
            _ = subida.Resultado.Should().BeNull();
            _ = subida.Error.Should().Contain("MaxSessions 1").And.Contain(FraseLoQueSePierde);
            File.Delete(Path.Combine(casa, relativa));
        }

        // Con ssh_set_cwd hecho: la subida relativa se rechaza con la receta (el shell ocupa la sesión), y tras ssh_disconnect,
        // que olvida ese directorio, también: abre antes el shell para saber de dónde parte (el directorio de la cuenta). No
        // deja nada ni en el directorio fijado ni en el de la cuenta. La receta (ssh_reset_shell) conserva el directorio y la
        // subida relativa termina en él.
        [Fact]
        public async Task ConSshSetCwdHecho_LaSubidaRelativaSeRechazaAntesYDespuesDeDesconectar_SinTocarNada()
        {
            // Arrange
            string fijado = Path.Combine(_directorio, "remoto");
            _ = await H.FijarDirectorioAsync(Destino, fijado);
            await AbrirElShellAsync();
            string casa = (await H.EjecutarAsync(Destino, "printf '%s' \"$HOME\"", esperarSegundos: 30).ComoComando()).Salida;
            string nombre = $"ns_max1_cwd_{Guid.NewGuid():N}.bin";

            // Act
            Respuesta conShell = await SubirAsync(nombre);
            _ = await H.DesconectarAsync(Destino);
            Respuesta trasDesconectar = await SubirAsync(nombre);

            // Assert
            _ = casa.Should().NotBeNullOrEmpty().And.NotBe(fijado);
            foreach (Respuesta r in (Respuesta[])[conShell, trasDesconectar])
            {
                _ = r.Resultado.Should().BeNull("sin canal no hay transferencia");
                _ = r.Error.Should().Contain("MaxSessions 1").And.Contain(FraseLoQueSePierde)
                    .And.NotContain("con ssh_exec en el shell").And.NotContain("lanza las lecturas");
            }

            _ = File.Exists(Path.Combine(fijado, nombre)).Should().BeFalse();
            _ = File.Exists(Path.Combine(casa, nombre)).Should().BeFalse();
        }

        // La receta con ssh_set_cwd hecho: tras ssh_reset_shell, que conserva el directorio, la subida relativa termina en él.
        [Fact]
        public async Task ConSshSetCwdHecho_TrasLaReceta_LaSubidaRelativaTerminaEnElDirectorioFijado()
        {
            // Arrange
            string fijado = Path.Combine(_directorio, "remoto");
            _ = await H.FijarDirectorioAsync(Destino, fijado);
            await AbrirElShellAsync();
            string nombre = $"ns_max1_cwd_{Guid.NewGuid():N}.bin";
            Respuesta conShell = await SubirAsync(nombre);

            // Act
            _ = H.ReiniciarShell(Destino);
            Respuesta trasReset = await SubirAsync(nombre);

            // Assert
            _ = conShell.Resultado.Should().BeNull("sin canal no hay transferencia");
            _ = trasReset.Error.Should().BeNull();
            _ = trasReset.Resultado!.Estado.Should().Be(EstadoPeticionEnum.Completado, trasReset.Resultado.Salida);
            _ = File.ReadAllBytes(Path.Combine(fijado, nombre)).Should().Equal(_datos);
        }
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Modo solo lectura con la configuración de ssh y con la sesión ya conectada (CI6 × CI4): un destino es de solo lectura si
    // coincide con una entrada el texto pedido (alias), el destino resuelto por ssh -G o la dirección a la que está
    // conectada de verdad la sesión. Configuración de ssh propia (ssh -F), DNS falso que se puede cambiar a mitad de prueba y
    // conexiones falsas cuya dirección remota es la que daba el DNS falso al conectar.
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed partial class SoloLecturaConexionTests : IAsyncLifetime
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(10);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_sl_con_{Guid.NewGuid():N}")).FullName;
        private readonly ConcurrentDictionary<string, IPAddress> _dns = new(StringComparer.Ordinal);
        private readonly FabricaFalsa _fabrica;
        private GestorSesiones? _gestor;
        private DestinosSoloLectura? _soloLectura;
        private OpcionesNativeSsh? _opciones;
        // Lo que hace la prueba cuando llega un comando, antes de responderlo con el guion (null: nada).
        private Action<string>? _alRecibir;
        // La respuesta que sustituye a la del guion para un comando (null: la del guion).
        private Func<string, RespuestaFalsa?>? _guionExtra;

        public SoloLecturaConexionTests()
        {
            _fabrica = new(comando =>
            {
                _alRecibir?.Invoke(comando);
                return _guionExtra?.Invoke(comando) ?? Guion(comando);
            });
            File.WriteAllText(Path.Combine(_directorio, "config"), "Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.7\nHost fantasma\n  HostName noexiste.ejemplo\nHost *\n  User ana\n");
            _fabrica.DireccionRemota = destino => IPAddress.TryParse(destino.Servidor, out IPAddress? ip) ? ip : _dns.GetValueOrDefault(destino.Servidor);
        }

        // xUnit 2 limpia con IAsyncLifetime, no con IAsyncDisposable (LimpiezaClasesPruebaTests).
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
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private static RespuestaFalsa Guion(string comando) =>
            comando.Contains("| tail -n +", StringComparison.Ordinal) ? new("[Líneas 1-1 de 1]\nhola\n") :
            comando.Contains("pwd -P", StringComparison.Ordinal) ? MarcarDirectorio(comando) :
            comando == "pregunta" ? new("¿Seguro? ", 0, ComportamientoFalsoEnum.PideEntrada) :
            comando.EndsWith("sin_responder", StringComparison.Ordinal) ? new(string.Empty, 0, ComportamientoFalsoEnum.Colgado) :
            comando.Contains("v fin si", StringComparison.Ordinal) ? new("candado=c2k=\nfin=c2k=\n") :
            comando.Contains("cat -- \"$ruta\" | base64", StringComparison.Ordinal) ? EnmarcarBase64(comando, "hola\n"u8.ToArray()) :
            comando.Contains(AgujaPrepararSubida, StringComparison.Ordinal) ? DirectorioDeSubida(comando) :
            comando.Contains(AgujaComprobarBajada, StringComparison.Ordinal) ? new($"H sha256sum\nS 0\nW {Sha256Vacio}\n") :
            EscrituraFalsa.Hecha(comando) ?? new("ok\n");

        // El script de comprobación del origen de una bajada (HerramientasSsh.ConstruirScriptComprobar con isOrigenBajada): un
        // archivo vacío, como el script real (la suma disponible, el tamaño y su sha256), y la bajada termina sin leer trozos.
        // Antes caía en «ok», sin tamaño, y la bajada fallaba en segundo plano: una prueba que la lanzaba con esperarSegundos 0
        // pasaba o no según si su respuesta ganaba a ese final.
        private const string AgujaComprobarBajada = "Solo se bajan archivos.";
        private static readonly string Sha256Vacio = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData([]));

        // El script de preparación de una subida (la escritura volcada por el shell): el directorio de temporales tras el
        // marcador con su id, como el script real. El guion lo ve como lo lee el lanzador del terminal, sin el entrecomillado
        // de un 'eval'.
        private const string AgujaPrepararSubida = "printf 'D %s %s\\n' '";

        private static RespuestaFalsa DirectorioDeSubida(string comando)
        {
            int posicion = comando.IndexOf(AgujaPrepararSubida, StringComparison.Ordinal) + AgujaPrepararSubida.Length;
            return new($"D {comando[posicion..(posicion + 32)]} /tmp/ns-ana/subidas\n");
        }

        // La lectura previa de ssh_replace_file_content, como el script real: el base64 entre los marcadores con el id de la
        // petición y el tamaño del archivo.
        private static RespuestaFalsa EnmarcarBase64(string comando, byte[] bytes)
        {
            int posicion = comando.IndexOf("INICIO ", StringComparison.Ordinal) + "INICIO ".Length;
            string id = comando[posicion..(posicion + 32)];
            return new($"__NS_B64_INICIO_{id}__\n{Convert.ToBase64String(bytes)}\n__NS_B64_FIN_{id}__ {bytes.Length}\n", 0);
        }

        // Como el script de ssh_set_cwd: la ruta pedida (ruta='…', absoluta en estas pruebas) como ruta resuelta, en base64 tras
        // el marcador con el id de la petición.
        private static RespuestaFalsa MarcarDirectorio(string comando)
        {
            const string Formato = "__NS_CWD_%s__ %s\\n' ";
            int posicion = comando.IndexOf(Formato, StringComparison.Ordinal) + Formato.Length;
            int inicioRuta = comando.IndexOf("ruta='", StringComparison.Ordinal) + "ruta='".Length;
            string pedida = comando[inicioRuta..comando.IndexOf('\'', inicioRuta)];
            return new($"__NS_CWD_{comando[posicion..(posicion + 32)]}__ {Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(pedida))}\n");
        }

        private Task<IPAddress[]> ResolverFalso(string nombre, CancellationToken _) =>
            _dns.TryGetValue(nombre, out IPAddress? ip) ? Task.FromResult(new[] { ip }) : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));

        // isEnSesionConDnsFalso: lo activado en la sesión (ssh_set_readonly) resuelve con el DNS falso, no con el del sistema.
        // antesDeEncolarReemplazo y antesDeOrdenPorElShell: los ganchos de prueba de ssh_replace_file_content y de la subida por
        // el shell de una escritura volcada (HerramientasSsh.AntesDeEncolarReemplazoPrueba, AntesDeOrdenPorElShellPrueba).
        // antesDeResolver: se llama antes de cada resolución del destino con la configuración de ssh (p. ej. para cerrar la
        // sesión justo cuando una llamada vuelve a mirar adónde lleva su destino). binarioSsh: el programa con que la lee. reloj: el del gestor.
        private HerramientasSsh Crear(string soloLectura, bool isConConfiguracion = true, bool isEnSesionConDnsFalso = false, Func<string, Task>? antesDeEncolarReemplazo = null, Func<string, long, Task>? antesDeOrdenPorElShell = null, Action? antesDeResolver = null, string binarioSsh = "ssh", TimeProvider? reloj = null)
        {
            _ = DestinosSoloLectura.TryParsear(soloLectura, out DestinosSoloLectura destinos, out string? error, ResolverFalso).Should().BeTrue(error);
            _soloLectura = destinos;
            // La bandeja, en el directorio de la prueba (se borra con él): con la de serie, ssh_logs con guardarLocal dejaba
            // <temporal>/native_ssh-<usuario>/logs en el temporal de las pruebas, que entonces no quedaba vacío.
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = destinos, SoloLecturaEnSesion = isEnSesionConDnsFalso ? DestinosSoloLectura.VaciaEnSesion(ResolverFalso) : DestinosSoloLectura.VaciaEnSesion(), ConfiguracionSsh = isConConfiguracion ? Path.Combine(_directorio, "config") : null, BinarioSsh = binarioSsh, RutaBandeja = Path.Combine(_directorio, "bandeja") };
            _opciones = opciones;
            IResolutorDestino? resolutor = isConConfiguracion ? new ResolutorConfiguracionSsh(opciones, NullLogger<ResolutorConfiguracionSsh>.Instance) : null;
            if (resolutor is not null && antesDeResolver is not null)
                resolutor = new ResolutorConGancho(resolutor, antesDeResolver);
            reloj ??= TimeProvider.System;
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, reloj), new RegistroPeticiones(opciones, reloj), opciones, reloj, NullLoggerFactory.Instance, resolutor);
            return new HerramientasSsh(_gestor, opciones) { AntesDeEncolarReemplazoPrueba = antesDeEncolarReemplazo, AntesDeOrdenPorElShellPrueba = antesDeOrdenPorElShell };
        }

        private async Task<ResultadoComando> EjecutarHastaTerminar(HerramientasSsh herramientas, string destino)
        {
            ResultadoComando resultado = await herramientas.EjecutarAsync(destino, "touch marca", esperarSegundos: 10).ComoComando();
            await _gestor!.BuscarPeticion(resultado.Id).Finalizacion.WaitAsync(Limite);
            return resultado.Estado.IsFinal() ? resultado : await herramientas.LeerSalidaAsync(resultado.Id).ComoComando();
        }

        // Por qué no se ejecutó la orden en ese destino, o null si se ejecutó.
        private async Task<string?> PorQueNoSeEjecuta(HerramientasSsh herramientas, string destino)
        {
            try
            {
                _ = await EjecutarHastaTerminar(herramientas, destino);
                return null;
            }
            catch (NativeSshException ex)
            {
                return ex.Message;
            }
        }

        // Los comandos y scripts que recibió el servidor (el shell y los canales exec) con 'fragmento'.
        private int ComandosEnviados(string fragmento) => _fabrica.Ultima?.Comandos.Count(c => c.Contains(fragmento, StringComparison.Ordinal)) ?? 0;

        // Los envíos al shell con 'fragmento', con el directorio en que corren en su primera línea (ConexionFalsa.ComandosConDirectorio).
        private int EnviosAlShell(string fragmento) => _fabrica.Ultima?.ComandosConDirectorio.Count(c => c.Contains(fragmento, StringComparison.Ordinal)) ?? 0;

        // La entrada es el alias de la configuración de ssh: el texto pedido cuenta aunque ssh -G lo cambie por su HostName y
        // el DNS diga que ese nombre es otra máquina.
        [Theory]
        [InlineData("prod")]
        [InlineData("deploy@prod")]
        [InlineData("prod:22")]
        public async Task EntradaConElAlias_SeRechazaAunqueElHostNameNoEsteEnLaLista(string destino)
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            HerramientasSsh herramientas = Crear("prod");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EjecutarAsync(destino, "touch marca")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(HerramientasSsh.MensajeSoloLectura(destino.StartsWith("deploy@", StringComparison.Ordinal) ? "deploy@10.0.0.5:22" : "ana@10.0.0.5:22", "ssh_exec"));
            _ = _fabrica.Conexiones.Should().Be(0);
        }

        // La entrada es un alias de la configuración que no está en el DNS (el ejemplo de docs/solo-lectura.md): vale por su HostName, con
        // cualquier usuario y puerto (la entrada no los lleva), y no hace fallar a los demás destinos. Antes «no se resolvió
        // prod» rechazaba toda escritura con su usuario y puerto.
        [Theory]
        [InlineData("web", true)]
        [InlineData("ana@10.0.0.7", true)]
        [InlineData("ana@10.0.0.5", false)]
        [InlineData("root@10.0.0.5:2222", false)]
        public async Task EntradaConElAlias_ProtegeSuHostNameYNoHaceFallarALosDemas(string destino, bool isEscribe)
        {
            // Arrange
            HerramientasSsh herramientas = Crear("prod");

            // Act
            Func<Task<ResultadoComando>> escribir = () => EjecutarHastaTerminar(herramientas, destino);

            // Assert
            if (isEscribe)
                _ = (await escribir()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            else
                _ = (await escribir.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Be(HerramientasSsh.MensajeSoloLectura(_gestor!.ParsearDestino(destino).Clave, "ssh_exec"));
        }

        // Un alias cuyo HostName no se resuelve (aquí el DNS dice que no existe) falla cerrado: las escrituras a los demás
        // destinos con su usuario y puerto se rechazan sin conectar, con un mensaje que nombra la entrada y dice qué hacer; el
        // alias se rechaza por su texto.
        [Fact]
        public async Task EntradaConUnAliasCuyoHostNameNoExiste_FallaCerrado()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("fantasma");

            // Act
            NativeSshException otro = (await FluentActions.Awaiting(() => herramientas.EjecutarAsync("web", "touch marca")).Should().ThrowAsync<NativeSshException>()).Which;
            NativeSshException alias = (await FluentActions.Awaiting(() => herramientas.EjecutarAsync("fantasma", "touch marca")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = otro.Message.Should().Be(DestinosSoloLectura.MensajeNoComprobado("ana@10.0.0.7:22", "ssh_exec", "noexiste.ejemplo", entrada: "fantasma"))
                .And.Contain("de la entrada 'fantasma' de NATIVE_SSH_SOLO_LECTURA");
            _ = alias.Message.Should().Be(HerramientasSsh.MensajeSoloLectura("ana@noexiste.ejemplo:22", "ssh_exec"));
            _ = _fabrica.Conexiones.Should().Be(0);
        }

        // La entrada es el HostName: el alias que lo resuelve se rechaza (destino resuelto).
        [Fact]
        public async Task EntradaConElHostName_ElAliasSeRechaza()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("10.0.0.5");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("prod", "a.txt", "x", overwrite: true)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(HerramientasSsh.MensajeSoloLectura("ana@10.0.0.5:22", "ssh_write_file"));
        }

        // Un alias se compara solo como texto: que no sea un nombre del DNS no lo hace fallar cerrado.
        [Fact]
        public async Task AliasQueNoEsUnNombreDelDns_NoFallaCerrado()
        {
            // Arrange
            _dns["otra.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("otra.ejemplo");

            // Act
            ResultadoComando resultado = await EjecutarHastaTerminar(herramientas, "web");

            // Assert
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Completado, resultado.Aviso);
        }

        // La única escritura del sondeo de ssh_info (el temporal del candado) se decide también con la dirección de la conexión
        // que lo lleva, no solo por el nombre: el nombre resolvía a una máquina no protegida y la conexión va a la protegida; el
        // sondeo no lleva el candado (ningún mktemp) y la sección lo dice como de solo lectura.
        [Fact]
        public async Task Info_ConexionALaProtegidaPorDireccion_SondeaSinElCandado()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);

            // Act
            string texto = await herramientas.InformarHerramientaAsync("ventana.ejemplo", herramienta: "ssh_write_file");

            // Assert
            _ = ComandosEnviados("mktemp").Should().Be(0, "no se crea el temporal del candado en un destino de solo lectura");
            _ = _fabrica.Ultima!.Comandos.Count(c => c.Contains("v fin si", StringComparison.Ordinal)).Should().Be(1);
            _ = texto.Should().Contain("se rechazan: destino de solo lectura");
        }

        // Si la dirección de solo lectura viene de ssh_set_readonly (no de la configuración local),
        // el rechazo de podman no dice que viene de la configuración local.
        [Fact]
        public async Task Logs_PodmanConLaConexionALaProtegidaPorSetReadonly_NoDiceConfiguracionLocal()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(resolver: ResolverFalso) };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);
            _ = await herramientas.ActivarSoloLectura("10.0.0.5");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.LeerLogsAsync("ventana.ejemplo", "podman", "web")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("La fuente podman se rechaza").And.Contain("la conexión va a una dirección de solo lectura (de la configuración local de native_ssh o activada con ssh_set_readonly)");
            _ = ComandosEnviados("podman container inspect").Should().Be(0);
        }

        // Podman (que escribe en su almacén) se decide también con la dirección de la conexión: el
        // nombre resuelve a una máquina no protegida, la conexión va a la protegida; se rechaza sin enviar ninguna orden de podman.
        [Fact]
        public async Task Logs_PodmanConLaConexionALaProtegidaPorDireccion_SeRechazaSinEnviarlo()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.LeerLogsAsync("ventana.ejemplo", "podman", "web")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("La fuente podman se rechaza").And.Contain("la conexión va a una dirección de solo lectura");
            _ = ComandosEnviados("podman container inspect").Should().Be(0);
            _ = ComandosEnviados("podman logs").Should().Be(0);
        }

        // Lo mismo sin parámetros y con detalle: el sistema dice por qué es de solo lectura (si no se pudo comprobar, lo dice
        // así: SoloLecturaConexionTests.SINCOMPROBAR).
        [Fact]
        public async Task Info_ConexionALaProtegidaPorDireccion_DiceElMotivoDelSoloLectura()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);

            // Act
            string texto = await herramientas.InformarHerramientaAsync("ventana.ejemplo", detalle: true);

            // Assert
            // El origen de verdad, comprobado con la dirección de la conexión (antes, un texto genérico con los dos orígenes).
            _ = texto.Should().Contain($"  - solo lectura: sí (configuración local de native_ssh, {DestinosSoloLectura.Variable}): se rechazan ssh_exec, ssh_input, ssh_write_file, ssh_replace_file_content y ssh_upload_file");
            _ = ComandosEnviados("mktemp").Should().Be(0);
        }

        // La protección por la dirección de la conexión viene de ssh_set_readonly, no de la configuración: ni la
        // primera línea ni la de detalle de ssh_info la atribuyen solo a la configuración local (que el modelo no puede
        // cambiar y el usuario no puso), como ya hace ssh_logs con podman.
        [Fact]
        public async Task Info_ConexionALaProtegidaPorSetReadonly_NoDiceSoloConfiguracionLocal()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(resolver: ResolverFalso) };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);
            _ = await herramientas.ActivarSoloLectura("10.0.0.5");

            // Act
            string texto = await herramientas.InformarHerramientaAsync("ventana.ejemplo", detalle: true);

            // Assert
            const string Motivo = "sí (activado en esta sesión con ssh_set_readonly)";
            _ = texto.Split('\n')[0].Should().Contain($": solo lectura: {Motivo}");
            _ = texto.Should().Contain($"  - solo lectura: {Motivo}");
            _ = texto.Should().NotContain("de solo lectura de la configuración local de native_ssh, o no se pudo comprobar");
            _ = ComandosEnviados("mktemp").Should().Be(0);
        }

        // La ventana del DNS cambiado: la sesión se abrió (con una lectura) cuando el nombre apuntaba a la máquina protegida;
        // ahora apunta a otra, pero la sesión sigue conectada a la protegida: las escrituras se rechazan, sin enviar nada.
        [Fact]
        public async Task SesionConectadaALaProtegida_TrasCambiarElDns_RechazaLasEscrituras()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "a.txt");
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            int comandosAntes = _fabrica.Ultima!.Comandos.Count;

            // Act
            NativeSshException exec = (await FluentActions.Awaiting(() => herramientas.EjecutarAsync("ventana.ejemplo", "touch marca")).Should().ThrowAsync<NativeSshException>()).Which;
            NativeSshException escritura = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "a.txt", "x", overwrite: true)).Should().ThrowAsync<NativeSshException>()).Which;
            NativeSshException reemplazo = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync("ventana.ejemplo", "a.txt", "a", "b")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = exec.Message.Should().Be(DestinosSoloLectura.MensajeSoloLectura("ana@ventana.ejemplo:22", "ssh_exec", IPAddress.Parse("10.0.0.5")));
            _ = exec.Message.Should().Contain("está conectada a 10.0.0.5");
            _ = escritura.Message.Should().Be(DestinosSoloLectura.MensajeSoloLectura("ana@ventana.ejemplo:22", "ssh_write_file", IPAddress.Parse("10.0.0.5")));
            _ = reemplazo.Message.Should().Be(DestinosSoloLectura.MensajeSoloLectura("ana@ventana.ejemplo:22", "ssh_replace_file_content", IPAddress.Parse("10.0.0.5")));
            _ = _fabrica.Ultima!.Comandos.Count.Should().Be(comandosAntes, "no se envió nada al shell");
        }

        // Al revés: la sesión está conectada a una máquina no protegida y el nombre pasa a apuntar a la protegida: también se
        // rechaza (lo más restrictivo: el destino resuelto ahora).
        [Fact]
        public async Task SesionConectadaALaNoProtegida_TrasCambiarElDnsALaProtegida_RechazaLasEscrituras()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "a.txt");
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.5");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EjecutarAsync("ventana.ejemplo", "touch marca")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(HerramientasSsh.MensajeSoloLectura("ana@ventana.ejemplo:22", "ssh_exec"));
        }

        // La sesión se abre después de la comprobación de la herramienta: el nombre resolvía a una máquina no protegida al
        // comprobar y a la protegida al conectar. La sesión vuelve a comparar la dirección de su conexión antes de enviar la
        // escritura: no la envía y la petición termina en Error con el rechazo.
        [Fact]
        public async Task ConexionHechaTrasLaComprobacion_ALaProtegida_NoEnviaLaEscritura()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);

            // Act
            ResultadoComando resultado = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");
            NativeSshException escritura = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "b.txt", "x", overwrite: true)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = resultado.Aviso.Should().Contain("Rechazado: la sesión de ana@ventana.ejemplo:22 está conectada a 10.0.0.5, que está en modo solo lectura (configuración local de native_ssh, variable NATIVE_SSH_SOLO_LECTURA), así que el comando de ssh_exec no se ha enviado al servidor (la sesión comprobó la dirección de su conexión antes de abrir el shell).")
                .And.NotContain("no se ha enviado nada", "la sesión ya se había abierto: algo sí se envió");
            _ = escritura.Message.Should().Contain("está conectada a 10.0.0.5");
            _ = ComandosEnviados("touch marca").Should().Be(0);
            _ = ComandosEnviados("b.txt").Should().Be(0);
        }

        // Lo mismo con guardarSalida: el envoltorio no se compone ni se envía (ningún archivo ni directorio en el servidor) y la
        // respuesta es el rechazo, sin archivo, sin recuento y sin decir que no se sabe si se ejecutó.
        [Fact]
        public async Task GuardarSalidaConConexionHechaTrasLaComprobacion_ALaProtegida_NoEnviaNadaYDiceElRechazo()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);

            // Act
            ResultadoComando inicial = await herramientas.EjecutarAsync("ventana.ejemplo", "touch marca", esperarSegundos: 10, guardarSalida: true).ComoComando();
            await _gestor!.BuscarPeticion(inicial.Id).Finalizacion.WaitAsync(Limite);
            ResultadoComando resultado = await herramientas.LeerSalidaAsync(inicial.Id).ComoComando();

            // Assert
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = resultado.Aviso.Should().Contain("Rechazado: la sesión de ana@ventana.ejemplo:22 está conectada a 10.0.0.5, que está en modo solo lectura (configuración local de native_ssh, variable NATIVE_SSH_SOLO_LECTURA), así que el comando de ssh_exec no se ha enviado al servidor (la sesión comprobó la dirección de su conexión antes de abrir el shell).")
                .And.NotContain("No se pudo confirmar").And.NotContain(".out");
            _ = resultado.Archivo.Should().BeNull();
            _ = resultado.Lineas.Should().BeNull();
            _ = resultado.Bytes.Should().BeNull();
            _ = ComandosEnviados("touch marca").Should().Be(0);
            _ = ComandosEnviados("native_ssh").Should().Be(0);
        }

        // Lo mismo con ssh_write_file como primera llamada: la sesión no la envía y el error es el rechazo (no «no se pudo
        // abrir»).
        [Fact]
        public async Task EscrituraConConexionHechaTrasLaComprobacion_ALaProtegida_NoSeEnvia()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "b.txt", "x", overwrite: true)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith("La escritura en 'b.txt' no se hizo y 'b.txt' no se ha modificado. ")
                .And.Contain("Rechazado: la sesión de ana@ventana.ejemplo:22 está conectada a 10.0.0.5, que está en modo solo lectura (configuración local de native_ssh, variable NATIVE_SSH_SOLO_LECTURA), así que la escritura de ssh_write_file no se ha enviado al servidor (la sesión comprobó la dirección de su conexión antes de abrir el shell).")
                .And.NotContain("no se ha enviado nada");
            _ = ComandosEnviados("b.txt").Should().Be(0);
        }

        // La conexión se abrió después de la comprobación de ssh_replace_file_content y va a la protegida: la sesión lo ve antes
        // de abrir el shell para la lectura previa (antes se abría el shell y se leía el archivo), y el error
        // dice que la escritura no se envió, no que no se envió nada (la conexión sí se abrió).
        [Fact]
        public async Task ReemplazoConConexionHechaTrasLaComprobacion_ALaProtegida_DiceQueLaEscrituraNoSeEnvio()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync("ventana.ejemplo", "a.txt", "hola", "adios")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = ComandosEnviados("| base64").Should().Be(0, "la lectura tampoco se envía");
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(0, "el shell no se abre en la máquina protegida");
            _ = error.Message.Should().StartWith("La escritura en 'a.txt' no se hizo y 'a.txt' no se ha modificado. ")
                .And.Contain("así que la escritura de ssh_replace_file_content no se ha enviado al servidor (la sesión comprobó la dirección de su conexión antes de abrir el shell).")
                .And.NotContain("no se ha enviado nada");
        }

        // La entrada es un nombre que resuelve a la dirección conectada: la sesión sigue protegida aunque el destino apunte ya
        // a otra máquina.
        [Fact]
        public async Task EntradaPorNombre_QueResuelveALaDireccionConectada_RechazaTrasCambiarElDns()
        {
            // Arrange
            _dns["prod.ejemplo"] = IPAddress.Parse("10.0.0.5");
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("prod.ejemplo", isConConfiguracion: false);
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "a.txt");
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EjecutarAsync("ventana.ejemplo", "touch marca")).Should().ThrowAsync<NativeSshException>()).Which;
            ResultadoEstado estado = herramientas.Estado();

            // Assert
            _ = error.Message.Should().Be(DestinosSoloLectura.MensajeSoloLectura("ana@ventana.ejemplo:22", "ssh_exec", IPAddress.Parse("10.0.0.5")));
            _ = estado.Sesiones.Should().ContainSingle().Which.IsSoloLectura.Should().BeTrue();
        }

        // Con la conexión (abierta por una lectura) en la protegida, ssh_set_cwd no se rechaza: va sin shell, por un canal exec,
        // y el directorio se fija igual.
        [Fact]
        public async Task SetCwd_ConLaConexionEnLaProtegida_Funciona()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "a.txt");

            // Act
            ResultadoDirectorioTrabajo cwd = await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/srv");

            // Assert
            _ = cwd.Directorio.Should().Be("/srv");
        }

        // ssh_input al comando en curso de una sesión conectada a la protegida (lanzado antes de configurarla, por el gestor):
        // tras cambiar el DNS, se rechaza por la dirección de la conexión.
        [Fact]
        public async Task Input_SesionConectadaALaProtegida_TrasCambiarElDns_SeRechaza()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            Peticion peticion = _gestor!.Ejecutar("ventana.ejemplo", "pregunta", TimeSpan.FromSeconds(30));
            await EsperasPrueba.EsperarHastaAsync(() => peticion.IsInicioVisto, TimeSpan.FromSeconds(30));
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EnviarEntradaAsync(peticion.IdTexto, "si")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(DestinosSoloLectura.MensajeSoloLectura("ana@ventana.ejemplo:22", "ssh_input", IPAddress.Parse("10.0.0.5")));
        }

        // Conectada sin dirección conocida y con entradas que habría que comparar: falla cerrado, y el mensaje lo dice.
        [Fact]
        public async Task SesionConectadaSinDireccionConocida_FallaCerrado()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => null;
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "a.txt");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EjecutarAsync("ventana.ejemplo", "touch marca")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(DestinosSoloLectura.MensajeNoComprobado("ana@ventana.ejemplo:22", "ssh_exec", null));
            _ = error.Message.Should().Contain("no se sabe a qué dirección está conectada su sesión");
        }

        // Una sesión conectada a una máquina no protegida, con el DNS igual: las escrituras pasan (sin falsos rechazos).
        [Fact]
        public async Task SesionConectadaALaNoProtegida_Escribe()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "a.txt");

            // Act
            ResultadoComando resultado = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Completado, resultado.Aviso);
            _ = ComandosEnviados("touch marca").Should().Be(1);
        }

        // ssh_status con el mismo criterio: la sesión conectada a la protegida se marca aunque el nombre apunte ya a otra; con
        // el alias en el filtro, el alias cuenta como texto pedido.
        [Fact]
        public async Task Estado_MarcaPorLaDireccionConectadaYPorElAlias()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.5");
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            HerramientasSsh herramientas = Crear("10.0.0.5, prod");
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "a.txt");
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");

            // Act
            ResultadoEstado ventana = herramientas.Estado("ventana.ejemplo");
            ResultadoEstado alias = herramientas.Estado("prod");

            // Assert
            _ = ventana.Sesiones.Should().ContainSingle().Which.IsSoloLectura.Should().BeTrue();
            _ = alias.Sesiones.Should().BeEmpty("no hay sesión de prod");
            _ = _gestor!.ListarSesiones().Should().ContainSingle();
        }

        // ssh_status con filtro usuario@servidor:puerto calcula isSoloLectura como una escritura a ese mismo texto en esa sesión
        // (texto, destino resuelto y dirección conectada), sin los alias con que se usó la sesión; con un alias en el filtro,
        // con ese alias; sin filtro, con todos. La sesión se abre con prod mientras lleva a 10.0.0.5, y se usa también con staging,
        // que después lleva ahí. La entrada prod no protege 10.0.0.5: al arrancar, y después, lleva a 10.0.0.9, y mientras tanto
        // solo hay una lectura, que no la mira.
        [Fact]
        public async Task Estado_FiltroPorServidorReal_DiceLoQueHaceLaEscritura()
        {
            // Arrange
            const string AlArrancar = "Host prod\n  HostName 10.0.0.9\nHost staging\n  HostName 10.0.0.5\nHost *\n  User ana\n";
            File.WriteAllText(ConfiguracionPrueba, AlArrancar);
            HerramientasSsh herramientas = Crear("prod");
            await _soloLectura!.LecturaAlArrancar!.WaitAsync(Limite);
            File.WriteAllText(ConfiguracionPrueba, "Host prod\n  HostName 10.0.0.5\nHost *\n  User ana\n");
            _ = await herramientas.LeerArchivoAsync("prod", "a.txt");
            File.WriteAllText(ConfiguracionPrueba, AlArrancar);
            _ = await herramientas.LeerArchivoAsync("staging", "a.txt");

            // Act
            ResultadoEstado porServidor = herramientas.Estado("ana@10.0.0.5:22");
            ResultadoEstado porStaging = herramientas.Estado("staging");
            ResultadoEstado sinFiltro = herramientas.Estado();
            ResultadoComando escritura = await EjecutarHastaTerminar(herramientas, "ana@10.0.0.5:22");
            ResultadoComando escrituraStaging = await EjecutarHastaTerminar(herramientas, "staging");

            // Assert
            _ = porServidor.Sesiones.Should().ContainSingle().Which.IsSoloLectura.Should().BeFalse();
            _ = porStaging.Sesiones.Should().ContainSingle().Which.IsSoloLectura.Should().BeFalse();
            EstadoSesion sesion = sinFiltro.Sesiones.Should().ContainSingle().Subject;
            _ = sesion.Alias.Should().Equal("prod", "staging");
            _ = sesion.IsSoloLectura.Should().BeTrue("sin filtro cuentan los alias con que se usó la sesión: prod es de solo lectura por su texto");
            _ = escritura.Estado.Should().Be(EstadoPeticionEnum.Completado, escritura.Aviso);
            _ = escrituraStaging.Estado.Should().Be(EstadoPeticionEnum.Completado, escrituraStaging.Aviso);
        }

        // Al revés, con la garantía nueva: filtrado por el HostName de la entrada, ssh_status dice
        // true y la escritura a ese texto se rechaza.
        [Fact]
        public async Task Estado_FiltroPorElHostNameDeLaEntrada_DiceLoQueHaceLaEscritura()
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            HerramientasSsh herramientas = Crear("prod");
            _ = await herramientas.FijarDirectorioAsync("prod", "/tmp");

            // Act
            ResultadoEstado estado = herramientas.Estado("ana@10.0.0.5:22");
            Func<Task> escribir = () => herramientas.EjecutarAsync("ana@10.0.0.5:22", "touch marca");

            // Assert
            _ = estado.Sesiones.Should().ContainSingle().Which.IsSoloLectura.Should().BeTrue();
            _ = (await escribir.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Be(HerramientasSsh.MensajeSoloLectura("ana@10.0.0.5:22", "ssh_exec"));
        }

        // ssh_status del alias con sesión: true por el texto pedido, aunque su HostName no esté en la lista.
        [Fact]
        public async Task Estado_AliasDeLaLista_SuSesionSeMarca()
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            HerramientasSsh herramientas = Crear("prod");
            _ = await herramientas.LeerArchivoAsync("prod", "a.txt");

            // Act
            ResultadoEstado conFiltro = herramientas.Estado("prod");
            ResultadoEstado sinFiltro = herramientas.Estado();

            // Assert
            EstadoSesion sesion = conFiltro.Sesiones.Should().ContainSingle().Subject;
            _ = sesion.IsSoloLectura.Should().BeTrue();
            _ = sesion.Destino.Should().Be("ana@10.0.0.5:22");
            _ = sesion.Alias.Should().Equal("prod");
            _ = conFiltro.SoloLectura.Should().Equal("prod");
            _ = conFiltro.Aviso.Should().BeNull();
            _ = sinFiltro.Sesiones.Should().ContainSingle().Which.IsSoloLectura.Should().BeTrue();
        }

        // ssh_status lee cada entrada con la configuración de ssh (ssh -G) una sola vez por llamada, no una vez por sesión, y
        // todas a la vez: una entrada lenta (un Match exec colgado tarda el plazo de ssh -G, 5 s) cuesta su tiempo una vez.
        // Aquí cada lectura tarda 0,5 s, con 2 entradas y 3 sesiones: antes, 6 lecturas seguidas (3 s).
        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task Estado_LeeCadaEntradaUnaVezPorLlamadaYALaVez()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("prod, web");
            _ = await herramientas.FijarDirectorioAsync("ana@10.0.0.8", "/tmp");
            _ = await herramientas.FijarDirectorioAsync("ana@10.0.0.6", "/tmp");
            _ = await herramientas.FijarDirectorioAsync("ana@10.0.0.4", "/tmp");
            ConcurrentBag<string> lecturas = [];
            _soloLectura!.UsarConfiguracionSsh((usuario, servidor, puerto) =>
            {
                lecturas.Add(servidor);
                Thread.Sleep(500);
                return servidor == "prod" ? "10.0.0.5" : "10.0.0.7";
            });
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            ResultadoEstado estado = herramientas.Estado();
            reloj.Stop();

            // Assert
            _ = estado.Sesiones.Should().HaveCount(3).And.OnlyContain(s => s.IsSoloLectura == false);
            _ = lecturas.Should().BeEquivalentTo("prod", "web");
            _ = reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2.5), "las dos lecturas van a la vez y una sola vez por llamada (antes, 6 seguidas: 3 s)");
        }

        // ssh_status con usuario@servidor:puerto lista las sesiones de ese destino con cualquier lista de claves, pero una
        // escritura con ese texto solo usa la de sus claves: solo esa lleva isSoloLectura (lo que hará esa escritura); las de
        // otras claves (aquí la del alias prod, con su IdentityFile) van sin él. La sesión de prod se abrió cuando srv.ejemplo
        // era 10.0.0.5 (la protegida) y srv.ejemplo pasa después a 10.0.0.9: antes, ssh_status marcaba true la sesión de prod
        // y la escritura con ese texto se ejecutaba en otra sesión.
        [Fact]
        public async Task Estado_FiltroPorServidorReal_SoloMarcaLaSesionQueUsariaLaEscritura()
        {
            // Arrange
            File.WriteAllText(Path.Combine(_directorio, "config"), $"Host prod\n  HostName srv.ejemplo\n  IdentityFile {_directorio}/k1\nHost *\n  User ana\n");
            _dns["srv.ejemplo"] = IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5");
            _ = await herramientas.FijarDirectorioAsync("prod", "/tmp");
            _dns["srv.ejemplo"] = IPAddress.Parse("10.0.0.9");

            // Act
            ResultadoEstado antes = herramientas.Estado("ana@srv.ejemplo:22");
            ResultadoComando escritura = await EjecutarHastaTerminar(herramientas, "ana@srv.ejemplo:22");
            ResultadoEstado despues = herramientas.Estado("ana@srv.ejemplo:22");
            ResultadoEstado porAlias = herramientas.Estado("prod");

            // Assert
            _ = antes.Sesiones.Should().ContainSingle().Which.IsSoloLectura.Should().BeNull("es la sesión de prod, con otras claves: la escritura con ese texto no la usa");
            _ = escritura.Estado.Should().Be(EstadoPeticionEnum.Completado, escritura.Aviso);
            _ = despues.Sesiones.Should().HaveCount(2);
            _ = despues.Sesiones.Single(s => s.IdentityFile is [.., var k] && k.EndsWith("/k1", StringComparison.Ordinal)).IsSoloLectura.Should().BeNull();
            _ = despues.Sesiones.Single(s => s.IdentityFile is not [.., var k] || !k.EndsWith("/k1", StringComparison.Ordinal)).IsSoloLectura.Should().NotBe(true, "es la sesión que usó la escritura, conectada a 10.0.0.9 (sin red no se sabe: el nombre del destino no se recuerda)");
            _ = porAlias.Sesiones.Should().ContainSingle().Which.IsSoloLectura.Should().BeTrue("la sesión de prod sigue conectada a 10.0.0.5");
        }
        // Destino escribible con el shell abierto en /proyecto/a; el nombre del destino deja de resolver y no se
        // puede comprobar si es de solo lectura. ssh_set_cwd se rechaza como las escrituras, sin cambiar nada: ni C# ni el shell
        // pasan a /proyecto/b, y el siguiente comando del shell sigue en /proyecto/a (antes respondía «fijado a /proyecto/b» y
        // el shell seguía en /proyecto/a).
        [Fact]
        public async Task SetCwd_SinComprobar_ConShellAbierto_SeRechazaSinCambiarNada()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            _ = _dns.TryRemove("ventana.ejemplo", out _);

            // Act
            Func<Task> fijar = () => herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/b");
            NativeSshException error = (await fijar.Should().ThrowAsync<NativeSshException>()).Which;
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            ResultadoComando exec = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = error.Message.Should().Contain("no se pudo comprobar si es de solo lectura").And.Contain("El directorio de trabajo sigue siendo /proyecto/a.");
            _ = error.Message.Should().NotContain("ssh_set_cwd, ssh_download_file", "ssh_set_cwd también se rechaza mientras no se pueda comprobar");
            _ = _gestor!.ObtenerSesion("ventana.ejemplo").DirectorioTrabajo.Should().Be("/proyecto/a");
            _ = exec.Estado.Should().Be(EstadoPeticionEnum.Completado, exec.Aviso);
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("/proyecto/b", StringComparison.Ordinal), "nada llevó /proyecto/b al shell ni a un canal exec");
        }

        // El destino es de solo lectura (sabido: su nombre resuelve a la protegida) con el shell ya abierto en
        // /proyecto/a. ssh_set_cwd va sin shell y fija el directorio solo en native_ssh; cuando el destino deja de ser de solo
        // lectura (el nombre vuelve a resolver a una no protegida), los comandos siguientes del shell corren en el directorio de
        // native_ssh (cada envío lleva el suyo; vacío: el $HOME capturado). Antes, el shell seguía en /proyecto/a y
        // ssh_exec y las escrituras relativas iban allí.
        [Theory]
        [InlineData("/proyecto/b", "/proyecto/b")]
        [InlineData("", "/home/ana")]
        public async Task SetCwd_SinShellConElShellAbierto_LosComandosSiguientesCorrenEnElDirectorio(string ruta, string esperado)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.5");

            // Act
            ResultadoDirectorioTrabajo cambio = await herramientas.FijarDirectorioAsync("ventana.ejemplo", ruta);
            int enviadosAlShell = _fabrica.Ultima!.Comandos.Count - _fabrica.Ultima.ComandosExec.Count;
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            ResultadoComando exec = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");
            ResultadoComando otro = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = cambio.Directorio.Should().Be(ruta.Length == 0 ? null : ruta);
            _ = exec.Estado.Should().Be(EstadoPeticionEnum.Completado, exec.Aviso);
            _ = otro.Estado.Should().Be(EstadoPeticionEnum.Completado, otro.Aviso);
            _ = (_fabrica.Ultima.Comandos.Count - _fabrica.Ultima.ComandosExec.Count).Should().Be(enviadosAlShell + 2, "el ssh_set_cwd sin shell no envió nada al shell; después, los dos comandos");
            string[] touch = [.. _fabrica.Ultima.ComandosConDirectorio.Where(c => c.Contains("touch marca", StringComparison.Ordinal))];
            _ = touch.Should().Equal([$"[en {esperado}]\ntouch marca", $"[en {esperado}]\ntouch marca"], "los dos corren en el directorio de native_ssh");
        }

        // El nombre resolvía a una dirección no protegida al comprobar y la conexión va a la protegida.
        // ssh_set_cwd comprueba la dirección de la conexión antes de abrir el shell y, como es de solo lectura, va sin shell.
        // Antes abría en la máquina protegida el login con su perfil y su terminal, y le enviaba la validación y el export.
        [Fact]
        public async Task SetCwd_ConexionALaProtegidaTrasLaComprobacion_NoAbreElShell()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);

            // Act
            ResultadoDirectorioTrabajo cwd = await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/srv");

            // Assert
            _ = cwd.Directorio.Should().Be("/srv");
            _ = _gestor!.ObtenerSesion("ventana.ejemplo").DirectorioTrabajo.Should().Be("/srv");
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(0, "en un destino de solo lectura no se abre el shell");
            _ = (_fabrica.Ultima.Comandos.Count - _fabrica.Ultima.ComandosExec.Count).Should().Be(0, "nada fue por el shell: la validación, por un canal exec");
        }

        // Lo mismo con ssh_exec: la dirección de la conexión se comprueba antes de abrir el shell, y el rechazo
        // llega sin haber abierto el login en la máquina protegida.
        [Fact]
        public async Task Exec_ConexionALaProtegidaTrasLaComprobacion_NoAbreElShell()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);

            // Act
            ResultadoComando exec = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = exec.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = exec.Aviso.Should().Contain("modo solo lectura");
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(0, "el shell no se abre en un destino de solo lectura");
            _ = ComandosEnviados("touch marca").Should().Be(0);
        }
    }
}

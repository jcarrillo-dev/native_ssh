using FluentAssertions.Execution;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // La colocación de un ssh_upload_file o de un ssh_write_file volcado que se corta (ssh_cancel, el plazo o ssh_disconnect):
    // el error dice lo que pasó con el archivo según lo que anunció el script, y no dice que lo subido sigue para reanudar
    // ni que el temporal queda cuando el archivo ya está colocado. Y los borrados del temporal no van a lo que no llegó a
    // crearse. Fábrica falsa con canales exec con flujo (la vía de reserva) y la bandeja en un directorio propio.
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed partial class ColocacionInterrumpidaTests : IAsyncLifetime
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(10);
        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_colocacion_{Guid.NewGuid():N}")).FullName;
        private readonly ConcurrentDictionary<string, IPAddress> _dns = new(StringComparer.Ordinal);
        private readonly FabricaFalsa _fabrica;
        private readonly FabricaFlujoFalsa _fabricaFlujo;
        private GestorSesiones? _gestor;
        private OpcionesNativeSsh? _opciones;
        private Action? _alFallarFlujo;
        private Func<string, RespuestaFalsa?>? _guionExtra;
        private bool _isFlujoSoportado;

        public ColocacionInterrumpidaTests()
        {
            _fabrica = new(comando => _guionExtra?.Invoke(comando) ?? Guion(comando));
            _fabricaFlujo = new(_fabrica, () => _isFlujoSoportado, () => _alFallarFlujo?.Invoke());
            File.WriteAllText(Path.Combine(_directorio, "config"), "Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.7\nHost *\n  User ana\n");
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

        // La preparación de la subida, como la lee el lanzador del terminal (sin el entrecomillado de un 'eval').
        private const string AgujaPrepararSubida = "printf 'D %s %s\\n' '";

        private static RespuestaFalsa Guion(string comando) =>
            comando.Contains("printf '%s' \"$HOME\"", StringComparison.Ordinal) ? new("/home/ana", 0, IsSinMarcaLectura: true) :
            comando.Contains("pwd -P", StringComparison.Ordinal) ? MarcarDirectorio(comando) :
            comando.Contains("cat -- \"$ruta\" | base64", StringComparison.Ordinal) ? EnmarcarBase64(comando, "hola\n"u8.ToArray()) :
            comando.Contains(AgujaPrepararSubida, StringComparison.Ordinal) ? DirectorioDeSubida(comando) :
            new("ok\n");

        private static RespuestaFalsa DirectorioDeSubida(string comando)
        {
            int posicion = comando.IndexOf(AgujaPrepararSubida, StringComparison.Ordinal) + AgujaPrepararSubida.Length;
            return new($"D {comando[posicion..(posicion + 32)]} /tmp/ns-ana/subidas\n");
        }

        private static RespuestaFalsa EnmarcarBase64(string comando, byte[] bytes)
        {
            int posicion = comando.IndexOf("INICIO ", StringComparison.Ordinal) + "INICIO ".Length;
            string id = comando[posicion..(posicion + 32)];
            return new($"__NS_B64_INICIO_{id}__\n{Convert.ToBase64String(bytes)}\n__NS_B64_FIN_{id}__ {bytes.Length}\n", 0);
        }

        private static RespuestaFalsa MarcarDirectorio(string comando)
        {
            const string Formato = "__NS_CWD_%s__ %s\\n' ";
            int posicion = comando.IndexOf(Formato, StringComparison.Ordinal) + Formato.Length;
            int inicioRuta = comando.IndexOf("ruta='", StringComparison.Ordinal) + "ruta='".Length;
            string pedida = comando[inicioRuta..comando.IndexOf('\'', inicioRuta)];
            string resuelta = pedida.StartsWith('/') ? pedida : $"/proyecto/a/{pedida}";
            return new($"__NS_CWD_{comando[posicion..(posicion + 32)]}__ {Convert.ToBase64String(Encoding.UTF8.GetBytes(resuelta))}\n");
        }

        private static string ExtraerIdMarcasEscritura(string comando)
        {
            const string Aguja = "marca=";
            int inicio = comando.IndexOf(Aguja, StringComparison.Ordinal) + Aguja.Length;
            return comando.Substring(inicio, 32);
        }

        private Task<IPAddress[]> ResolverFalso(string nombre, CancellationToken _) =>
            _dns.TryGetValue(nombre, out IPAddress? ip) ? Task.FromResult(new[] { ip }) : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));

        private HerramientasSsh Crear(string soloLectura = "10.0.0.5", bool isConConfiguracion = false, Func<string, Task>? antesDeEncolarReemplazo = null, Func<string, long, Task>? antesDeOrdenPorElShell = null, int tamanoTrozo = 8 * 1024 * 1024, TimeSpan? plazoOrdenPorElShell = null, Func<Task>? antesDeInstantanea = null, Func<Task>? antesDeColocar = null, TimeSpan pausaEntreTrozos = default, TimeSpan? timeoutForzado = null, Action? trasComprobarSesionSetCwd = null, Func<Peticion, Task>? trasFinalizar = null)
        {
            _ = DestinosSoloLectura.TryParsear(soloLectura, out DestinosSoloLectura destinos, out string? error, ResolverFalso).Should().BeTrue(error);
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                SoloLectura = destinos,
                SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(ResolverFalso),
                ConfiguracionSsh = isConConfiguracion ? Path.Combine(_directorio, "config") : null,
                TamanoTrozoTransferencia = tamanoTrozo,
                EsperaTrasCtrlC = TimeSpan.FromMilliseconds(200)
            };
            _opciones = opciones;
            IResolutorDestino? resolutor = isConConfiguracion ? new ResolutorConfiguracionSsh(opciones, NullLogger<ResolutorConfiguracionSsh>.Instance) : null;
            _gestor = new GestorSesiones(_fabricaFlujo, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, resolutor);
            return new HerramientasSsh(_gestor, opciones)
            {
                AntesDeEncolarReemplazoPrueba = antesDeEncolarReemplazo,
                AntesDeOrdenPorElShellPrueba = antesDeOrdenPorElShell,
                PlazoOrdenPorElShellPrueba = plazoOrdenPorElShell,
                AntesDeInstantaneaVolcadoPrueba = antesDeInstantanea,
                AntesDeColocarSubidaPrueba = antesDeColocar,
                PausaEntreTrozos = pausaEntreTrozos,
                TimeoutForzado = timeoutForzado,
                TrasComprobarSesionSetCwdPrueba = trasComprobarSesionSetCwd,
                TrasFinalizarHerramientaPrueba = trasFinalizar
            };
        }

        private ContenidoVolcado Volcar(int bytes, out RequestContext<CallToolRequestParams> contexto)
        {
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(Path.Combine(_directorio, "bandeja"), _directorio, "ana"), 1024);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"x\",\"ruta\":\"rel.txt\",\"contenido\":{JsonSerializer.Serialize(new string('x', bytes))}}}}}}}");
            int longitud = mensaje.Length;
            ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
            contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(9), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(9));
            return volcado;
        }


        // Respuestas del guion a la preparación y a la comprobación de una subida de 'datos' por canales exec.
        private static RespuestaFalsa? PrepararYComprobar(string comando, byte[] datos)
        {
            string sha = Convert.ToHexStringLower(SHA256.HashData(datos));
            const string Aguja = "printf 'D %s %s\\n' '";
            if (comando.Contains(Aguja, StringComparison.Ordinal))
            {
                int pos = comando.IndexOf(Aguja, StringComparison.Ordinal) + Aguja.Length;
                return new RespuestaFalsa($"D {comando.Substring(pos, 32)} /tmp/ns-ana/subidas\nH sha256sum\nT 0 {datos.Length} {sha}\n", 0, IsSinMarcaLectura: true);
            }

            return comando.Contains("printf 'S %s\\n' \"$tam\"", StringComparison.Ordinal)
                ? new RespuestaFalsa($"H sha256sum\nS {datos.Length}\nW {sha}\n", 0, IsSinMarcaLectura: true)
                : null;
        }

        // Hasta que la petición de la colocación de 'ruta' tiene en su salida los 'bytes' de anuncios del guion (el bash falso
        // los escribe después de responder al guion): así se corta con lo anunciado ya leído. La ruta no va en el comando de la
        // petición (va en los argumentos que lee el lanzador): se busca por lo que muestra ssh_status.
        private Task EsperarAnunciosAsync(string ruta, int bytes) =>
            EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarPeticiones().Any(p => p.Descripcion.Contains(ruta, StringComparison.Ordinal) && p.Salida.Longitud >= bytes), Limite);

        private byte[] EnBandeja(string nombre, string texto)
        {
            BandejaLocal.Crear(Path.Combine(_directorio, "bandeja"), _directorio, "ana").Asegurar();
            byte[] datos = Encoding.UTF8.GetBytes(texto);
            File.WriteAllBytes(Path.Combine(_directorio, "bandeja", "send", nombre), datos);
            return datos;
        }

        // ssh_cancel con la colocación en el sitio a medias y sin poder restaurar: el error dice cómo quedó el archivo y dónde
        // están la copia del original y el contenido nuevo.
        [Fact]
        public async Task Subida_CanceladaColocandoEnElSitio_DiceComoQuedoElArchivoYDondeEstaLaCopia()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear();
            byte[] datos = EnBandeja("origen.txt", "contenido-nuevo\n");
            TaskCompletionSource<int> colocacionEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (PrepararYComprobar(comando, datos) is { } respuesta)
                    return respuesta;
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/app.conf"))
                    return null;

                string id = ExtraerIdMarcasEscritura(comando);
                string anuncios = $"__NS_W_{id}__ verificacion sha256\n__NS_W_{id}__ candado tomado\n__NS_W_{id}__ tmp {Convert.ToBase64String("/srv/.app.conf.tmp.111111"u8)}\n__NS_W_{id}__ copia {Convert.ToBase64String("/srv/.app.conf.orig.222222"u8)}\n__NS_W_{id}__ fase escribiendo\n__NS_W_{id}__ fase restaurando\n__NS_W_{id}__ fase fallido\n";
                _ = colocacionEnCurso.TrySetResult(Encoding.UTF8.GetByteCount(anuncios));
                return new RespuestaFalsa(anuncios, 130, ComportamientoFalsoEnum.Colgado);
            };

            ResultadoComando subida = await herramientas.SubirArchivoAsync("ventana.ejemplo", "origen.txt", "/srv/app.conf", overwrite: true, esperarSegundos: 0).ComoComando();
            await EsperarAnunciosAsync("/srv/app.conf", await colocacionEnCurso.Task.WaitAsync(Limite));
            _ = await herramientas.CancelarAsync(subida.Id);
            await _gestor!.BuscarPeticion(subida.Id).Finalizacion.WaitAsync(Limite);
            // La salida entera desde el principio: ssh_cancel ya dio una parte, y sin desdeByte se seguiría desde ahí.
            ResultadoComando final = await herramientas.LeerSalidaAsync(subida.Id, desdeByte: 0).ComoComando();

            _ = final.Salida.Should().Contain("Subida cancelada (ssh_cancel).").And.Contain("quedó a medio escribir y no se pudo restaurar")
                .And.Contain("/srv/.app.conf.orig.222222").And.Contain("/srv/.app.conf.tmp.111111");
        }

        // Una subida con ruta relativa, sin ssh_set_cwd y sin shell abierto todavía: la ruta se resuelve con el $HOME que captura
        // el shell al abrirse (se abre antes, sin enviarle nada), no leyendo $HOME por un canal exec; la colocación recibe la
        // absoluta.
        [Fact]
        public async Task SubidaRelativaSinShell_AbreElShellYResuelveConSuHomeSinLeerloPorCanal()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear();
            byte[] datos = EnBandeja("origen_rel.txt", "relativo\n");
            _guionExtra = comando => PrepararYComprobar(comando, datos);

            // Act
            ResultadoComando subida = await herramientas.SubirArchivoAsync("ventana.ejemplo", "origen_rel.txt", "rel.conf", esperarSegundos: 0).ComoComando();
            await _gestor!.BuscarPeticion(subida.Id).Finalizacion.WaitAsync(Limite);

            // Assert
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => ConexionFalsa.IsPrimerArgumento(c, "/home/ana/rel.conf"), "la colocación recibe la ruta absoluta");
            _ = _fabrica.Ultima.ComandosExec.Select(NativeSsh.Test.Utilidades.Procesos.ScriptExec.Decodificar).Should().NotContain(c => FabricaFalsa.IdBloqueHome(c) != null, "no se lee $HOME por un canal exec");
        }

        // El plazo vence con el archivo ya colocado: el error lo dice y no que lo subido siga para reanudar.
        [Fact]
        public async Task Subida_PlazoConElArchivoYaColocado_NoDiceQueFalloNiQueLoSubidoSigueParaReanudar()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear();
            byte[] datos = EnBandeja("origen2.txt", "contenido-colocado\n");
            _guionExtra = comando =>
            {
                if (PrepararYComprobar(comando, datos) is { } respuesta)
                    return respuesta;
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/colocado.conf"))
                    return null;

                string id = ExtraerIdMarcasEscritura(comando);
                string anuncios = $"__NS_W_{id}__ verificacion sha256\n__NS_W_{id}__ candado tomado\n__NS_W_{id}__ tmp {Convert.ToBase64String("/srv/.colocado.conf.tmp.333333"u8)}\n__NS_W_{id}__ fase colocado\n";
                return new RespuestaFalsa(anuncios, 130, ComportamientoFalsoEnum.Colgado);
            };

            // El shell, abierto antes: el plazo de 1 s es para la colocación colgada, no para abrir en frío la sesión y el shell
            // (con la carga de la suite se gastaba ahí y el error no llegaba a decir lo de la colocación).
            _ = await herramientas.EjecutarAsync("ventana.ejemplo", "true", esperarSegundos: 10).ComoComando();
            NativeSshException ex = (await FluentActions.Awaiting(() => herramientas.SubirArchivoAsync("ventana.ejemplo", "origen2.txt", "/srv/colocado.conf", overwrite: true, timeoutSegundos: 1, esperarSegundos: 10).ComoComando()).Should().ThrowAsync<NativeSshException>()).Which;

            _ = ex.Message.Should().Contain("'/srv/colocado.conf' ya tiene el contenido nuevo completo")
                .And.NotContain("Lo subido se conserva").And.NotContain("para reanudar");
            _ = _gestor!.ObtenerSesion("ventana.ejemplo").ParcialesRemotos.Should().BeEmpty("el temporal de una subida ya colocada no se guarda para reanudar");
        }

        // El plazo vence con el archivo ya colocado y, mientras, la dirección de la conexión pasa a solo lectura
        // (ssh_set_readonly): el temporal no se borra en ella y el error dice por qué pudo quedar.
        [Fact]
        public async Task Subida_PlazoConElArchivoYaColocadoYLaConexionEnSoloLectura_DicePorQueNoSeBorro()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear();
            byte[] datos = EnBandeja("origen_sl.txt", "contenido-colocado\n");
            _guionExtra = comando =>
            {
                if (PrepararYComprobar(comando, datos) is { } respuesta)
                    return respuesta;
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/colocado_sl.conf"))
                    return null;

                _ = _opciones!.SoloLecturaEnSesion.TryAnadir("10.0.0.9", out _, "10.0.0.9");
                string id = ExtraerIdMarcasEscritura(comando);
                string anuncios = $"__NS_W_{id}__ verificacion sha256\n__NS_W_{id}__ candado tomado\n__NS_W_{id}__ tmp {Convert.ToBase64String("/srv/.colocado_sl.conf.tmp.777777"u8)}\n__NS_W_{id}__ fase colocado\n";
                return new RespuestaFalsa(anuncios, 130, ComportamientoFalsoEnum.Colgado);
            };

            // El shell, abierto antes: el plazo de 1 s es para la colocación colgada, no para abrir en frío la sesión y el shell
            // (con la carga de la suite se gastaba ahí y el error no llegaba a decir lo de la colocación).
            _ = await herramientas.EjecutarAsync("ventana.ejemplo", "true", esperarSegundos: 10).ComoComando();
            NativeSshException ex = (await FluentActions.Awaiting(() => herramientas.SubirArchivoAsync("ventana.ejemplo", "origen_sl.txt", "/srv/colocado_sl.conf", overwrite: true, timeoutSegundos: 1, esperarSegundos: 10).ComoComando()).Should().ThrowAsync<NativeSshException>()).Which;

            _ = ex.Message.Should().Contain("'/srv/colocado_sl.conf' ya tiene el contenido nuevo completo")
                .And.Contain("pudo quedar en el servidor").And.Contain("va a un destino de solo lectura y native_ssh no borra nada en él");
        }

        // ssh_disconnect con el archivo de una subida ya colocado: el error no empieza diciendo que la subida falló (haría creer
        // que no se tocó), dice cómo quedó el archivo y no que lo subido siga para reanudar.
        [Fact]
        public async Task Subida_DisconnectConElArchivoYaColocado_NoDiceQueFallo()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear();
            byte[] datos = EnBandeja("origen3.txt", "contenido-colocado\n");
            TaskCompletionSource<int> colocacionEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (PrepararYComprobar(comando, datos) is { } respuesta)
                    return respuesta;
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/subida.conf"))
                    return null;

                string id = ExtraerIdMarcasEscritura(comando);
                string anuncios = $"__NS_W_{id}__ verificacion sha256\n__NS_W_{id}__ candado tomado\n__NS_W_{id}__ tmp {Convert.ToBase64String("/srv/.subida.conf.tmp.555555"u8)}\n__NS_W_{id}__ fase colocado\n";
                _ = colocacionEnCurso.TrySetResult(Encoding.UTF8.GetByteCount(anuncios));
                return new RespuestaFalsa(anuncios, 130, ComportamientoFalsoEnum.Colgado);
            };

            ResultadoComando subida = await herramientas.SubirArchivoAsync("ventana.ejemplo", "origen3.txt", "/srv/subida.conf", overwrite: true, esperarSegundos: 0).ComoComando();
            await EsperarAnunciosAsync("/srv/subida.conf", await colocacionEnCurso.Task.WaitAsync(Limite));
            _ = await herramientas.DesconectarAsync("ventana.ejemplo");
            await _gestor!.BuscarPeticion(subida.Id).Finalizacion.WaitAsync(Limite);
            ResultadoComando final = await herramientas.LeerSalidaAsync(subida.Id).ComoComando();

            _ = final.Salida.Should().StartWith("La subida se cortó durante la colocación.").And.Contain("'/srv/subida.conf' ya tiene el contenido nuevo completo")
                .And.NotContain("falló").And.NotContain("para reanudar");
        }

        // ssh_cancel con el archivo de una subida ya colocado y la conexión de la sesión viva, pero el borrado del temporal sale
        // con un código distinto de 0 (un 'rm' que falla; el temporal es el que anunció la preparación): el temporal pudo quedar, y el error no dice que la conexión cayó ni que
        // la sesión se cerró (las dos siguen). Es el camino de TemporalQuizaQueda con la sesión conectada.
        [Fact]
        public async Task Subida_CanceladaConElArchivoYaColocadoYElBorradoFalla_PudoQuedarSinDecirQueCayo()
        {
            // Arrange
            const string Temporal = "/srv/.quiza.conf.tmp.777777";
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear();
            byte[] datos = EnBandeja("origen_quiza.txt", "contenido-colocado\n");
            TaskCompletionSource<int> colocacionEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int borrados = 0;
            _guionExtra = comando =>
            {
                if (PrepararYComprobar(comando, datos) is { } respuesta)
                    return respuesta;
                if (IsBorradoDelTemporal(comando))
                {
                    _ = Interlocked.Increment(ref borrados);
                    return new RespuestaFalsa(string.Empty, 1);
                }
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/quiza.conf"))
                    return null;

                string id = ExtraerIdMarcasEscritura(comando);
                string anuncios = $"__NS_W_{id}__ verificacion sha256\n__NS_W_{id}__ candado tomado\n__NS_W_{id}__ tmp {Convert.ToBase64String(Encoding.UTF8.GetBytes(Temporal))}\n__NS_W_{id}__ fase colocado\n";
                _ = colocacionEnCurso.TrySetResult(Encoding.UTF8.GetByteCount(anuncios));
                return new RespuestaFalsa(anuncios, 130, ComportamientoFalsoEnum.Colgado);
            };

            ResultadoComando subida = await herramientas.SubirArchivoAsync("ventana.ejemplo", "origen_quiza.txt", "/srv/quiza.conf", overwrite: true, esperarSegundos: 0).ComoComando();
            await EsperarAnunciosAsync("/srv/quiza.conf", await colocacionEnCurso.Task.WaitAsync(Limite));

            // Act
            _ = await herramientas.CancelarAsync(subida.Id);
            await _gestor!.BuscarPeticion(subida.Id).Finalizacion.WaitAsync(Limite);
            ResultadoComando final = await herramientas.LeerSalidaAsync(subida.Id, desdeByte: 0).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = borrados.Should().Be(1, "precondición: el borrado del temporal se pidió por el canal de control y falló");
            _ = _fabrica.Ultima!.IsConectada.Should().BeTrue("precondición: la conexión de la sesión sigue viva");
            _ = final.Salida.Should().Contain("'/srv/quiza.conf' ya tiene el contenido nuevo completo")
                .And.Contain(") pudo quedar en el servidor: la colocación se cortó con el archivo ya colocado, antes o después de borrarlo.")
                .And.Contain("ssh_status lo lista")
                .And.NotContain("cayó", "la conexión de la sesión sigue viva").And.NotContain("ya se cerró", "la sesión sigue abierta");
        }


        // ssh_disconnect con el archivo de una escritura volcada ya colocado: no se dice que el temporal siga en el servidor (el
        // script lo borra justo después de colocar): pudo quedar.
        [Fact]
        public async Task EscrituraVolcada_DisconnectConElArchivoYaColocado_NoDiceQueElTemporalSigue()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear();
            TaskCompletionSource<int> colocacionEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/volcado.conf"))
                    return null;

                string id = ExtraerIdMarcasEscritura(comando);
                string anuncios = $"__NS_W_{id}__ verificacion sha256\n__NS_W_{id}__ candado tomado\n__NS_W_{id}__ tmp {Convert.ToBase64String("/srv/.volcado.conf.tmp.444444"u8)}\n__NS_W_{id}__ fase colocado\n";
                _ = colocacionEnCurso.TrySetResult(Encoding.UTF8.GetByteCount(anuncios));
                return new RespuestaFalsa(anuncios, 130, ComportamientoFalsoEnum.Colgado);
            };

            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
            Task<ResultadoEscritura> tarea = herramientas.EscribirArchivoAsync("ventana.ejemplo", "/srv/volcado.conf", volcado.Marca, overwrite: true, contexto: contexto);
            await EsperarAnunciosAsync("/srv/volcado.conf", await colocacionEnCurso.Task.WaitAsync(Limite));
            _ = await herramientas.DesconectarAsync("ventana.ejemplo");

            NativeSshException ex = (await FluentActions.Awaiting(() => tarea).Should().ThrowAsync<NativeSshException>()).Which;

            _ = ex.Message.Should().Contain("'/srv/volcado.conf' ya tiene el contenido nuevo completo")
                .And.NotContain("No se pudo borrar lo subido").And.NotContain("Sigue en ese servidor")
                .And.Contain("pudo quedar en el servidor");
        }

        // La conexión de la sesión cae con el archivo de una escritura volcada ya colocado: el temporal no se borra (native_ssh no
        // vuelve a conectar para eso), pudo quedar, y el error dice además que la conexión cayó.
        [Fact]
        public async Task EscrituraVolcada_LaConexionCaeConElArchivoYaColocado_DiceQueCayo()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear();
            TaskCompletionSource<int> colocacionEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/caido.conf"))
                    return null;

                string id = ExtraerIdMarcasEscritura(comando);
                string anuncios = $"__NS_W_{id}__ verificacion sha256\n__NS_W_{id}__ candado tomado\n__NS_W_{id}__ tmp {Convert.ToBase64String("/srv/.caido.conf.tmp.666666"u8)}\n__NS_W_{id}__ fase colocado\n";
                _ = colocacionEnCurso.TrySetResult(Encoding.UTF8.GetByteCount(anuncios));
                return new RespuestaFalsa(anuncios, 130, ComportamientoFalsoEnum.Colgado);
            };

            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
            Task<ResultadoEscritura> tarea = herramientas.EscribirArchivoAsync("ventana.ejemplo", "/srv/caido.conf", volcado.Marca, overwrite: true, contexto: contexto);
            await EsperarAnunciosAsync("/srv/caido.conf", await colocacionEnCurso.Task.WaitAsync(Limite));
            _fabrica.Ultima!.Caer();

            NativeSshException ex = (await FluentActions.Awaiting(() => tarea.WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;

            _ = ex.Message.Should().Contain("'/srv/caido.conf' ya tiene el contenido nuevo completo").And.Contain("pudo quedar en el servidor")
                .And.Contain("antes o después de borrarlo, y la conexión de la sesión con ana@ventana.ejemplo:22 cayó.");
        }

        private sealed class FabricaFlujoFalsa(FabricaFalsa interna, Func<bool> isSoportado, Action alFallarFlujo) : IFabricaConexion
        {
            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new ConexionFlujoFalsa(await interna.ConectarAsync(destino, cancellationToken), isSoportado, alFallarFlujo);
        }

        private sealed class ConexionFlujoFalsa(IConexionSsh interna, Func<bool> isSoportado, Action alFallarFlujo) : IConexionSsh
        {
            public bool IsConectada => interna.IsConectada;
            public IPAddress? DireccionRemota => interna.DireccionRemota;
            public bool IsServidorWindows => interna.IsServidorWindows;
            public string? HuellaHost => interna.HuellaHost;
            public ICanalShell AbrirShell(bool isSinPerfil) => interna.AbrirShell(isSinPerfil);
            public ICanalSftp AbrirSftp() => throw new SubsistemaRechazadoException("sftp", new InvalidOperationException());
            public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);

            public async Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
            {
                if (!isSoportado())
                {
                    alFallarFlujo();
                    throw new CanalRechazadoException("MaxSessions");
                }

                if (entrada is not null)
                {
                    byte[] buffer = new byte[4096];
                    int leidos;
                    while ((leidos = await entrada.ReadAsync(buffer, cancellationToken)) > 0)
                        alAvanzar(leidos);
                }

                ResultadoCanalExec resultado = await interna.EjecutarExecAsync(comando, 16 * 1024 * 1024, alConfirmarseApertura, cancellationToken);
                if (salida is not null && !resultado.Salida.IsEmpty)
                    salida.Write(resultado.Salida.Span);
                return resultado with { Salida = ReadOnlyMemory<byte>.Empty, BytesFlujo = resultado.Salida.Length };
            }

            public void Dispose() => interna.Dispose();
        }
    }
}

using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Protocol;
using NativeSsh;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Seguridad;
using NativeSsh.Sistema;
using NativeSsh.Transporte;

// En Linux, antes que nada más (también en --resolver-interno y --version): proceso no volcable (PR_SET_DUMPABLE = 0). Si
// el sistema no lo deja, o con el interruptor de las pruebas, solo el servidor lo dice, en su salida de errores (abajo): el
// hijo de resolución y --version no escriben en ella.
string? avisoVolcados = ProteccionMemoria.DesactivarVolcados();

// El modo interno de la resolución en un proceso aparte (en Linux: ResolutorEnProceso), antes que nada más.
if (ResolucionPorFamilia.TryEjecutarModoInterno(args, out int codigoInterno))
    return codigoInterno;

// '--version' sola: el nombre y la versión de serverInfo, sin arrancar el servidor ni leer nada más (ni las variables).
if (OpcionesArranque.IsPeticionVersion(args))
{
    Console.Out.WriteLine(IdentidadServidor.TextoVersion);
    return 0;
}

Arranque.PrepararSalidaDeErrores();

if (avisoVolcados is not null)
    Arranque.EscribirError(avisoVolcados);

if (!OpcionesArranque.TryParsear(args, Environment.GetEnvironmentVariable("NATIVE_SSH_PUERTO_HTTP"), out OpcionesArranque arranque, out string? error))
{
    Arranque.EscribirError(error);
    return 2;
}

// Una entrada de NATIVE_SSH_SOLO_LECTURA que no se entiende impide arrancar: se comprueba aquí para salir con el mensaje,
// sin el volcado de pila de la excepción que lanzaría OpcionesNativeSsh.DesdeEntorno al registrar los servicios.
if (!DestinosSoloLectura.TryParsear(Environment.GetEnvironmentVariable(DestinosSoloLectura.Variable), out _, out string? errorSoloLectura))
{
    Arranque.EscribirError(errorSoloLectura);
    return 2;
}

if (!DestinosSoloLectura.TryParsearActivo(Environment.GetEnvironmentVariable(DestinosSoloLectura.VariableActivo), out _, out string? errorActivo))
{
    Arranque.EscribirError(errorActivo);
    return 2;
}

if (!arranque.IsHttp)
{
    // stdout es el canal MCP: nada más puede escribir en él. Los logs van a stderr.
    HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { Args = args });
    Arranque.ConfigurarLogs(builder.Logging);
    // El transporte stdio es propio (TransporteStdio): lee bytes, sin un string por línea (los secretos de ssh_input no dejan
    // copias), y anota el orden en que llegan las llamadas antes de que el SDK las reparta en tareas sin orden (p. ej.,
    // ssh_set_cwd y una lectura relativa del mismo turno). WithStdioServerTransport registra lo que el SDK necesita para una
    // sola sesión, y su transporte se sustituye por el propio antes de crearse. La salida, stdout sin búfer: el transporte
    // escribe cada mensaje entero, con su salto, en una escritura. Con la vida del host, el transporte se cierra al pararse el
    // servidor (SIGTERM) y, tras cerrarse stdin, lo para cuando se agota su tope (TransporteStdio.TopeCierre).
    LlegadasPeticiones llegadas = new(TimeProvider.System);
    _ = Arranque.RegistrarServicios(builder.Services, llegadas).WithStdioServerTransport();
    _ = builder.Services.Replace(ServiceDescriptor.Singleton<ITransport>(servicios => new TransporteStdio(Console.OpenStandardInput(), Console.OpenStandardOutput(), llegadas, servicios.GetService<ILoggerFactory>(), servicios.GetRequiredService<SecretosEntrantes>(), servicios.GetRequiredService<ContenidosEntrantes>(), servicios.GetRequiredService<IHostApplicationLifetime>())));
    IHost host = builder.Build();
    PoolFijado.Registro = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("NativeSsh.Buffers.PoolFijado");
    TareasAbandonadas.Registro = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("NativeSsh.Comun.TareasAbandonadas");
    Arranque.CerrarSesionesAlPararse(host.Services);
    await host.RunAsync();
    return 0;
}

// Sin token no se arranca el modo HTTP (TokenHttp); el modo stdio no lo lee. En Windows no se puede comprobar que el fichero
// sea solo de su dueño y el modo HTTP no se ofrece en ninguna de sus formas: no arranca, tampoco con el token en la variable.
TokenHttp? token = null;
string? errorToken = "El modo HTTP solo está disponible en Linux y macOS: en Windows no arranca, venga el token de NATIVE_SSH_TOKEN_HTTP o de un fichero.";
if (!OperatingSystem.IsWindows() && !TokenHttp.TryCargar(Environment.GetEnvironmentVariable, out token, out errorToken))
    token = null;

if (token is null)
{
    Arranque.EscribirError(errorToken);
    return 2;
}

TokenHttp tokenHttp = token;

// Todos los clientes HTTP comparten el mismo GestorSesiones: mismas sesiones SSH y mismo cupo de ufw.
WebApplicationBuilder web = Arranque.CrearConstructorHttp();
Arranque.ConfigurarLogs(web.Logging);
// La entrada de cada conexión se pone a cero en cuanto Kestrel la consume (EntradaConexionBorrable).
web.WebHost.ConfigureKestrel(kestrel =>
{
    // El cuerpo más grande que se admite, el mismo que una línea de stdio (64 MiB, TransporteStdio.MaxBytesLinea): un
    // ssh_write_file con un contenido grande (ContenidosEntrantes). El de Kestrel por defecto es 30 MB.
    kestrel.Limits.MaxRequestBodySize = TransporteStdio.MaxBytesLinea;
    if (arranque.Modo == ModoTransporteEnum.HttpTodasLasInterfaces)
        kestrel.ListenAnyIP(arranque.Puerto, ConEntradaBorrable);
    else
        kestrel.ListenLocalhost(arranque.Puerto, ConEntradaBorrable);
});
_ = Arranque.ConTransporteHttp(Arranque.RegistrarServicios(web.Services));
FabricaPoolMemoriaBorrable.Envolver(web.Services);

WebApplication app = web.Build();
PoolFijado.Registro = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("NativeSsh.Buffers.PoolFijado");
TareasAbandonadas.Registro = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("NativeSsh.Comun.TareasAbandonadas");
Arranque.CerrarSesionesAlPararse(app.Services);
ContenidosEntrantes contenidos = app.Services.GetRequiredService<ContenidosEntrantes>();
contenidos.FijarLogger(app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("NativeSsh.Transporte"));
if (arranque.Modo == ModoTransporteEnum.HttpLoopback)
    _ = app.Use(async (context, next) =>
    {
        string host = context.Request.Host.Host;
        if (!EsHostLoopbackValido(host))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Bad Request: Host no permitido.").ConfigureAwait(false);
            return;
        }

        await next().ConfigureAwait(false);
    });

// Todas las peticiones (POST, GET del flujo SSE, DELETE de la sesión) llevan el token. El rechazo no dice nada del token
// presentado, ni en la respuesta ni en el log (solo si faltaba la cabecera o no coincidía, y desde dónde). El log de rechazos
// tiene tope (LimitadorAvisos): una ráfaga de peticiones no lo llena.
LimitadorAvisos avisosRechazo = new(10, TimeSpan.FromMinutes(1), TimeProvider.System);
_ = app.Use(async (context, next) =>
{
    string? cabecera = context.Request.Headers.Authorization;
    if (!tokenHttp.IsValido(cabecera))
    {
        bool isSinCabecera = string.IsNullOrEmpty(cabecera);
        if (avisosRechazo.TryRegistrar(out int omitidos))
        {
            if (omitidos > 0)
                app.Logger.PeticionesHttpRechazadasOmitidas(omitidos, avisosRechazo.Maximo);
            app.Logger.PeticionHttpRechazada(context.Connection.RemoteIpAddress?.ToString() ?? "desconocido", isSinCabecera ? "sin cabecera Authorization" : "token incorrecto");
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = "Bearer realm=\"native_ssh\"";
        await context.Response.WriteAsync(isSinCabecera
            ? "Unauthorized: falta la cabecera 'Authorization: Bearer <token>' (el token de NATIVE_SSH_TOKEN_HTTP o NATIVE_SSH_TOKEN_HTTP_FICHERO)."
            : "Unauthorized: el token de la cabecera Authorization no es el configurado en el servidor.").ConfigureAwait(false);
        return;
    }

    await next().ConfigureAwait(false);
});

// Todos los POST, con el token ya comprobado: el cuerpo se lee a un array propio que se pone a cero (y los bloques de Kestrel,
// al copiarlos), y un mensaje con un nombre repetido se rechaza antes de llegar al SDK (FiltroEntradaHttp). Sin mirar la ruta
// a propósito: MapMcp la enruta sin distinguir mayúsculas y con barra final, y comparar el texto dejó pasar POST /MCP.
_ = app.Use((context, next) => FiltroEntradaHttp.ProcesarAsync(context, next, contenidos));

_ = app.MapMcp("/mcp");

try
{
    await app.StartAsync();
    if (arranque.Modo == ModoTransporteEnum.HttpTodasLasInterfaces)
        app.Logger.HttpInseguro(arranque.Puerto);
    else
        app.Logger.HttpLoopback(arranque.Puerto);

    await app.WaitForShutdownAsync();
    return 0;
}
catch (IOException ex)
{
    // Se dice en stderr y se sale con 1.
    DepuracionInterna.Escribir($"no se pudo iniciar el servidor HTTP en el puerto {arranque.Puerto}: {ex.GetType().Name}: {ex.Message}");
    Arranque.EscribirError($"Error al iniciar el servidor HTTP en el puerto {arranque.Puerto}: {ex.Message}");
    return 1;
}
finally
{
    // Como host.RunAsync por stdio: la aplicación se libera al salir, y con ella el gestor de sesiones (que espera a que termine
    // el cierre de las sesiones, lanzado al pararse) y las claves abiertas, que se ponen a cero. Antes WaitForShutdownAsync paraba
    // el host sin liberarlo, y con SIGTERM no se cerraba ninguna sesión ni se borraba su guardarSalida.
    await app.DisposeAsync();
}

static void ConEntradaBorrable(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions escucha) =>
    _ = escucha.Use(siguiente => conexion => EntradaConexionBorrable.ConEntradaBorrableAsync(conexion, siguiente));

static bool EsHostLoopbackValido(string? host) =>
    host is not null && (
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
        string.Equals(host, "[::1]", StringComparison.Ordinal) ||
        string.Equals(host, "::1", StringComparison.Ordinal));

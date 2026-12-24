using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Seguridad.Permisos;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Transporte;

namespace NativeSsh
{
    // Registro común a los dos transportes: el núcleo y las herramientas no saben si hablan por stdio o HTTP. Lo de cada
    // sistema va en Arranque.Windows.cs (solo se compila el del sistema para el que se compila: NativeSshSistema en
    // Directory.Build.props).
    public static partial class Arranque
    {
        // Las categorías propias (NativeSsh, la de app.Logger en --http, y NativeSsh.*): las únicas que bajan de Information
        // con NATIVE_SSH_NIVEL_LOG. Lista de permitidos: todas las demás (Kestrel, ASP.NET Core, el SDK de MCP, el host y
        // cualquier otra que llegue) se quedan en Information como mínimo, porque por debajo escriben lo que native_ssh no
        // controla: Kestrel, con una cabecera Authorization mal formada, mete la línea con el token en el detalle de su
        // BadHttpRequestException (Debug), y el SDK de MCP escribe en Trace cada mensaje JSON-RPC completo, con los argumentos
        // de las herramientas (el texto de ssh_input y el contenido de ssh_write_file) y sus respuestas. Antes solo el SDK
        // tenía suelo (Debug) y con Debug el token salía en el log.
        internal const string CategoriaPropia = "NativeSsh";

        // Kestrel, en Warning como mínimo: decide si construye el detalle de un 400 (la línea de la cabecera mal formada, con
        // el token) según tenga su categoría Information activa, aunque esa línea solo la registre en Debug. Medido con el AOT: con
        // Information, cada 400 deja dos strings UTF-16 con el
        // token; con Warning, ninguno. No escribe nada en Information que native_ssh necesite.
        internal const string CategoriaKestrel = "Microsoft.AspNetCore.Server.Kestrel";

        // Lo que necesita la salida de errores antes de que nada escriba en ella (los mensajes de arranque y los logs). Va lo
        // primero de Program.cs: el log de consola toma la salida de errores al crearse. Console.Error pasa a ser SalidaErrores,
        // que nunca espera a que se lea stderr (descarta lo que no cabe y lo dice), y lo que quede en ella al salir del proceso
        // se escribe, como mucho SalidaErrores.PlazoVaciado: la salida tampoco depende de que se lea stderr.
        public static void PrepararSalidaDeErrores()
        {
            PrepararSalidaDeErroresDelSistema();
            SalidaErrores salida = SalidaErrores.Crear();
            Console.SetError(salida);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => _ = salida.Vaciar(SalidaErrores.PlazoVaciado);
        }

        // Lo propio del sistema para el que se compila (sin fichero de ese sistema, nada).
        static partial void PrepararSalidaDeErroresDelSistema();

        public static void ConfigurarLogs(ILoggingBuilder logging)
        {
            LogLevel nivel = LeerNivelLog(Environment.GetEnvironmentVariable(VariableNivelLog), out string? aviso);
            if (aviso is not null)
                EscribirError(aviso);
            ConfigurarLogs(logging, nivel);
        }

        internal static void ConfigurarLogs(ILoggingBuilder logging, LogLevel nivel)
        {
            _ = logging.ClearProviders();
            _ = logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
            // El de consola, envuelto: cada línea se tapa con los secretos de ssh_input de las sesiones abiertas antes de
            // escribirse (ProveedorLogsTapado). Es el único proveedor (ClearProviders arriba).
            _ = logging.Services.Replace(ServiceDescriptor.Singleton<ILoggerProvider>(static servicios => new ProveedorLogsTapado(new ConsoleLoggerProvider(servicios.GetRequiredService<IOptionsMonitor<ConsoleLoggerOptions>>(), servicios.GetServices<ConsoleFormatter>()))));
            _ = logging.SetMinimumLevel(Max(nivel, LogLevel.Information));
            // Las reglas son solo estas dos, y ninguna que venga de una configuración: se quitan después de que la configuración
            // ponga las suyas. native_ssh ya no lee ninguna de .NET (CrearConstructorHttp); la leía en --http, y entonces una regla
            // de un proveedor concreto (que en Microsoft.Extensions.Logging gana siempre a las que no nombran proveedor, como la
            // de Kestrel) o con un comodín más largo que el nombre de Kestrel dejaba a Kestrel en Information.
            _ = logging.Services.PostConfigure<LoggerFilterOptions>(opciones =>
            {
                opciones.Rules.Clear();
                opciones.Rules.Add(new LoggerFilterRule(null, CategoriaPropia, nivel, null));
                opciones.Rules.Add(new LoggerFilterRule(null, CategoriaKestrel, Max(nivel, LogLevel.Warning), null));
            });
        }

        private static LogLevel Max(LogLevel nivel, LogLevel suelo) => nivel < suelo ? suelo : nivel;

        // Un mensaje del arranque (un aviso o el error con que no arranca) en la salida de errores. Con ella cerrada ('2>&-') o
        // abierta solo para leer no hay otro sitio donde decirlo, y se sigue igual: el aviso de PR_SET_DUMPABLE fallido promete
        // que native_ssh sigue arrancando, y un error de arranque sale con su propio código. Con '2>&-', .NET ocupa el
        // descriptor 2 al arrancar con /dev/urandom de solo lectura, y escribir en él lanza UnauthorizedAccessException (EBADF),
        // no IOException: antes solo se recogía esta, y el binario abortaba (134). Console.Error se toma dentro del try: con el
        // descriptor cerrado de verdad, crearlo ya lanza.
        internal static void EscribirError(string? mensaje) => EscribirError(static () => Console.Error, mensaje);

        // Lo mismo con otra salida (las pruebas, una que falla como la cerrada).
        internal static void EscribirError(Func<TextWriter> errores, string? mensaje)
        {
            try
            {
                errores().WriteLine(mensaje);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DepuracionInterna.Escribir($"no se pudo escribir en la salida de errores: {ex.GetType().Name}: {ex.Message}");
            }
        }

        public const string VariableNivelLog = "NATIVE_SSH_NIVEL_LOG";

        // El nivel de NATIVE_SSH_NIVEL_LOG: uno de los nombres de LogLevel (sin distinguir mayúsculas). Sin variable (o vacía),
        // Information. Un valor que no es uno de esos nombres (una errata, o un número, que Enum.TryParse aceptaba aunque no
        // fuera ningún nivel) no se descarta en silencio: Information y el aviso, que se escribe en stderr al arrancar.
        internal static LogLevel LeerNivelLog(string? valor, out string? aviso)
        {
            aviso = null;
            if (string.IsNullOrEmpty(valor))
                return LogLevel.Information;

            foreach (LogLevel nivel in Enum.GetValues<LogLevel>())
                if (string.Equals(nivel.ToString(), valor.Trim(), StringComparison.OrdinalIgnoreCase))
                    return nivel;

            aviso = $"{VariableNivelLog}='{valor}' no es un nivel de log (Trace, Debug, Information, Warning, Error, Critical o None): se usa Information.";
            DepuracionInterna.Escribir(aviso);
            return LogLevel.Information;
        }

        // El constructor del modo HTTP: el vacío, como el de stdio (Program), con Kestrel y las rutas, y con la carpeta del
        // binario como raíz. native_ssh escucha solo donde dicen sus argumentos y no lee nada de la configuración de ASP.NET: ni un
        // appsettings.json ni ASPNETCORE_…, DOTNET_URLS o Kestrel__… del entorno. CreateSlimBuilder la leía de la carpeta desde
        // la que se lanza: el appsettings.json de un proyecto web abría otra escucha (con --http, también en todas las
        // interfaces) o impedía arrancar, y se vigilaban con inotify todas las subcarpetas de esa carpeta.
        internal static WebApplicationBuilder CrearConstructorHttp()
        {
            WebApplicationBuilder web = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
            _ = web.WebHost.UseKestrelCore();
            _ = web.Services.AddRoutingCore();
            return web;
        }

        // El transporte HTTP, SIEMPRE sin estado (cada petición es su propia sesión), fijado aquí y no dejado al valor por
        // defecto del SDK: la seguridad de ssh_input por HTTP depende de ello. FiltroEntradaHttp deja el secreto apartado en
        // el flujo asíncrono de la petición (SecretosEntrantes.ActualHttp) y FiltroSecretos lo toma ahí, lo que solo vale
        // si el mensaje se procesa en el ExecutionContext de su propia petición. Lo comprueba MedidaFlujoHttpTests.
        public static IMcpServerBuilder ConTransporteHttp(IMcpServerBuilder constructor) =>
            constructor.WithHttpTransport(opciones => opciones.SessionMode = HttpServerSessionMode.Stateless);

        // Al empezar la parada del host (ApplicationStopping: por stdio, el tope del transporte tras cerrarse stdin, o SIGTERM o
        // SIGINT; por HTTP, SIGTERM o SIGINT), el cierre de las sesiones con su tope único (GestorSesiones.IniciarCierre), sin
        // esperar a que terminen los manejadores del SDK: el host los espera antes de liberar los servicios, y por HTTP la
        // aplicación ni se liberaba. El gestor se toma ya (crearlo no conecta nada), para que el aviso de la parada no tenga que
        // resolver nada: corre en el hilo del temporizador del transporte o en el de la señal, y no lanza.
        public static void CerrarSesionesAlPararse(IServiceProvider servicios)
        {
            GestorSesiones gestor = servicios.GetRequiredService<GestorSesiones>();
            _ = servicios.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(static estado => _ = ((GestorSesiones)estado!).IniciarCierre(), gestor);
        }

        // llegadas: el orden de llegada de las llamadas por stdio (LlegadasPeticiones); null por HTTP, donde no hay orden.
        public static IMcpServerBuilder RegistrarServicios(IServiceCollection servicios, LlegadasPeticiones? llegadas = null)
        {
            OpcionesNativeSsh opciones = OpcionesNativeSsh.DesdeEntorno();
            _ = servicios.AddSingleton(opciones);
            _ = servicios.AddSingleton(TimeProvider.System);
            _ = servicios.AddSingleton(new VerificadorHostConocido(opciones.RutasKnownHosts));
            // Los permisos locales de claves y known_hosts, y sus avisos: uno para la fábrica de conexiones y ssh_status.
            _ = servicios.AddSingleton(new PermisosArchivo());
            _ = servicios.AddSingleton<LimitadorConexiones>();
            _ = servicios.AddSingleton<RegistroPeticiones>();
            _ = servicios.AddSingleton<FabricaConexionSsh>();
            _ = servicios.AddSingleton<IFabricaConexion>(sp => sp.GetRequiredService<FabricaConexionSsh>());
            _ = servicios.AddSingleton<IResolutorDestino, ResolutorConfiguracionSsh>();
            _ = servicios.AddSingleton<GestorSesiones>();
            // Los secretos de ssh_input apartados en el transporte hasta que su llamada los toma (SecretosEntrantes).
            SecretosEntrantes secretos = new();
            _ = servicios.AddSingleton(secretos);
            // El 'contenido' grande de ssh_write_file, volcado en el transporte a la bandeja hasta que su llamada lo toma
            // (ContenidosEntrantes).
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName));
            _ = servicios.AddSingleton(contenidos);

            // El filtro de mensaje entrante: el texto de ssh_input con secreto=true sale del mensaje antes de que el SDK lo copie
            // (FiltroSecretos). Va en los dos transportes.
            return servicios
                .AddMcpServer(o =>
                {
                    o.ServerInfo = new() { Name = IdentidadServidor.Nombre, Version = IdentidadServidor.Version };
                    o.ServerInstructions = InstruccionesServidor.Texto;
                    // Por stdio, la cancelación de una llamada por el cliente suelta su llegada si aún no llegó al filtro
                    // (LlegadasPeticiones.Cancelar): la llegada ya no caduca por tiempo. El SDK llama a este manejador después de
                    // cancelar la petición.
                    if (llegadas is not null)
                        o.Handlers.NotificationHandlers = [new(ModelContextProtocol.Protocol.NotificationMethods.CancelledNotification, (notificacion, _) =>
                        {
                            llegadas.AlCancelar(notificacion);
                            return ValueTask.CompletedTask;
                        })];
                })
                .WithTools<HerramientasSsh>(ContextoJsonNativeSsh.OpcionesHerramientas)
                .WithMessageFilters(filtros =>
                {
                    // Con la traza interna, el primero: el id de la petición en cada línea (ContextoDepuracionInterna).
                    ContextoDepuracionInterna.RegistrarFiltroMensaje(filtros);
                    _ = filtros.AddIncomingFilter(siguiente => FiltroSecretos.Filtro(siguiente, secretos));
                    _ = filtros.AddIncomingFilter(contenidos.Filtro);
                })
                .WithRequestFilters(filtros =>
                {
                    // Con la traza interna, el destino de la llamada en cada línea (ContextoDepuracionInterna), antes que todo.
                    ContextoDepuracionInterna.RegistrarFiltroLlamada(filtros);
                    // La frontera de los secretos de ssh_input: envuelve todo lo demás, también los rechazos de los filtros que
                    // siguen (FiltroTapado).
                    _ = filtros.AddCallToolFilter(FiltroTapado.Filtro);
                    // El de las llegadas, el primero de los demás: también las llamadas que rechaza el validador terminan su
                    // llegada.
                    if (llegadas is not null)
                        _ = filtros.AddCallToolFilter(llegadas.Filtro);
                    _ = filtros.AddCallToolFilter(ValidadorArgumentos.Filtro);
                    _ = filtros.AddCallToolFilter(ContenidosEntrantes.FiltroRechazo);
                    // El último, justo antes de la herramienta: el instante de la llamada al entrar en ella (por HTTP, el que cuenta;
                    // FiltroInstanteDeEntrada).
                    _ = filtros.AddCallToolFilter(FiltroInstanteDeEntrada.Filtro);
                });
        }
    }
}

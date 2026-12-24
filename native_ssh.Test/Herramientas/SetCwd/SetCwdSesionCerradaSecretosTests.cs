using System.Diagnostics.CodeAnalysis;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Configuracion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SetCwd
{
    // ssh_set_cwd con su sesión cerrada en medio estando conectada (la vuelta a $HOME, la validación o la fijación) y otra sesión
    // del destino ya abierta por otra llamada: el error dice qué queda (ConsecuenciaCwd), y eso cita el directorio de trabajo de
    // la otra, que viene del servidor (pwd -P). Esa sesión no es de la llamada, así que su secreto solo se tapa porque la llamada
    // la anota al leerla (GestorSesiones.SesionConClave). Aquí el directorio de la otra lleva un secreto suyo, enviado después
    // (un ssh_input posterior): ni la respuesta ni el log lo llevan, tenga o no la sesión de la llamada un secreto propio (que el
    // cierre no libera hasta que la llamada termina). Los demás textos de error con OtraSesionException (el corte, la
    // sesión descartada y el reset cortado) solo citan el destino, que es un argumento del modelo.
    [Collection(ColeccionSecretosVivos.Nombre)]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class SetCwdSesionCerradaSecretosTests : IAsyncLifetime
    {
        private const string Destino = "ana@uno";
        private const string SecretoPropio = "Qw7-SecretoDeLaPrimera";
        private const string SecretoDeLaOtra = "Zq9-FisicoSecretoDeLaOtra";
        private readonly OpcionesNativeSsh _opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
        private readonly FabricaFalsa _fabrica = new(GuionDirectorio);
        private GestorSesiones _gestor = null!;
        private SecretosSesion? _secretosDeLaOtra;
        private Task<SesionCerrada[]>? _desconexion;

        public Task InitializeAsync()
        {
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        // Un ssh_disconnect de otra llamada cierra la sesión de esta (sale del gestor antes de su primera espera; no se le espera
        // aquí: con secretos, su cierre espera a que esta llamada termine) y, como otra llamada del modelo (fuera del contexto de
        // esta: su ContextoTapado no la anota), se crea la sesión nueva del destino con un directorio de trabajo que lleva un
        // secreto suyo.
        private async Task CerrarYAbrirOtra()
        {
            // La saca del gestor en su parte síncrona, bajo el candado, antes de su primera espera.
            _desconexion = _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino));
            Task otra;
            using (ExecutionContext.SuppressFlow())
            {
                otra = Task.Run(() =>
                {
                    SesionDeLlamada nueva = _gestor.Atar(_gestor.Entrar(Destino));
                    nueva.Sesion.FijarDirectorio("/srv/" + SecretoDeLaOtra);
                    _ = nueva.Sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoDeLaOtra));
                    _secretosDeLaOtra = nueva.Sesion.Secretos;
                });
            }

            await otra.WaitAsync(EsperasPrueba.LimiteShell).ConfigureAwait(false);
        }

        [Theory]
        [InlineData("vuelta", "", false)]
        [InlineData("validacion", "/var/www/proyecto", false)]
        [InlineData("fijacion", "/var/www/proyecto", false)]
        [InlineData("vuelta", "", true)]
        [InlineData("validacion", "/var/www/proyecto", true)]
        [InlineData("fijacion", "/var/www/proyecto", true)]
        public async Task OtraSesionAbiertaConSecretoEnSuDirectorio_NiLaRespuestaNiElLogLoLlevan(string paso, string ruta, bool isConSecretoPropio)
        {
            // Arrange: la sesión de la llamada, conectada y, si isConSecretoPropio, con su propio secreto.
            _ = await new HerramientasSsh(_gestor, _opciones).EjecutarAsync(Destino, "true", esperarSegundos: 10);
            SecretosSesion propios = _gestor.SesionConClave(_gestor.ParsearDestino(Destino).ClaveSesion)!.Secretos;
            if (isConSecretoPropio)
                _ = propios.Registrar(Encoding.UTF8.GetBytes(SecretoPropio));
            HerramientasSsh h = paso == "fijacion"
                ? new(_gestor, _opciones) { AntesDeEncolarFijacionPrueba = CerrarYAbrirOtra }
                : new(_gestor, _opciones) { AntesDeLaOrdenSetCwdPrueba = CerrarYAbrirOtra };

            // Act: por la frontera de las respuestas, como la hace el SDK; y el error que sale, en el log (el SDK registra el error
            // de la herramienta), con las dos sesiones ya liberadas (la de la llamada, al terminar su ssh_disconnect; la otra, por un
            // ssh_disconnect entre la respuesta y la línea del log): el proveedor ya no conoce sus secretos, así que la línea solo va
            // limpia si el error salió tapado.
            Exception? error = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(async () =>
            {
                _ = await h.FijarDirectorioAsync(Destino, ruta).ConfigureAwait(false);
                return new CallToolResult();
            }));
            _secretosDeLaOtra?.Liberar();
            SesionCerrada[] cerradas = await _desconexion!.WaitAsync(EsperasPrueba.LimiteShell);
            Captura captura = new();
            using (ProveedorLogsTapado proveedor = new(captura))
                proveedor.CreateLogger("ModelContextProtocol.Server.McpServer").Log(LogLevel.Error, new EventId(1), "Error en ssh_set_cwd", error, static (texto, _) => texto);

            // Assert
            string mensaje = error?.Message ?? string.Empty;
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>();
            _ = _secretosDeLaOtra.Should().NotBeNull("precondición: la otra sesión se abrió con su secreto");
            _ = cerradas.Should().ContainSingle("precondición: el ssh_disconnect cerró la sesión de la llamada");
            _ = mensaje.Should().Contain($"ya se abrió otra: el directorio de trabajo es /srv/{FiltroPrueba.Marca}, el de esa sesión nueva", "precondición: el error cita el directorio de la otra");
            _ = mensaje.Should().StartWith(paso == "fijacion" ? "No se ha fijado el directorio de trabajo: la sesión dejó de ser la del destino después de validarlo" : ruta.Length == 0 ? "No se ha restablecido el directorio de trabajo: no se ha enviado nada." : "No se ha fijado el directorio de trabajo: no se ha enviado nada.");

            _ = mensaje.Should().NotContain(SecretoDeLaOtra).And.NotContain(SecretoPropio);
            _ = _secretosDeLaOtra?.IsLiberado.Should().BeTrue("precondición: la otra sesión se liberó antes de la línea del log");
            _ = propios.IsLiberado.Should().BeTrue("precondición: la sesión de la llamada se liberó al terminar su ssh_disconnect, antes de la línea del log");
            (string linea, _) = captura.Lineas.Should().ContainSingle("precondición: la línea se escribe").Subject;
            _ = linea.Should().Contain("Error en ssh_set_cwd").And.NotContain(SecretoDeLaOtra).And.NotContain(SecretoPropio);
        }

        // El shell falso: la validación de ssh_set_cwd da el directorio marcado; lo demás, su eco.
        private static RespuestaFalsa GuionDirectorio(string comando)
        {
            const string Formato = "__NS_CWD_%s__ %s\\n' ";
            if (!comando.Contains("pwd -P", StringComparison.Ordinal))
                return comando == ConexionFalsa.ComandoFijacion ? new(string.Empty, 0) : new($"eco:{comando}\n", 0);

            int posicion = comando.IndexOf(Formato, StringComparison.Ordinal) + Formato.Length;
            string id = comando[posicion..(posicion + 32)];
            return new($"__NS_CWD_{id}__ {Convert.ToBase64String(Encoding.UTF8.GetBytes("/var/www/proyecto"))}\n", 0);
        }

        // Lo que recibe la consola (el texto formateado y, detrás, la excepción como la escribe ella).
        private sealed class Captura : ILoggerProvider
        {
            public List<(string Linea, Exception? Excepcion)> Lineas { get; } = [];

            public ILogger CreateLogger(string categoryName) => new Registrador(this);

            public void Dispose()
            {
            }

            private sealed class Registrador(Captura captura) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lock (captura.Lineas)
                        captura.Lineas.Add((formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception), exception));
                }
            }
        }
    }
}

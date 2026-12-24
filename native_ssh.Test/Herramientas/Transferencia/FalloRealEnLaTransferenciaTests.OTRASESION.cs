using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Configuracion;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // El final de una transferencia con dos sesiones abiertas: la de la transferencia y otra con un secreto que el servidor de la
    // primera repite en su texto. El fallo real de la conexión de un trabajador da el final aunque un ssh_disconnect llegue
    // después, y el error del servidor sftp de un trozo se cita con su punto; los dos pasan por el tapado con las sesiones
    // abiertas antes de escaparse, así que el secreto de la otra no sale, ni entero ni en parte, en la respuesta ni en el log
    // (que lo registra con la excepción entera, como el SDK). Un texto del servidor que acaba en el secreto acaba en la marca, y
    // detrás no va otro punto. Con la otra sesión registrada en los secretos vivos del proceso, la clase corre en su colección,
    // sin otras a la vez (como TextoServidorConLasAbiertasTests, que registra los mismos valores).
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed partial class FalloRealEnLaTransferenciaTests
    {
        private static readonly JsonSerializerOptions ComoLasRespuestas = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        // El secreto de la otra sesión (con lo que el escape cambia, o con el de la propia como principio) y el de la propia.
        public static TheoryData<string, string> SecretosDeLaOtra => new()
        {
            { "Qx7v\"Wz\u2028n-k9", "Propio-Lm4Vz" },
            { "DOM\\adm\u2028in9Z", "Propio-Lm4Vz" },
            { "hunter2-Qx-prod-2024", "hunter2-Qx" }
        };

        public static TheoryData<string, bool, string, string> ReconexionPorSecreto()
        {
            TheoryData<string, bool, string, string> casos = [];
            foreach (string herramienta in new[] { "subida", "bajada", "volcado" })
                foreach (bool isSftp in new[] { true, false })
                    foreach (object[] s in SecretosDeLaOtra)
                        casos.Add(herramienta, isSftp, (string)s[0], (string)s[1]);
            return casos;
        }

        // La reconexión de un trabajador falla de verdad con un texto del servidor que lleva el secreto de la otra sesión abierta
        // y, ya decidido ese fallo, un ssh_disconnect cierra la sesión de la transferencia: el final es ese fallo, sin el secreto.
        [Theory]
        [MemberData(nameof(ReconexionPorSecreto))]
        public async Task ReconexionQueFallaConElSecretoDeOtraSesion_ElFinalNoLoLleva(string herramienta, bool isSftp, string secreto, string propio)
        {
            // Arrange
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(secreto));
            try
            {
                // Act
                Exception? error = await ReconexionQueFallaAsync(herramienta, isSftp, $"antes {secreto} después", propio, "s");
                Exception? control = await ReconexionQueFallaAsync(herramienta, isSftp, $"antes {TrozosSecreto.Neutro(secreto)} después", propio, "c");

                // Assert
                string texto = error?.Message ?? "SIN ERROR";
                using AssertionScope condiciones = new();
                _ = texto.Should().Contain("No se pudo conectar a ana@127.0.0.1", "precondición: el fallo real de la reconexión dio el final").And.NotContain(SeCerro);
                ComprobarSinElSecreto(herramienta, secreto, error, control);
            }
            finally
            {
                otra.Liberar();
            }
        }

        public static TheoryData<string, string, string> ErrorSftpPorSecreto()
        {
            TheoryData<string, string, string> casos = [];
            foreach (string herramienta in new[] { "subida", "volcado" })
                foreach (object[] s in SecretosDeLaOtra)
                    casos.Add(herramienta, (string)s[0], (string)s[1]);
            return casos;
        }

        // El servidor sftp rechaza el trozo con un texto que acaba en el secreto de la otra sesión abierta: el error del trozo
        // (EscaparMensajeExcepcion) lo tapa, y lo que sigue va detrás de la marca sin otro punto.
        [Theory]
        [MemberData(nameof(ErrorSftpPorSecreto))]
        public async Task ErrorSftpDeUnTrozoConElSecretoDeOtraSesion_NoLoLlevaYAcabaEnLaMarca(string herramienta, string secreto, string propio)
        {
            // Arrange
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(secreto));
            try
            {
                // Act
                Exception? error = await ErrorSftpDeUnTrozoAsync(herramienta, $"Permission denied {secreto}", propio, "s");
                Exception? control = await ErrorSftpDeUnTrozoAsync(herramienta, $"Permission denied {TrozosSecreto.Neutro(secreto)}", propio, "c");

                // Assert
                string texto = error?.Message ?? "SIN ERROR";
                string siguiente = herramienta == "subida" ? "Lo subido se conserva" : "No se ha modificado";
                using AssertionScope condiciones = new();
                _ = texto.Should().Contain("Falló la transferencia de un trozo: Permission denied", "precondición: el error del servidor sftp dio el final");
                _ = texto.Should().Contain($"{TapadoSecretos.Marca} {siguiente}", "el texto del servidor acaba en la marca, que ya lo separa de lo que sigue")
                    .And.NotContain($"{TapadoSecretos.Marca}. {siguiente}");
                ComprobarSinElSecreto(herramienta, secreto, error, control);
            }
            finally
            {
                otra.Liberar();
            }
        }

        private async Task<Exception?> ReconexionQueFallaAsync(string herramienta, bool isSftp, string textoServidor, string propio, string sufijo)
        {
            Escenario e = new(_directorio, $"otra_{herramienta}_{(isSftp ? "sftp" : "exec")}_{sufijo}_{Guid.NewGuid():N}", canales: 2);
            e.Fabrica = new FabricaQueCae(e.Datos, isConSftp: isSftp, isCaeTrasPreparar: isSftp, async (numero, token) =>
            {
                if (numero == 2)
                {
                    // El secreto de la propia, registrado antes de que se componga el error de su conexión.
                    _ = e.Gestor.ListarSesiones().Single().Secretos.Registrar(Encoding.UTF8.GetBytes(propio));
                    throw new InvalidOperationException($"el servidor cerró la conexión: {textoServidor}");
                }

                // Por exec, el segundo trabajador se queda en su reconexión hasta que el ssh_disconnect la cancela.
                await e.DesconectarAsync().ConfigureAwait(false);
                await Task.Delay(Limite, token).ConfigureAwait(false);
                throw new InvalidOperationException("inalcanzable");
            });
            HerramientasSsh h = e.Herramientas(trasAbrirseElPrimero: async () =>
            {
                if (isSftp)
                    await e.DesconectarAsync().ConfigureAwait(false);
                else
                    e.Fabrica.Primera!.Caer();
            });
            Exception? error = await ExcepcionDeAsync(h, e, herramienta);
            await e.EsperarDesconexionAsync();
            return error;
        }

        private async Task<Exception?> ErrorSftpDeUnTrozoAsync(string herramienta, string textoServidor, string propio, string sufijo)
        {
            Escenario e = new(_directorio, $"otrasftp_{herramienta}_{sufijo}_{Guid.NewGuid():N}", canales: 1);
            e.Fabrica = new FabricaQueCae(e.Datos, isConSftp: true, isCaeTrasPreparar: false, (_, _) => throw new InvalidOperationException("no reconecta"))
            {
                NuevoCanal = () => new CanalSftpQueFallaConTexto(textoServidor)
            };
            HerramientasSsh h = e.Herramientas(trasAbrirseElPrimero: () =>
            {
                _ = e.Gestor.ListarSesiones().Single().Secretos.Registrar(Encoding.UTF8.GetBytes(propio));
                return Task.CompletedTask;
            });
            Exception? error = await ExcepcionDeAsync(h, e, herramienta);
            await e.EsperarDesconexionAsync();
            return error;
        }

        // Como EjecutarAsync, con la excepción entera (la que el SDK registra en el log).
        private static async Task<Exception?> ExcepcionDeAsync(HerramientasSsh h, Escenario e, string herramienta)
        {
            if (herramienta == "bajada")
                return await Record.ExceptionAsync(() => h.BajarArchivoAsync(Destino, "/srv/origen.bin", "destino.bin", esperarSegundos: 30).ComoComando());

            if (herramienta == "subida")
            {
                BandejaLocal bandeja = BandejaLocal.Crear(e.Opciones.RutaBandeja, e.Directorio, "ana");
                bandeja.Asegurar();
                File.WriteAllBytes(Path.Combine(e.Opciones.RutaBandeja!, "send", "origen.bin"), e.Datos);
                return await Record.ExceptionAsync(() => h.SubirArchivoAsync(Destino, "origen.bin", "/srv/destino.bin", overwrite: true, esperarSegundos: 30).ComoComando());
            }

            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(e.Opciones.RutaBandeja, e.Directorio, "ana"), 1024);
            string textoGrande = new('A', e.Datos.Length);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":77,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"{Destino}\",\"ruta\":\"/srv/volcado.txt\",\"contenido\":{JsonSerializer.Serialize(textoGrande)}}}}}}}");
            int longitud = mensaje.Length;
            using ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(77), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(77));
            return await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, "/srv/volcado.txt", volcado.Marca, overwrite: true, contexto: contexto));
        }

        private static void ComprobarSinElSecreto(string que, string secreto, Exception? error, Exception? control)
        {
            // Los Guid de cada escenario (el id de la petición, los directorios de la prueba) cambian de una pasada a otra y pueden
            // llevar por azar un trozo de una forma del secreto («2028» de «\u2028»): fuera, en los dos textos, antes de contar.
            string texto = SinGuids(error?.Message ?? string.Empty);
            string textoControl = SinGuids(control?.Message ?? string.Empty);
            string log = SinGuids(PorElLog(error));
            string logControl = SinGuids(PorElLog(control));
            foreach (string forma in Formas(secreto))
            {
                TrozosSecreto.NingunoDeMasQueEnElControl(texto, textoControl, forma, $"{que}: la respuesta");
                TrozosSecreto.NingunoDeMasQueEnElControl(log, logControl, forma, $"{que}: el log");
            }
        }

        private static string SinGuids(string texto) => Guid32().Replace(texto, "<guid>");

        [System.Text.RegularExpressions.GeneratedRegex("[0-9a-f]{32}")]
        private static partial System.Text.RegularExpressions.Regex Guid32();

        // El secreto tal cual y como lo dejan el escape del texto del servidor, el de JSON, el saneado y la limpieza.
        private static HashSet<string> Formas(string secreto)
        {
            string json = JsonSerializer.Serialize(secreto, ComoLasRespuestas);
            return [secreto, EscapeControles.Escapar(secreto), json[1..^1], Sin(secreto, CaracteresQuitados.IsQuitadoAlSanear), Sin(secreto, CaracteresQuitados.IsQuitadoAlLimpiar)];
        }

        private static string Sin(string texto, Func<Rune, bool> isQuitado)
        {
            StringBuilder sin = new(texto.Length);
            foreach (Rune runa in texto.EnumerateRunes())
                if (!isQuitado(runa))
                    _ = sin.Append(runa.ToString());
            return sin.ToString();
        }

        // Lo que deja en el log el error de la herramienta, como lo registra el SDK de MCP (con la excepción entera y las de dentro),
        // por el proveedor que tapa con los secretos de las sesiones abiertas.
        private static string PorElLog(Exception? error)
        {
            if (error is null)
                return string.Empty;
            CapturaLog captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            proveedor.CreateLogger("ModelContextProtocol.Server.McpServer").Log(LogLevel.Error, default, "\"ssh_x\" threw an unhandled exception.", error, static (estado, _) => estado);
            return string.Join("\n", captura.Lineas);
        }

        // El servidor sftp rechaza la escritura del trozo con su mensaje de estado, el texto que se le dé.
        private sealed class CanalSftpQueFallaConTexto(string texto) : ICanalSftp
        {
            public void Escribir(string ruta, long desplazamiento, Stream origen) => throw new ErrorSftpException(TipoErrorSftpEnum.Otro, string.Empty, texto, string.Empty);

            public long Leer(string ruta, long desplazamiento, long longitud, Stream destino, Action<long> alAvanzar) => throw new ErrorSftpException(TipoErrorSftpEnum.Otro, string.Empty, texto, string.Empty);

            public void Dispose()
            {
            }
        }

        private sealed class CapturaLog : ILoggerProvider
        {
            public List<string> Lineas { get; } = [];

            public ILogger CreateLogger(string categoryName) => new Registro(Lineas);

            public void Dispose()
            {
            }

            private sealed class Registro(List<string> lineas) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lock (lineas)
                        lineas.Add(formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception));
                }
            }
        }
    }
}

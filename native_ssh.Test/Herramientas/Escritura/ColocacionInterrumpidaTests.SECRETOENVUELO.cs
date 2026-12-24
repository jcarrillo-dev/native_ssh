using System.Net;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    public sealed partial class ColocacionInterrumpidaTests
    {
        // El texto nuevo del borrado sin comprobar (TemporalBorradoSinTerminar) cita el temporal, cuyo directorio da el
        // servidor (la preparación de la subida). Con un secreto de la sesión en ese directorio, que la sesión conoce después de
        // leerlo (lo leído entonces no se tapó con él), el error no lo lleva ni a la respuesta ni al log: lo tapa la frontera de
        // las respuestas con los secretos de la sesión de la llamada, y la línea del log, escrita ya con el secreto liberado, sale
        // limpia porque el error salió tapado.
        private const string SecretoEnElDirectorio = "Qw7-SecretoDelDirectorioDeTemporales";

        [Fact]
        public async Task EscrituraVolcadaPorElShell_UnResetCortaElBorradoYaEnviado_ElSecretoDelTemporalNoSaleNiEnLaRespuestaNiEnElLog()
        {
            // Arrange: la colocación por el shell falla, su borrado se queda colgado y un ssh_reset_shell lo corta; la sesión aprende
            // el secreto (como con ssh_input) después de que el servidor diera el directorio de temporales que lo lleva.
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear();
            // La sesión, abierta antes y fuera de la llamada (sin su contexto de tapado): que solo la anote lo que hace la llamada.
            _ = await herramientas.EjecutarAsync("ventana.ejemplo", "true", esperarSegundos: 10);
            SecretosSesion secretos = _gestor!.SesionConClave(_gestor.ParsearDestino("ventana.ejemplo").ClaveSesion)!.Secretos;
            bool isSecretoRegistrado = false;
            _guionExtra = comando =>
            {
                if (comando.Contains(AgujaPrepararSubida, StringComparison.Ordinal))
                {
                    int posicion = comando.IndexOf(AgujaPrepararSubida, StringComparison.Ordinal) + AgujaPrepararSubida.Length;
                    return new RespuestaFalsa($"D {comando[posicion..(posicion + 32)]} /tmp/ns-ana/{SecretoEnElDirectorio}\n");
                }

                if (!IsBorradoDelTemporal(comando))
                    return ConexionFalsa.IsPrimerArgumento(comando, RutaEnVueloShell) ? new RespuestaFalsa($"__NS_W_{ExtraerIdMarcasEscritura(comando)}__ verificacion sha256\n", 1) : null;

                // El secreto llega a la sesión después de que el servidor diera el directorio (lo leído entonces no se tapó con él)
                // y antes de que se componga el error: solo lo puede tapar la frontera de la llamada.
                _ = secretos.Registrar(Encoding.UTF8.GetBytes(SecretoEnElDirectorio));
                isSecretoRegistrado = true;
                return new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado);
            };
            Task reset = Task.Run(async () =>
            {
                await EsperarBorradoEnviadoAsync();
                _ = herramientas.ReiniciarShell("ventana.ejemplo");
            });
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act: por la frontera de las respuestas, como la hace el SDK; y el error, en el log (el SDK registra el error de la
            // herramienta) con el secreto ya liberado: el proveedor ya no lo conoce, así que la línea solo va limpia si el error
            // salió tapado.
            Exception? error = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(async () =>
            {
                _ = await herramientas.EscribirArchivoAsync("ventana.ejemplo", RutaEnVueloShell, volcado.Marca, overwrite: true, contexto: contexto).WaitAsync(Limite).ConfigureAwait(false);
                return new CallToolResult();
            }));
            await reset.WaitAsync(Limite);
            secretos.Liberar();
            CapturaLog captura = new();
            using (ProveedorLogsTapado proveedor = new(captura))
                proveedor.CreateLogger("ModelContextProtocol.Server.McpServer").Log(LogLevel.Error, new EventId(1), "Error en ssh_write_file", error, static (texto, _) => texto);

            // Assert
            string mensaje = error?.Message ?? string.Empty;
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>();
            _ = isSecretoRegistrado.Should().BeTrue("precondición: el servidor dio el directorio de temporales con el secreto");
            _ = _fabrica.Ultima!.Comandos.Should().Contain(static c => IsBorradoDelTemporal(c), "precondición: el borrado se envió al shell");
            _ = mensaje.Should().Contain("No se pudo comprobar si se borró lo subido (").And.Contain("el borrado se envió al shell y no terminó", "precondición: es el texto nuevo");
            _ = mensaje.Should().Contain($"/tmp/ns-ana/{FiltroPrueba.Marca}/", "precondición: el error cita el temporal");
            _ = mensaje.Should().NotContain(SecretoEnElDirectorio);
            (string linea, _) = captura.Lineas.Should().ContainSingle("precondición: la línea se escribe").Subject;
            // Solo que no lleva el secreto: una línea que se compone mientras otra prueba libera una sesión sale entera como la marca
            // (SecretosVivos, ColeccionSecretosVivos), y esta clase corre en paralelo con otras.
            _ = linea.Should().NotContain(SecretoEnElDirectorio);
        }

        // Lo que recibe la consola (el texto formateado y, detrás, la excepción como la escribe ella).
        private sealed class CapturaLog : ILoggerProvider
        {
            public List<(string Linea, Exception? Excepcion)> Lineas { get; } = [];

            public ILogger CreateLogger(string categoryName) => new Registrador(this);

            public void Dispose()
            {
            }

            private sealed class Registrador(CapturaLog captura) : ILogger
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

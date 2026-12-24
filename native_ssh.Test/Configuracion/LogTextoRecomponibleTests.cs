using System.Reflection;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace NativeSsh.Test.Configuracion
{
    // Una excepción que compone su texto al leerse (ITextoLibreServidor: el texto libre del servidor, tapado con las sesiones
    // abiertas de ese momento), sola, dentro de otra o en una AggregateException, registrada por el log de una sesión abierta con
    // secretos cuando la sesión se libera antes de que lo de debajo la formatee (la carrera con ssh_disconnect: aquí, el log de
    // debajo libera justo antes de formatear). Antes el log de la sesión decidía sobre el texto ya tapado, no veía el secreto y
    // la pasaba viva; el proveedor la componía otra vez con la sesión ya liberada y salía en claro. Los dos casos de la ruta de
    // sftp son los que deja abiertos tapar lo de detrás en MensajeTextoLibre sin esto: un OpenSSH sin mala fe da «No
    // such file» con la ruta detrás.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class LogTextoRecomponibleTests
    {
        private const string Secreto = "Kq9zZx7wVv-3jJ";

        [Theory]
        [InlineData("desconexion")]
        [InlineData("sftp")]
        [InlineData("sftp_ruta")]
        [InlineData("sftp_ruta_sin_mensaje")]
        [InlineData("envuelta")]
        [InlineData("agregada")]
        public void ConLaSesionAbierta_LiberadaAntesDeFormatear_NoSaleEnClaro(string tipo)
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            using LiberaAlFormatear captura = new(secretos);
            using ProveedorLogsTapado proveedor = new(captura);
            ILogger deLaSesion = new LoggerSesionTapado(proveedor.CreateLogger("NativeSsh.Sesion"), secretos);
            try
            {
                // Act
                deLaSesion.LimpiezaGuardadosFallida(Excepcion(tipo, Secreto), "ana@servidor:22", 1);

                // Assert
                string linea = captura.Unica();
                using (new AssertionScope())
                {
                    _ = secretos.IsLiberado.Should().BeTrue("precondición: la sesión se liberó antes de formatear");
                    _ = linea.Should().Contain("guardarSalida", "precondición: la línea se escribe");
                    for (int inicio = 0; inicio + 4 <= Secreto.Length; inicio++)
                        _ = linea.Should().NotContain(Secreto.Substring(inicio, 4), $"ningún trozo del secreto desde el carácter {inicio}");
                }
            }
            finally
            {
                secretos.Liberar();
            }
        }

        // La misma línea, sin liberar: sale tapada, con el texto del servidor, y nada más cambia (la sesión abierta se tapa aquí).
        [Theory]
        [InlineData("desconexion")]
        [InlineData("sftp_ruta")]
        public void ConLaSesionAbierta_SinLiberar_SaleTapadaConElTextoDelServidor(string tipo)
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            using LiberaAlFormatear captura = new(null);
            using ProveedorLogsTapado proveedor = new(captura);
            ILogger deLaSesion = new LoggerSesionTapado(proveedor.CreateLogger("NativeSsh.Sesion"), secretos);
            try
            {
                // Act
                deLaSesion.LimpiezaGuardadosFallida(Excepcion(tipo, Secreto), "ana@servidor:22", 1);

                // Assert
                string linea = captura.Unica();
                using (new AssertionScope())
                {
                    _ = linea.Should().Contain("[native_ssh: secreto oculto]").And.NotContain(Secreto);
                    _ = linea.Should().Contain(tipo == "desconexion" ? "bye:" : "No such file");
                }
            }
            finally
            {
                secretos.Liberar();
            }
        }

        // Una cadena de excepciones más honda que lo que se recorre buscando texto que se compone al leerse se trata como si lo
        // llevara (ante la duda, como texto tapado): la línea pasa compuesta y sin la excepción. Una cadena corta sin ese texto
        // pasa viva, como antes.
        [Theory]
        [InlineData(3, false)]
        [InlineData(70, true)]
        public void CadenaDeExcepciones_MasHondaQueElTope_PasaComoTexto(int profundidad, bool isComoTexto)
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Exception cadena = new InvalidOperationException("fondo");
            for (int i = 1; i < profundidad; i++)
                cadena = new InvalidOperationException($"nivel {i}", cadena);
            Captura captura = new();
            ILogger deLaSesion = new LoggerSesionTapado(captura, secretos);
            try
            {
                // Act
                deLaSesion.LimpiezaGuardadosFallida(cadena, "ana@servidor:22", 1);

                // Assert
                (string linea, Exception? excepcion) = captura.Lineas.Should().ContainSingle().Subject;
                using (new AssertionScope())
                {
                    _ = linea.Should().Contain("guardarSalida", "precondición: la línea se escribe");
                    if (isComoTexto)
                    {
                        _ = excepcion.Should().BeNull("pasa compuesta, sin la excepción");
                        _ = linea.Should().Contain("nivel 1").And.Contain("fondo");
                    }
                    else
                    {
                        _ = excepcion.Should().BeSameAs(cadena, "sin texto que se componga al leerse, pasa viva");
                    }
                }
            }
            finally
            {
                secretos.Liberar();
            }
        }

        // 'secreto' en el texto que da el servidor: su despedida, su mensaje de estado de sftp, la ruta de sftp que no existe (con
        // el mensaje de estado delante, como OpenSSH, o sin él, como un servidor de la versión 2 del protocolo), la despedida
        // dentro de un error de native_ssh y dentro de una AggregateException (detrás de otra: su InnerException es la primera).
        internal static Exception Excepcion(string tipo, string secreto) => tipo switch
        {
            "desconexion" => new ConexionCerradaPorElServidorException($"bye:{secreto}", DisconnectReason.ByApplication),
            "sftp" => new ErrorSftpException(TipoErrorSftpEnum.Otro, string.Empty, $"fallo {secreto}", string.Empty),
            "sftp_ruta" => TextoServidorSshNet.ErrorSftp(ConMensajeDelServidor(new SftpPathNotFoundException($"No such file. Path: '/srv/{secreto}/x'.", $"/srv/{secreto}/x"), "No such file"), TipoErrorSftpEnum.NoExiste),
            "sftp_ruta_sin_mensaje" => TextoServidorSshNet.ErrorSftp(new SftpPathNotFoundException(null, $"/srv/{secreto}/x"), TipoErrorSftpEnum.NoExiste),
            "envuelta" => new NativeSshException("Canal cerrado", new ConexionCerradaPorElServidorException($"bye:{secreto}", DisconnectReason.ByApplication)),
            _ => new AggregateException(new InvalidOperationException("otra"), new ConexionCerradaPorElServidorException($"bye:{secreto}", DisconnectReason.ByApplication))
        };

        // Como la deja SSH.NET al recibir el estado (SftpSession.GetSftpException): con el mensaje tal como llegó.
        internal static SftpException ConMensajeDelServidor(SftpException ex, string mensaje)
        {
            typeof(SftpException).GetField("<ServerErrorMessage>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ex, mensaje);
            return ex;
        }

        // Lo que recibe lo de debajo del log de la sesión: el texto formateado y la excepción que le llega.
        private sealed class Captura : ILogger
        {
            public List<(string Linea, Exception? Excepcion)> Lineas { get; } = [];

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                Lineas.Add((formatter(state, exception), exception));
        }

        // Lo que recibe la consola; con 'secretos', los libera justo antes de formatear cada línea.
        private sealed class LiberaAlFormatear(SecretosSesion? secretos) : ILoggerProvider
        {
            private readonly List<string> _lineas = [];
            private readonly SecretosSesion? _secretos = secretos;

            public ILogger CreateLogger(string categoryName) => new Registrador(this);

            public string Unica()
            {
                lock (_lineas)
                    return _lineas.Should().ContainSingle().Subject;
            }

            public void Dispose()
            {
            }

            private sealed class Registrador(LiberaAlFormatear captura) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    captura._secretos?.Liberar();
                    lock (captura._lineas)
                        captura._lineas.Add(formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception));
                }
            }
        }
    }
}

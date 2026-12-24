using System.Diagnostics;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using NativeSsh.Buffers;
using NativeSsh.Configuracion;
using NativeSsh.Ssh;
using Renci.SshNet.Messages.Transport;

namespace NativeSsh.Test.Configuracion
{
    // Una línea de log de una sesión que sigue abierta (o una sin sesión) mientras otra sesión se libera a la vez: la búsqueda de
    // los secretos de las sesiones abiertas (SecretosVivos) la encontraba liberada a mitad y tapaba la línea entera como la
    // marca (ante la duda, tapado), aunque no llevara ningún secreto suyo; así se perdía el detalle que promete el fallo del
    // cierre de una de varias sesiones (CierreFallidoException: «el detalle está en el log»). Se fuerza la carrera con un gancho
    // en la búsqueda de la otra sesión, que lanza su liberación en otro hilo justo antes de buscar en ella. Por cada camino: la
    // línea de una sesión con un secreto suyo, sin secretos, con una excepción que compone su texto al leerse, la de una línea sin
    // sesión, el mensaje compuesto de una excepción con texto del servidor y la línea que lleva el secreto de la otra sesión
    // (que no sale nunca).
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class LogConOtraSesionLiberandoseTests
    {
        private const string Suyo = "Xq7Lm-Wd4Kz-Pb8";
        private const string DeLaOtra = "Yr3Nv-Ht6Js-Qc5";
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(20);

        [Theory]
        [InlineData("con_su_secreto")]
        [InlineData("sin_secretos")]
        [InlineData("recomponible")]
        [InlineData("sin_sesion")]
        [InlineData("componer")]
        [InlineData("secreto_de_la_otra")]
        public async Task OtraSesionSeLiberaMientrasSeTapa_LaLineaLlevaSuDetalleSinNingunSecreto(string camino)
        {
            // Arrange
            SecretosSesion suya = new();
            _ = suya.Registrar(Encoding.UTF8.GetBytes(Suyo));
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(DeLaOtra));
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            ILogger delProveedor = proveedor.CreateLogger("NativeSsh.Sesion");
            ILogger deLaSesion = new LoggerSesionTapado(delProveedor, suya);
            Task? liberacion = null;
            int hilo = Environment.CurrentManagedThreadId;
            // En la búsqueda de la otra sesión, desde el hilo de la prueba y una vez: su liberación en otro hilo, y se sigue cuando
            // ha terminado o espera a que acabe la búsqueda en curso.
            otra.ConsultaPrueba = consulta =>
            {
                if (consulta != "buscar" || Environment.CurrentManagedThreadId != hilo || liberacion is not null)
                    return;
                Task liberar = Task.Run(otra.Liberar);
                liberacion = liberar;
                Stopwatch reloj = Stopwatch.StartNew();
                SpinWait espera = new();
                while (!liberar.IsCompleted && !SecretosVivos.HayLiberacionEsperandoPrueba)
                {
                    if (reloj.Elapsed > Limite)
                        throw new TimeoutException("la liberación ni terminó ni se puso a esperar");
                    espera.SpinOnce();
                }
            };
            try
            {
                // Act
                string texto;
                string esperado;
                switch (camino)
                {
                    case "con_su_secreto":
                        deLaSesion.CierreDeSesionFallido(new InvalidOperationException($"fallo del cierre con rastro {Suyo}"), "ana@servidor:22");
                        (texto, esperado) = (captura.Unica(), "InvalidOperationException: fallo del cierre con rastro [native_ssh: secreto oculto]");
                        break;
                    case "sin_secretos":
                        deLaSesion.CierreDeSesionFallido(new InvalidOperationException("fallo del cierre sin nada"), "ana@servidor:22");
                        (texto, esperado) = (captura.Unica(), "InvalidOperationException: fallo del cierre sin nada");
                        break;
                    case "recomponible":
                        deLaSesion.CierreDeSesionFallido(new ConexionCerradaPorElServidorException("bye sin nada", DisconnectReason.ByApplication), "ana@servidor:22");
                        (texto, esperado) = (captura.Unica(), "The connection was closed by the server: bye sin nada");
                        break;
                    case "sin_sesion":
                        delProveedor.Desconectando("ana@servidor:22");
                        (texto, esperado) = (captura.Unica(), "ana@servidor:22");
                        break;
                    case "componer":
                        texto = new ConexionCerradaPorElServidorException("bye sin nada", DisconnectReason.ByApplication).Message;
                        esperado = "The connection was closed by the server: bye sin nada";
                        break;
                    default:
                        deLaSesion.CierreDeSesionFallido(new InvalidOperationException($"fallo del cierre con rastro {DeLaOtra}"), "ana@servidor:22");
                        (texto, esperado) = (captura.Unica(), "InvalidOperationException: fallo del cierre con rastro [native_ssh: secreto oculto]");
                        break;
                }

                // Assert
                _ = liberacion.Should().NotBeNull("precondición: la otra sesión se liberó a la vez que se tapaba la línea");
                await liberacion!.WaitAsync(Limite);
                using (new AssertionScope())
                {
                    _ = otra.IsLiberado.Should().BeTrue("precondición: la otra sesión terminó de liberarse");
                    _ = texto.Should().Contain(esperado, "la línea lleva su detalle, tapado");
                    _ = texto.Should().NotContain(Suyo).And.NotContain(DeLaOtra);
                }
            }
            finally
            {
                otra.ConsultaPrueba = null;
                if (liberacion is not null)
                    await liberacion.WaitAsync(Limite);
                otra.Liberar();
                suya.Liberar();
            }
        }

        // Lo que recibe la consola, ya compuesto.
        private sealed class Captura : ILoggerProvider
        {
            private readonly List<string> _lineas = [];

            public ILogger CreateLogger(string categoryName) => new Registrador(_lineas);

            public string Unica()
            {
                lock (_lineas)
                    return _lineas.Should().ContainSingle().Subject;
            }

            public void Dispose()
            {
            }

            private sealed class Registrador(List<string> lineas) : ILogger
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

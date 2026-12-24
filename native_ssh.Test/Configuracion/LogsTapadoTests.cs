using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NativeSsh.Buffers;
using NativeSsh.Configuracion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Configuracion
{
    // Los secretos vivos (SecretosVivos) son de todo el proceso, y una línea de log que se compone mientras otra sesión se
    // libera (ssh_disconnect) sale entera como la marca a propósito (ante la duda, tapado: no se sabe de qué sesión es). Otra
    // prueba que liberara una sesión a la vez taparía la línea sin secretos de estas: corren sin otras a la vez.
    [CollectionDefinition(Nombre, DisableParallelization = true)]
    public sealed class ColeccionSecretosVivos
    {
        public const string Nombre = "secretos vivos del proceso";
    }

    // El proveedor de logs tapa en cada línea los secretos de las sesiones abiertas (SecretosVivos), también en la excepción, y
    // deja de buscarlos al liberarse la sesión. Y es el único proveedor que queda tras ConfigurarLogs: uno que se añadiera
    // después escribiría sin tapar.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed partial class LogsTapadoTests
    {
        // Lo que recibe el proveedor de dentro, ya compuesto.
        private sealed class Captura : ILoggerProvider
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

        [Fact]
        public void ConUnSecretoVivo_LaLineaYSuExcepcionSalenTapadas_YAlLiberarseYaNoSeBusca()
        {
            // Arrange
            const string Secreto = "QZLOG-secreto-31ab";
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            ILogger logger = proveedor.CreateLogger("ModelContextProtocol.Server.McpServer");
            SecretosSesion almacen = new();
            _ = almacen.Registrar(System.Text.Encoding.UTF8.GetBytes(Secreto));

            // Act
            logger.Log(LogLevel.Error, new EventId(1), $"Fallo en /no_existe_{Secreto}", new InvalidOperationException($"no existe /no_existe_{Secreto}"), static (texto, _) => texto);
            logger.Log(LogLevel.Error, new EventId(3), "Fallo sin el secreto en el mensaje", new InvalidOperationException($"solo aquí: {Secreto}"), static (texto, _) => texto);
            logger.Log(LogLevel.Information, new EventId(2), "sin secretos", null, static (texto, _) => texto);
            almacen.Liberar();
            bool isAnotadoTrasLiberar = Array.IndexOf(SecretosVivos.Instantanea, almacen) >= 0;

            // Assert
            _ = captura.Lineas.Should().HaveCount(3);
            _ = captura.Lineas[0].Should().NotContain(Secreto).And.Contain(TapadoSecretos.Marca).And.Contain("InvalidOperationException", "la excepción va dentro, tapada");
            _ = captura.Lineas[1].Should().NotContain(Secreto, "el secreto solo en la excepción también se tapa").And.Contain("Fallo sin el secreto en el mensaje");
            _ = captura.Lineas[2].Should().Be("sin secretos");
            _ = isAnotadoTrasLiberar.Should().BeFalse("liberada la sesión, los logs ya no lo buscan");
        }

        // Toda línea de log, venga de donde venga, sale con los controles escapados como en EscaparTextoServidor, salvo el salto y
        // el tabulador (el formateador de la consola sangra las líneas siguientes): un '\r', un ESC, un C1 o un U+2028 que traiga
        // un texto del servidor no rehace la línea en un terminal ni imita otra. Aquí, el log del «Error interno» de la cola
        // (Registro.ErrorInesperado), con la excepción imprevista que lo causó, que no pasa por los escapes de las herramientas. El
        // salto sale como el que compiló el proveedor (ProveedorLogsTapado.SaltoDelSistema: en Linux, el mismo '\n'; en Windows,
        // '\r\n'), así que vale también con lo de Windows compilado en Linux; que ese salto sea el del runtime lo comprueba
        // ElSaltoCompilado_EsElDelRuntime.
        [Fact]
        public void UnaLineaConControles_SaleEscapada_SalvoElSaltoYElTabulador()
        {
            // Arrange
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            ILogger logger = proveedor.CreateLogger("NativeSsh.Sesion.Shell.SesionShell");

            // Act
            logger.ErrorInesperado(new InvalidOperationException("fallo\rwarn: NativeSsh.Falso[999]\u001b[2K\u001b[1G con C1\u0085 y LS\u2028 fin\nsegunda línea\tcon tabulador"), "ana@servidor:22");

            // Assert
            _ = captura.Lineas.Should().ContainSingle().Which.Should()
                .Contain($"fallo\\rwarn: NativeSsh.Falso[999]\\u001B[2K\\u001B[1G con C1\\u0085 y LS\\u2028 fin{ProveedorLogsTapado.SaltoDelSistema}segunda línea\tcon tabulador")
                .And.NotContain("fallo\r").And.NotContain("\u001b").And.NotContain("\u0085").And.NotContain("\u2028");
        }

        // Con un secreto vivo, la línea se tapa antes de escaparla: escapado, el secreto (con una comilla y un separador de línea)
        // no es ninguna de sus formas.
        [Fact]
        public void ConUnSecretoVivoYControles_SeTapaAntesDeEscapar()
        {
            // Arrange
            const string Secreto = "Qx7v\"Wz\u2028n-k9";
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            ILogger logger = proveedor.CreateLogger("ModelContextProtocol.Server.McpServer");
            SecretosSesion almacen = new();
            _ = almacen.Registrar(System.Text.Encoding.UTF8.GetBytes(Secreto));

            // Act
            logger.Log(LogLevel.Error, new EventId(4), $"fallo {Secreto}\r otra", null, static (texto, _) => texto);
            almacen.Liberar();

            // Assert
            _ = captura.Lineas.Should().ContainSingle().Which.Should().Be($"fallo {TapadoSecretos.Marca}\\r otra");
        }

        // El salto que compiló el proveedor (ProveedorLogsTapado.SaltoDelSistema, de su fichero por sistema) es el del runtime
        // (Environment.NewLine, el único que la consola de .NET sangra): un binario compilado para otro sistema (p. ej. sin RID en
        // Linux y ejecutado en Windows) llevaría el de aquel, y su consola no sangraría. Se compara solo cuando el sistema
        // compilado es el que ejecuta la prueba (FactMismoSistema); si no, se salta con su motivo.
        [FactMismoSistema]
        public void ElSaltoCompilado_EsElDelRuntime() => _ = ProveedorLogsTapado.SaltoDelSistema.Should().Be(Environment.NewLine);

        [Fact]
        public void TrasConfigurarLogs_ElUnicoProveedorEsElQueTapa()
        {
            // Arrange
            ServiceCollection servicios = new();
            _ = servicios.AddLogging(logging => Arranque.ConfigurarLogs(logging, LogLevel.Information));

            // Act
            using ServiceProvider proveedor = servicios.BuildServiceProvider();

            // Assert
            _ = proveedor.GetServices<ILoggerProvider>().Should().ContainSingle().Which.Should().BeOfType<ProveedorLogsTapado>();
        }
    }
}

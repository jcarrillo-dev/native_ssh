using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace NativeSsh.Test.Configuracion
{
    // La lista de permitidos de NATIVE_SSH_NIVEL_LOG (Arranque.ConfigurarLogs): solo las categorías propias bajan de
    // Information; Kestrel no baja de Warning (con su Information activa construye el detalle de un 400, con el token, aunque
    // solo lo registre en Debug); y una regla de una configuración (como las Logging__LogLevel__… que leía WebApplication) que
    // pida menos para otra categoría sube a su suelo. Se mira lo que deja pasar cada categoría, en el proceso.
    public sealed class LogsListaPermitidosTests
    {
        // Las reglas de la configuración van antes, como las que ponía WebApplication al crear el constructor.
        private static ServiceProvider Servicios(LogLevel nivel, params (string? Categoria, LogLevel Nivel)[] configuracion)
        {
            ServiceCollection servicios = new();
            _ = servicios.AddLogging(logging =>
            {
                foreach ((string? categoria, LogLevel nivelConfiguracion) in configuracion)
                    _ = logging.AddFilter(categoria, nivelConfiguracion);
                Arranque.ConfigurarLogs(logging, nivel);
            });
            return servicios.BuildServiceProvider();
        }

        [Theory]
        [InlineData(LogLevel.Trace)]
        [InlineData(LogLevel.Debug)]
        [InlineData(LogLevel.Information)]
        public void SoloLasPropiasBajan_KestrelEnWarning_YLaConfiguracionNoLasBaja(LogLevel nivel)
        {
            // Arrange
            using ServiceProvider servicios = Servicios(nivel, (null, LogLevel.Trace), ("ModelContextProtocol", LogLevel.Trace), ("Microsoft.AspNetCore.Server.Kestrel.BadRequests", LogLevel.Debug), ("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Information));
            ILoggerFactory fabrica = servicios.GetRequiredService<ILoggerFactory>();
            bool Activa(string categoria, LogLevel nivelMirado) => fabrica.CreateLogger(categoria).IsEnabled(nivelMirado);

            // Act + Assert
            _ = Activa("NativeSsh", nivel).Should().BeTrue("las propias van al nivel pedido");
            _ = Activa("NativeSsh.Sesion.Shell.SesionShell", nivel).Should().BeTrue();
            if (nivel > LogLevel.Trace)
                _ = Activa("NativeSsh", nivel - 1).Should().BeFalse("y no más abajo");
            foreach (string ajena in (string[])["ModelContextProtocol.Server.McpServer", "Microsoft.AspNetCore.Hosting.Diagnostics", "Microsoft.Extensions.Hosting.Internal.Host", "OtraBiblioteca"])
            {
                _ = Activa(ajena, LogLevel.Debug).Should().BeFalse($"{ajena} no baja de Information");
                _ = Activa(ajena, LogLevel.Information).Should().BeTrue($"{ajena} sigue en Information");
            }

            foreach (string kestrel in (string[])["Microsoft.AspNetCore.Server.Kestrel", "Microsoft.AspNetCore.Server.Kestrel.BadRequests", "Microsoft.AspNetCore.Server.Kestrel.Connections"])
            {
                _ = Activa(kestrel, LogLevel.Information).Should().BeFalse($"{kestrel} no baja de Warning");
                _ = Activa(kestrel, LogLevel.Warning).Should().BeTrue($"{kestrel} sigue en Warning");
            }
        }

        // Una regla de la configuración para el proveedor (Logging__<proveedor>__LogLevel__…, que WebApplication leía del entorno
        // en --http) gana siempre, en Microsoft.Extensions.Logging, a las que no nombran proveedor, como la de Kestrel; y una con
        // comodín más larga que la de Kestrel gana a esa aunque no empiece por su nombre. Ninguna baja Kestrel de Warning, y las
        // demás categorías siguen sin bajar de Information.
        [Theory]
        [InlineData(true, null)]
        [InlineData(true, "Microsoft")]
        [InlineData(true, "Microsoft.AspNetCore")]
        [InlineData(true, "Microsoft.AspNetCore.Server.Kestrel")]
        [InlineData(true, "Microsoft.AspNetCore.Server*.BadRequests")]
        [InlineData(false, "Microsoft.AspNetCore.Server*.BadRequests")]
        [InlineData(false, "*Kestrel.BadRequests")]
        public void ReglaDeUnProveedorODeComodin_NoBajaKestrelDeWarning(bool isDelProveedor, string? categoria)
        {
            // Arrange
            ServiceCollection servicios = new();
            _ = servicios.AddLogging(logging =>
            {
                _ = logging.Services.Configure<LoggerFilterOptions>(opciones => opciones.Rules.Add(new LoggerFilterRule(isDelProveedor ? typeof(NativeSsh.Configuracion.ProveedorLogsTapado).FullName : null, categoria, LogLevel.Trace, null)));
                Arranque.ConfigurarLogs(logging, LogLevel.Information);
            });
            using ServiceProvider proveedor = servicios.BuildServiceProvider();
            ILoggerFactory fabrica = proveedor.GetRequiredService<ILoggerFactory>();
            bool Activa(string nombre, LogLevel nivelMirado) => fabrica.CreateLogger(nombre).IsEnabled(nivelMirado);

            // Act + Assert
            foreach (string kestrel in (string[])["Microsoft.AspNetCore.Server.Kestrel", "Microsoft.AspNetCore.Server.Kestrel.BadRequests", "Microsoft.AspNetCore.Server.Kestrel.Connections"])
            {
                _ = Activa(kestrel, LogLevel.Information).Should().BeFalse($"{kestrel} no baja de Warning");
                _ = Activa(kestrel, LogLevel.Warning).Should().BeTrue($"{kestrel} sigue en Warning");
            }

            foreach (string ajena in (string[])["ModelContextProtocol.Server.McpServer", "Microsoft.AspNetCore.Hosting.Diagnostics", "OtraBiblioteca"])
                _ = Activa(ajena, LogLevel.Debug).Should().BeFalse($"{ajena} no baja de Information");
        }

        // Con un nivel por encima de Information, nada baja de él.
        [Fact]
        public void ConWarning_NingunaCategoriaEscribeInformation()
        {
            // Arrange
            using ServiceProvider servicios = Servicios(LogLevel.Warning);
            ILoggerFactory fabrica = servicios.GetRequiredService<ILoggerFactory>();

            // Act + Assert
            foreach (string categoria in (string[])["NativeSsh", "ModelContextProtocol.Server.McpServer", "Microsoft.AspNetCore.Server.Kestrel"])
            {
                _ = fabrica.CreateLogger(categoria).IsEnabled(LogLevel.Information).Should().BeFalse(categoria);
                _ = fabrica.CreateLogger(categoria).IsEnabled(LogLevel.Warning).Should().BeTrue(categoria);
            }
        }
    }
}

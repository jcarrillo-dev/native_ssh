using System.Linq;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // ssh_info comprueba el solo lectura con la conexión que usó su sondeo: lo que antes de conectar no se pudo comprobar, lo
    // que cambia mientras corre el sondeo y la conexión que cae justo después dan el mismo estado que aplicarán las demás
    // herramientas.
    public sealed partial class SoloLecturaConexionTests
    {
        // Antes de conectar no se pudo comprobar (una entrada que no se resuelve) y la conexión que abre el sondeo va a una
        // dirección protegida por otra entrada: dice «sí» ya en la primera llamada, como la siguiente.
        [Theory]
        [InlineData("ssh_set_cwd")]
        [InlineData(null)]
        public async Task Info_SinComprobarAntesDeConectarYLaConexionVaAUnaProtegida_DiceQueSi(string? herramienta)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("fantasma, 10.0.0.5");

            // Act
            string primera = await herramientas.InformarHerramientaAsync("ventana.ejemplo", herramienta: herramienta);
            string segunda = await herramientas.InformarHerramientaAsync("ventana.ejemplo", herramienta: herramienta);

            // Assert
            string si = $"solo lectura: sí (configuración local de native_ssh, {DestinosSoloLectura.Variable})";
            _ = primera.Should().Contain(si).And.NotContain("no se pudo comprobar");
            _ = segunda.Should().Contain(si);
            _ = _fabrica.Conexiones.Should().Be(1);
        }

        // La conexión que hizo el sondeo cae justo al responder: la comprobación de después usa la dirección de esa conexión y
        // dice que es de solo lectura (antes, sin conexión vigente, solo miraba el nombre y callaba el solo lectura).
        [Fact]
        public async Task Info_LaConexionDelSondeoCaeAlResponder_DiceQueEsDeSoloLectura()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _guionExtra = comando =>
            {
                if (comando.Contains("v fin si", StringComparison.Ordinal))
                    _fabrica.Ultima!.Caer();
                return null;
            };

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", herramienta: "ssh_set_cwd");

            // Assert
            _ = info.Should().Contain($"solo lectura: sí (configuración local de native_ssh, {DestinosSoloLectura.Variable})");
        }

        // Con escrituras en el sondeo, la conexión no se pudo comprobar porque una entrada no se resuelve: dice cuál, como sin
        // escrituras, en lugar de un texto fijo sobre la dirección de la conexión.
        [Fact]
        public async Task Info_ConEscriturasYUnaEntradaQueNoSeResuelve_NombraLaEntrada()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false, isEnSesionConDnsFalso: true);
            _fabrica.DireccionRemota = conectado =>
            {
                _ = _opciones!.SoloLecturaEnSesion.TryAnadir("fantasma.ejemplo", out _, "fantasma.ejemplo");
                return IPAddress.Parse("10.0.0.9");
            };

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", herramienta: "ssh_write_file");

            // Assert
            _ = info.Should().Contain("no se pudo comprobar (no se resolvió fantasma.ejemplo; activado en esta sesión con ssh_set_readonly)");
        }

        // Lo mismo: el sondeo con escrituras ya probó el candado. La sección de escrituras no dice que no se ha comprobado.
        [Fact]
        public async Task Info_ConEscriturasYSinComprobarAlTerminar_NoDiceQueElCandadoNoSeComprobo()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false, isEnSesionConDnsFalso: true);
            _fabrica.DireccionRemota = conectado =>
            {
                _ = _opciones!.SoloLecturaEnSesion.TryAnadir("fantasma.ejemplo", out _, "fantasma.ejemplo");
                return IPAddress.Parse("10.0.0.9");
            };

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", herramienta: "ssh_write_file");

            // Assert
            _ = info.Should().Contain("se rechazan: no se pudo comprobar si el destino es de solo lectura (el candado se probó en un sondeo que podía escribir).")
                .And.NotContain("el candado no se ha comprobado");
        }

        // ssh_set_readonly de la dirección mientras corre el sondeo con escrituras: al terminar se vuelve a comprobar y dice
        // «sí», no «no» con las escrituras disponibles.
        [Fact]
        public async Task Info_ConEscriturasYSoloLecturaActivadoDuranteElSondeo_DiceQueSi()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false, isEnSesionConDnsFalso: true);
            _alRecibir = comando =>
            {
                if (comando.Contains("v fin si", StringComparison.Ordinal))
                    _ = _opciones!.SoloLecturaEnSesion.TryAnadir("10.0.0.9", out _, "10.0.0.9");
            };

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", detalle: true);

            // Assert
            _ = info.Should().Contain("solo lectura: sí (activado en esta sesión con ssh_set_readonly)").And.NotContain("  - solo lectura: no");
        }

        // Con el cupo de resoluciones lleno, ssh_info dice que no se llegó a resolver y que se repita en unos segundos (como el
        // rechazo de las herramientas), no «no se resolvió», que parece un DNS caído.
        [Fact]
        public async Task Info_ConElCupoDeResolucionesLleno_DiceQueSeRepitaEnUnosSegundos()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            TaskCompletionSource<IPAddress[]> nunca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<IPAddress[]> Resolver(string nombre, CancellationToken token) =>
                nombre.StartsWith("colgado", StringComparison.Ordinal) ? nunca.Task : ResolverFalso(nombre, token);
            _ = DestinosSoloLectura.TryParsear("10.0.0.5", out DestinosSoloLectura soloLectura, out string? error, Resolver).Should().BeTrue(error);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = soloLectura };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);
            Task<ComprobacionSoloLectura>[] colgados = [.. Enumerable.Range(0, DestinosSoloLectura.MaxResolucionesEnCurso).Select(i => soloLectura.ComprobarAsync(_gestor.ParsearDestino($"colgado{i}"), CancellationToken.None))];

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", herramienta: "ssh_set_cwd");
            nunca.SetResult([IPAddress.Parse("10.0.0.9")]);
            _ = await Task.WhenAll(colgados);

            // Assert
            _ = info.Should().Contain($"solo lectura: no se pudo comprobar (no se llegó a resolver ventana.ejemplo: demasiadas resoluciones a la vez, vuelve a intentarlo en unos segundos; configuración local de native_ssh, {DestinosSoloLectura.Variable})")
                .And.NotContain("no se resolvió ventana.ejemplo");
        }
    }
}

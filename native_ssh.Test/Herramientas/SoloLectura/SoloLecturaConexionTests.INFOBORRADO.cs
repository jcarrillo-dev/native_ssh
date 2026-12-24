using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // El resultado del sondeo de ssh_info se borra también si, ya con él, la comprobación de solo lectura de después (con la
    // conexión del sondeo) se corta.
    public sealed partial class SoloLecturaConexionTests
    {
        // La entrada de la lista (lento.ejemplo) hay que resolverla: antes del sondeo falla al momento (no se pudo comprobar, así
        // que el sondeo va sin escrituras y después se comprueba otra vez con su conexión); después del sondeo, el DNS no
        // responde y, mientras tanto, se corta la llamada (un cliente que cancela ssh_info mientras espera al DNS).
        [Fact]
        public async Task Info_LaComprobacionDeDespuesDelSondeoSeCorta_ElResultadoDelSondeoSeBorra()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.9");
            using CancellationTokenSource llamada = new();
            TaskCompletionSource sondeo = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (comando.Contains("v fin si", StringComparison.Ordinal))
                    _ = sondeo.TrySetResult();
                return null;
            };
            Task<IPAddress[]> Resolver(string nombre, CancellationToken plazo)
            {
                if (nombre != "lento.ejemplo")
                    return _dns.TryGetValue(nombre, out IPAddress? ip) ? Task.FromResult(new[] { ip }) : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
                if (!sondeo.Task.IsCompleted)
                    return Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));

                // El DNS no responde hasta el plazo de la resolución; la llamada se corta mientras se espera.
                TaskCompletionSource<IPAddress[]> sinRespuesta = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = plazo.Register(() => sinRespuesta.TrySetCanceled(plazo));
                llamada.Cancel();
                return sinRespuesta.Task;
            }

            _ = DestinosSoloLectura.TryParsear("lento.ejemplo", out DestinosSoloLectura destinos, out string? error, Resolver).Should().BeTrue(error);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = destinos, SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion() };
            FabricaQueAnotaResultados anotados = new(_fabrica);
            await using GestorSesiones gestor = new(anotados, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            // Act
            Exception? corte = await Record.ExceptionAsync(() => herramientas.InformarHerramientaAsync("ventana.ejemplo", cancellationToken: llamada.Token));

            // Assert
            _ = corte.Should().NotBeNull("la llamada se cortó en la comprobación de después del sondeo");
            _ = anotados.Contar("v fin si").Should().BeGreaterThan(0, "el sondeo llegó a dar su resultado");
            _ = anotados.SinBorrar("v fin si").Should().BeEmpty("quien recibió el resultado del sondeo lo borra también si después se corta la llamada");
        }
    }
}

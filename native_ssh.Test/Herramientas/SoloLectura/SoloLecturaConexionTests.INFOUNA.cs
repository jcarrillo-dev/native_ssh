using System.Linq;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // ssh_info comprueba si el destino es de solo lectura UNA vez por llamada, después de esperar a los ssh_set_cwd en curso,
    // con o sin sondeo (también con todo lo guardado): una sola resolución del nombre. Lo que vuelve a mirar después con la
    // conexión del sondeo no resuelve el nombre y solo puede pasar a un «sí» comprobado. Antes comprobaba antes de esperar
    // y otra vez después (dos resoluciones desde lo guardado) y la segunda pisaba la primera: con el cupo de resoluciones
    // lleno, la primera decía «no se pudo comprobar» y la segunda, ya con turno, «no».
    public sealed partial class SoloLecturaConexionTests
    {
        private (HerramientasSsh Herramientas, DestinosSoloLectura SoloLectura, Func<int> Resoluciones) CrearContandoResoluciones(Func<string, CancellationToken, Task<IPAddress[]>>? colgado = null)
        {
            int resoluciones = 0;
            Task<IPAddress[]> Resolver(string nombre, CancellationToken token)
            {
                if (nombre == "ventana.ejemplo")
                    _ = Interlocked.Increment(ref resoluciones);
                return colgado is not null && nombre.StartsWith("colgado", StringComparison.Ordinal) ? colgado(nombre, token) : ResolverFalso(nombre, token);
            }

            _ = DestinosSoloLectura.TryParsear("10.0.0.5", out DestinosSoloLectura soloLectura, out string? error, Resolver).Should().BeTrue(error);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = soloLectura, SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(Resolver) };
            _opciones = opciones;
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return (new HerramientasSsh(_gestor, opciones), soloLectura, () => Volatile.Read(ref resoluciones));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Info_UnaSolaResolucionDelNombrePorLlamada(bool isConLoGuardado)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            (HerramientasSsh herramientas, _, Func<int> resoluciones) = CrearContandoResoluciones();
            if (isConLoGuardado)
                _ = await herramientas.InformarHerramientaAsync("ventana.ejemplo");
            int antes = resoluciones();

            // Act
            _ = await herramientas.InformarHerramientaAsync("ventana.ejemplo", refresh: !isConLoGuardado);

            // Assert
            _ = (resoluciones() - antes).Should().Be(1);
        }

        // El cupo de resoluciones lleno durante toda la llamada (32 que no contestan y se renuevan en cuanto sueltan su turno):
        // ssh_info dice que no se pudo comprobar y que se repita, con lo guardado y sin ello, y no llega a resolver el nombre.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Info_ConElCupoLlenoTodaLaLlamada_NoSePudoComprobarYNoResuelve(bool isConLoGuardado)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            TaskCompletionSource<IPAddress[]> nunca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int colgadas = 0;
            (HerramientasSsh herramientas, DestinosSoloLectura soloLectura, Func<int> resoluciones) = CrearContandoResoluciones((_, _) =>
            {
                _ = Interlocked.Increment(ref colgadas);
                return nunca.Task;
            });
            if (isConLoGuardado)
                _ = await herramientas.InformarHerramientaAsync("ventana.ejemplo");
            int antes = resoluciones();
            using CancellationTokenSource fin = new();
            Task[] relleno = [.. Enumerable.Range(0, DestinosSoloLectura.MaxResolucionesEnCurso).Select(i => Task.Run(async () =>
            {
                while (!fin.IsCancellationRequested)
                    _ = await soloLectura.ComprobarAsync(_gestor!.ParsearDestino($"colgado{i}"), CancellationToken.None);
            }))];
            // Las 32 primeras ya tienen turno (el resolver solo se llama con él).
            await EsperasPrueba.EsperarHastaAsync(() => Volatile.Read(ref colgadas) >= DestinosSoloLectura.MaxResolucionesEnCurso);

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", herramienta: "ssh_set_cwd", detalle: true);
            await fin.CancelAsync();
            nunca.SetResult([IPAddress.Parse("10.0.0.9")]);
            await Task.WhenAll(relleno);

            // Assert
            _ = info.Should().Contain("solo lectura: no se pudo comprobar (no se llegó a resolver ventana.ejemplo: demasiadas resoluciones a la vez, vuelve a intentarlo en unos segundos");
            _ = (resoluciones() - antes).Should().Be(0, "con el cupo lleno no hay turno para resolver, y no hay una segunda comprobación que lo consiga más tarde");
        }

        // ssh_set_readonly de la dirección de la conexión justo cuando el sondeo la abre (después de la comprobación): el canal
        // con el candado se rechaza y ssh_info da el origen de verdad, no un texto genérico.
        [Fact]
        public async Task Info_SoloLecturaActivadoAlConectarElSondeo_DaElOrigen()
        {
            // Arrange
            (HerramientasSsh herramientas, _, _) = CrearContandoResoluciones();
            _fabrica.DireccionRemota = destinoConexion =>
            {
                _ = _opciones!.SoloLecturaEnSesion.TryAnadir("10.0.0.9", out _, "10.0.0.9");
                return IPAddress.Parse("10.0.0.9");
            };
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", detalle: true);

            // Assert
            _ = info.Should().Contain("solo lectura: sí (activado en esta sesión con ssh_set_readonly)");
        }
    }
}

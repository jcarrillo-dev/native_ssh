using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Info
{
    // ssh_info con llamadas a la vez sobre la misma sesión: lo que una comprueba no lo pisa otra, y la respuesta de cada una
    // no pierde secciones porque otra hebra olvide lo guardado mientras tanto. El sondeo del servidor falso se retiene con
    // una puerta para fijar el orden de las dos hebras (sin esperas por tiempo).
    public sealed class InfoCarrerasTests
    {
        private const string Destino = "ana@srv";

        private static RespuestaFalsa Respuesta(string comando) =>
            comando.Contains("v fin si", StringComparison.Ordinal) ? new RespuestaFalsa("motor=cmc=\nfin=c2k=\n") : new RespuestaFalsa("fin=c2k=\n");

        private static GestorSesiones Gestor(FabricaFalsa fabrica, OpcionesNativeSsh opciones) =>
            new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);

        // Dos ssh_info a la vez sin nada guardado, cada una de una sección: la segunda termina mientras la primera sigue en su
        // sondeo. Las dos secciones quedan guardadas; antes cada llamada creaba lo guardado por su cuenta y la última en
        // terminar pisaba a la otra (se quedaba una sola sección).
        [Fact]
        public async Task DosLlamadasALaVezSinNadaGuardado_GuardanLasDosSecciones()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            TaskCompletionSource primeraEnSondeo = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource segundaTerminada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int sondeos = 0;
            FabricaFalsa fabrica = new(comando =>
            {
                if (Interlocked.Increment(ref sondeos) == 1)
                {
                    _ = primeraEnSondeo.TrySetResult();
                    _ = segundaTerminada.Task.Wait(TimeSpan.FromSeconds(30));
                }

                return Respuesta(comando);
            })
            { HuellaHost = "ssh-ed25519 SHA256:misma" };
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh herramientas = new(gestor, opciones);

            // Act
            Task<string> primera = Task.Run(() => herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search"));
            await primeraEnSondeo.Task.WaitAsync(TimeSpan.FromSeconds(30));
            string segunda = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_logs");
            _ = segundaTerminada.TrySetResult();
            string primeraTexto = await primera.WaitAsync(TimeSpan.FromSeconds(30));

            // Assert
            _ = primeraTexto.Should().Contain("ssh_search (recién comprobado, ");
            _ = segunda.Should().Contain("ssh_logs (recién comprobado, ");
            _ = gestor.ObtenerSesion(Destino).Info!.Secciones.Keys.Should().BeEquivalentTo("ssh_search", "ssh_logs");
        }

        // Con todo guardado salvo una sección, una ssh_info sin herramienta comprueba solo esa; mientras su sondeo sigue, otra
        // hebra olvida otra sección (una herramienta vio 127: OlvidarSeccion). La respuesta da todas las secciones: las
        // guardadas, tal como estaban al empezar la llamada. Antes se componía con lo guardado en ese momento y la sección
        // olvidada desaparecía de la respuesta sin decir nada.
        [Fact]
        public async Task OtraHebraOlvidaUnaSeccionDuranteElSondeo_LaRespuestaNoLaPierde()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            TaskCompletionSource enSondeo = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource seguir = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int retener = 0;
            FabricaFalsa fabrica = new(comando =>
            {
                if (Volatile.Read(ref retener) == 1)
                {
                    _ = enSondeo.TrySetResult();
                    _ = seguir.Task.Wait(TimeSpan.FromSeconds(30));
                }

                return Respuesta(comando);
            })
            { HuellaHost = "ssh-ed25519 SHA256:misma" };
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh herramientas = new(gestor, opciones);
            _ = await herramientas.InformarHerramientaAsync(Destino, refresh: true);
            SesionShell sesion = gestor.ObtenerSesion(Destino);
            HerramientasSsh.OlvidarSeccion(sesion, HerramientasSsh.SeccionInfoEnum.Sistema);
            Volatile.Write(ref retener, 1);

            // Act
            Task<string> llamada = Task.Run(() => herramientas.InformarHerramientaAsync(Destino));
            await enSondeo.Task.WaitAsync(TimeSpan.FromSeconds(30));
            HerramientasSsh.OlvidarSeccion(sesion, HerramientasSsh.SeccionInfoEnum.Busqueda);
            _ = seguir.TrySetResult();
            string respuesta = await llamada.WaitAsync(TimeSpan.FromSeconds(30));

            // Assert
            _ = respuesta.Should().Contain("sistema (recién comprobado, ").And.Contain("ssh_search (guardado, comprobado a las ");
        }
    }
}

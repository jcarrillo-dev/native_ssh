using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Info
{
    // Una sección de ssh_info que una herramienta olvida (le dio 127 con lo guardado: OlvidarSeccion) mientras otra ssh_info
    // la está comprobando no se vuelve a guardar con lo que ese sondeo vio antes del 127.
    public sealed class InfoOlvidoTests
    {
        private const string Destino = "ana@srv";

        [Fact]
        public async Task SeccionOlvidadaDuranteUnSondeo_NoSeVuelveAGuardar()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            TaskCompletionSource enSondeo = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int sondeos = 0;
            FabricaFalsa fabrica = new(comando =>
            {
                bool isSondeo = comando.Contains("v fin si", StringComparison.Ordinal);
                if (isSondeo && Interlocked.Increment(ref sondeos) == 2)
                {
                    _ = enSondeo.TrySetResult();
                    _ = soltar.Task.Wait(TimeSpan.FromSeconds(30));
                }

                return isSondeo ? new RespuestaFalsa("motor=cmc=\nfin=c2k=\n") : new RespuestaFalsa("fin=c2k=\n");
            })
            { HuellaHost = "ssh-ed25519 SHA256:misma" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            _ = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search");

            // Act
            Task<string> enCurso = Task.Run(() => herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search"));
            await enSondeo.Task.WaitAsync(TimeSpan.FromSeconds(30));
            HerramientasSsh.OlvidarSeccion(gestor.ObtenerSesion(Destino), HerramientasSsh.SeccionInfoEnum.Busqueda);
            _ = soltar.TrySetResult();
            _ = await enCurso.WaitAsync(TimeSpan.FromSeconds(30));

            // Assert
            _ = gestor.ObtenerSesion(Destino).Info!.Secciones.Keys.Should().NotContain("ssh_search");
        }
    }
}

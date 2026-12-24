using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Como DesconexionQueNoTerminaBien_ConSuCambioRegistrado_LoDeDetrasLlamaASuHerramienta, con el ssh_disconnect de verdad
    // (HerramientasSsh.DesconectarAsync y GestorSesiones.DesconectarConLimpiezaAsync, que registra el cambio) por el filtro de
    // llegadas: su cierre espera a una llamada en curso que anotó la sesión, que tiene un secreto (no responde hasta que la prueba
    // la suelta), el cliente lo cancela mientras espera, y lo de detrás llama a su herramienta, porque las sesiones ya salieron
    // del gestor. Sin el registro en DesconectarConLimpiezaAsync, lo de detrás fallaba con el texto de un ssh_disconnect que no
    // se completó; la prueba de arriba lo registra ella misma y no lo veía.
    public sealed partial class LlegadasPeticionesTests
    {
        [Fact]
        public async Task DesconexionDeVerdadCanceladaMientrasCierra_LoDeDetrasLlamaASuHerramienta()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(60) };
            FabricaFalsa fabrica = new(comando => new RespuestaFalsa($"eco:{comando}\n", 0));
            GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                HerramientasSsh h = new(gestor, opciones);
                ResultadoComando abierta = await h.EjecutarAsync(Destino, "a", esperarSegundos: 10).ComoComando();
                _ = abierta.Estado.Should().Be(EstadoPeticionEnum.Completado, abierta.Salida);
                SesionShell sesion = gestor.ListarSesiones().Single();
                _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes("CambioRegistrado-6Pw2")).Should().NotBeNull();
                TaskCompletionSource esperando = new(TaskCreationOptions.RunContinuationsAsynchronously);
                sesion.Secretos.ConsultaPrueba = consulta =>
                {
                    if (consulta == "esperar")
                        _ = esperando.TrySetResult();
                };
                Task<CallToolResult> retenida = FiltroPrueba.PorElFiltro(async () =>
                {
                    _ = gestor.Seleccionar(gestor.ParsearDestino(Destino));
                    await soltar.Task.ConfigureAwait(false);
                    return new CallToolResult();
                });
                LlegadasPeticiones llegadas = new(TimeProvider.System);
                string desconexion = $"{{\"destino\":\"{Destino}\"}}";
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_disconnect", desconexion)));
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
                TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
                using CancellationTokenSource cancelacion = new();
                Task<CallToolResult> enDesconexion = llegadas.Filtro(async (_, token) =>
                {
                    ResultadoAccion cerrada = await h.DesconectarAsync(Destino, token).ConfigureAwait(false);
                    return new CallToolResult { Content = [new TextContentBlock { Text = cerrada.Mensaje }] };
                })(Contexto(new RequestId(1), "ssh_disconnect", desconexion), cancelacion.Token).AsTask();
                await esperando.Task.WaitAsync(EsperasPrueba.LimiteShell);

                // Act
                Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
                bool isConLaDesconexionEnCurso = llamado.Task.IsCompleted;
                await cancelacion.CancelAsync();
                Exception? errorDesconexion = await Record.ExceptionAsync(() => enDesconexion.WaitAsync(EsperasPrueba.LimiteShell));
                CallToolResult resultado = await detras.WaitAsync(EsperasPrueba.LimiteShell);
                _ = soltar.TrySetResult();
                _ = await retenida.WaitAsync(EsperasPrueba.LimiteShell);

                // Assert
                using AssertionScope condiciones = new();
                _ = errorDesconexion.Should().BeAssignableTo<OperationCanceledException>("el cliente canceló el ssh_disconnect mientras esperaba su cierre");
                _ = isConLaDesconexionEnCurso.Should().BeFalse("ssh_exec espera al ssh_disconnect de su destino");
                _ = llamado.Task.IsCompleted.Should().BeTrue("las sesiones ya salieron del gestor: lo de detrás tiene la conexión nueva y llama a su herramienta; " + Texto(resultado));
                _ = (resultado.IsError == true).Should().BeFalse(Texto(resultado));
                _ = gestor.ListarSesiones().Should().BeEmpty();
                _ = llegadas.Pendientes.Should().Be(0);
            }
            finally
            {
                _ = soltar.TrySetResult();
                await gestor.DisposeAsync();
            }
        }
    }
}

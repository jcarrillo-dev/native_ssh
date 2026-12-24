using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion.Shell
{
    public sealed partial class SesionShellTests
    {
        // Con ssh_disconnect (el cierre de la sesión, DisposeAsync), la orden que el bucle ya tomó y aún no había empezado a
        // enviar (retenida entre tomarla y decidir su envío: TrasTomarPeticionPrueba) termina diciendo que el comando no llegó
        // al servidor y que se puede repetir, en la sesión nueva, que empieza en $HOME; no que la sesión se cerró «durante la
        // ejecución», que haría buscar efectos que no hubo, ni que no se envió «nada» (la inicialización de un shell que se
        // abría ya se escribió). Como ResetConLaOrdenTomadaSinEnviar_…, en el cierre.
        [Fact]
        public async Task CierreConLaOrdenTomadaSinEnviar_SuFinalDiceQueNoSeEnvioYQueSePuedeRepetir()
        {
            // Arrange
            TaskCompletionSource puerta = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource retenidaTomada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, Opciones() with
            {
                TrasTomarPeticionPrueba = peticion =>
                {
                    if (peticion.Comando != "orden_sin_enviar")
                        return Task.CompletedTask;
                    _ = retenidaTomada.TrySetResult();
                    return puerta.Task;
                }
            });
            _ = await EjecutarAsync(sesion, "hola");
            Peticion orden = Nueva("orden_sin_enviar");
            sesion.Encolar(orden);
            await retenidaTomada.Task.WaitAsync(Limite);

            // Act: el cierre empieza con la orden retenida (marca la sesión cerrada antes de su primera espera); después se
            // suelta la orden.
            Task cierre;
            try
            {
                cierre = sesion.DisposeAsync().AsTask();
            }
            finally
            {
                _ = puerta.TrySetResult();
            }

            await cierre.WaitAsync(Limite);
            await orden.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = (orden.Estado, orden.CodigoSalida, orden.IsEnvioIniciado).Should().Be((EstadoPeticionEnum.Cancelado, 130, false));
            _ = orden.Aviso.Should().Contain("el comando, que no llegó al servidor").And.Contain("se puede repetir").And.Contain("$HOME").And.NotContain("nada al servidor").And.NotContain("durante la ejecución");
        }

        // La que ya se había enviado sigue con el final de siempre: la sesión se cerró durante su ejecución.
        [Fact]
        public async Task CierreConUnComandoYaEnviado_SuFinalDiceQueLaSesionSeCerroDuranteLaEjecucion()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => colgado.IsComandoEnviado);

            // Act
            await sesion.DisposeAsync().AsTask().WaitAsync(Limite);
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = (colgado.Estado, colgado.CodigoSalida, colgado.IsEnvioIniciado).Should().Be((EstadoPeticionEnum.Cancelado, 130, true));
            _ = colgado.Aviso.Should().Be("La sesión se cerró durante la ejecución.");
        }
    }
}

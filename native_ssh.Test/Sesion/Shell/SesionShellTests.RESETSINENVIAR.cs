using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    public sealed partial class SesionShellTests
    {
        // El final de la orden que ssh_reset_shell para antes de que empiece su envío (con el shell abierto, retenida entre
        // tomarla y decidir su envío: TrasTomarPeticionPrueba) dice que el comando no llegó al servidor y que se puede repetir,
        // con vaciarCola o sin ella; no que se cerró «el shell de este comando», que nunca le llegó (el modelo buscaría efectos
        // que no hubo), ni que no se envió «nada» (si la orden abría el shell, su inicialización ya se escribió y el login
        // corrió). La ya enviada sigue con el aviso de siempre (ResetConUnComandoEnMarcha_LaPeticionTerminaTrasCerrarseElCanal).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResetConLaOrdenTomadaSinEnviar_SuFinalDiceQueNoSeEnvioYQueSePuedeRepetir(bool isVaciarCola)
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

            // Act
            try
            {
                _ = sesion.SolicitarResetConLimpieza(isVaciarCola: isVaciarCola);
            }
            finally
            {
                _ = puerta.TrySetResult();
            }

            await orden.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = (orden.Estado, orden.CodigoSalida, orden.IsEnvioIniciado).Should().Be((EstadoPeticionEnum.Cancelado, 130, false));
            _ = orden.Aviso.Should().Contain("este comando, que no llegó al servidor").And.Contain("se puede repetir").And.NotContain("nada al servidor").And.NotContain("cerró el shell de este comando");
        }
    }
}

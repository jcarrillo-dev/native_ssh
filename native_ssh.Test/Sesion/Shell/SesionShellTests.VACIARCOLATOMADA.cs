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
        // ssh_reset_shell con vaciarCola=true nombra también la orden que el bucle ya había tomado y aún no había enviado (aquí,
        // esperando la conexión): el reset la para sin enviarla, como a las de la cola, y va delante de ellas. La que ya se
        // envió no se nombra: la cubre «el comando en ejecución termina Cancelado»
        // (ResetConVaciarCola_ConElCierreSinConfirmar_LaEncoladaNoEmpiezaEnElShellNuevo).
        [Fact]
        public async Task ResetConVaciarCola_LaTomadaSinEnviar_SeNombraDelanteDeLasDeLaCola()
        {
            // Arrange
            using SemaphoreSlim conexion = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoConexion = conexion };
            await using SesionShell sesion = Crear(fabrica);
            Peticion tomada = Nueva("hola");
            Peticion encolada = Nueva("adios");
            sesion.Encolar(tomada);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.ConexionesRetenidas == 1 && sesion.PeticionActual is not null);
            sesion.Encolar(encolada);

            // Act
            LimpiezaGuardados limpieza;
            try
            {
                limpieza = sesion.SolicitarResetConLimpieza(isVaciarCola: true);
            }
            finally
            {
                _ = conexion.Release(10);
            }

            await tomada.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = limpieza.QuitadasDeLaCola.Should().Equal(tomada.IdTexto, encolada.IdTexto);
            _ = (tomada.Estado, tomada.IsEnvioIniciado).Should().Be((EstadoPeticionEnum.Cancelado, false));
        }

        // Con el shell ya abierto, la orden recién tomada por el bucle y aún sin enviar (retenida entre tomarla y decidir su
        // envío, TrasTomarPeticionPrueba): el reset con vaciarCola=true la para y la nombra, salvo si es el borrado de un
        // temporal de native_ssh (Peticion.IsSinReabrir), que el modelo no lanzó.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResetConVaciarCola_LaTomadaConElShellAbierto_SeNombraSalvoElBorradoDeUnTemporal(bool isBorrado)
        {
            // Arrange
            TaskCompletionSource puerta = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource retenidaTomada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, Opciones() with
            {
                TrasTomarPeticionPrueba = peticion =>
                {
                    if (peticion.Comando != "retenida")
                        return Task.CompletedTask;
                    _ = retenidaTomada.TrySetResult();
                    return puerta.Task;
                }
            });
            _ = await EjecutarAsync(sesion, "hola");
            Peticion retenida = new(Destino, "retenida", TimeSpan.FromSeconds(10), 1 << 20, TimeProvider.System) { IsSinReabrir = isBorrado };
            sesion.Encolar(retenida);
            await retenidaTomada.Task.WaitAsync(Limite);

            // Act
            LimpiezaGuardados limpieza;
            try
            {
                limpieza = sesion.SolicitarResetConLimpieza(isVaciarCola: true);
            }
            finally
            {
                _ = puerta.TrySetResult();
            }

            await retenida.Finalizacion.WaitAsync(Limite);

            // Assert
            string[] nombradas = isBorrado ? [] : [retenida.IdTexto];
            _ = (retenida.Estado, retenida.IsEnvioIniciado).Should().Be((EstadoPeticionEnum.Cancelado, false));
            _ = limpieza.QuitadasDeLaCola.Should().Equal(nombradas);
        }
    }
}

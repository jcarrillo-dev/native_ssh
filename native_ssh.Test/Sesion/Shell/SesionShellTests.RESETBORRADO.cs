using System.Diagnostics;
using System.Reflection;
using FluentAssertions;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    public sealed partial class SesionShellTests
    {
        // ssh_reset_shell espera a su borrado de guardarSalida como mucho PlazoLimpiezaGuardados + EsperaCierreCanalShell (3 s):
        // con el canal del borrado retenido (el servidor no lo abre), responde a los 3 s, sin esperar a que el borrado se rinda
        // (PlazoLimpiezaGuardados + MargenLimiteLocalExec, 5 s). Mide tiempos: va con las de Tiempos.
        [Fact]
        [Trait("Categoria", "Tiempos")]
        public async Task Reset_ConSuBorradoDeGuardarSalidaRetenido_RespondeAlAgotarSuEspera()
        {
            // Arrange: un shell con salidas guardadas (lo anota el bucle al enviar un guardarSalida, que el bash falso no simula).
            using SemaphoreSlim bloqueo = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoAperturaExec = bloqueo };
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            _ = typeof(SesionShell).GetMethod("DevolverShellsConGuardado", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(sesion, [new KeyValuePair<Guid, int>[] { new(Guid.NewGuid(), 1) }]);
            Stopwatch cronometro = Stopwatch.StartNew();

            // Act
            _ = await Task.Run(() => sesion.SolicitarResetConLimpieza()).WaitAsync(TimeSpan.FromSeconds(30));
            TimeSpan respuesta = cronometro.Elapsed;
            _ = bloqueo.Release(10);

            // Assert
            _ = respuesta.Should().BeGreaterThan(TimeSpan.FromSeconds(2.5), "espera a su borrado");
            _ = respuesta.Should().BeLessThan(TimeSpan.FromSeconds(4.5), "como mucho 3 s (más el cierre del canal, inmediato aquí), no hasta que el borrado se rinde a los 5 s");
        }
    }
}

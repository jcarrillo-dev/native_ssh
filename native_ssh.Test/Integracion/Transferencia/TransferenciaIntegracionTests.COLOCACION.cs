using System.Linq;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Transferencia;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // La colocación de una bajada frente a otro proceso de native_ssh con la misma bandeja que baja otro archivo al mismo
    // nombreLocal (simulado con otro gestor de sesiones y sin la exclusión del proceso: HerramientasSsh.ExclusionLocalPrueba).
    // La primera se detiene justo antes de renombrar su temporal ya comprobado (AntesDeColocarBajadaPrueba) y la otra empieza
    // entonces. Lo que la primera da por bajado y verificado tiene que ser lo que queda en el archivo; la otra, si no puede usar
    // el temporal, lo dice.
    public abstract partial class TransferenciaIntegracionTests
    {
        [Fact]
        public async Task OtroProcesoBajaAlMismoNombreLocal_LoQueSeDaPorVerificadoEsLoQueQueda()
        {
            // Arrange
            byte[] x = Aleatorio(3 * Trozo);
            byte[] y = Aleatorio(3 * Trozo);
            await File.WriteAllBytesAsync(Remoto("x.bin"), x);
            await File.WriteAllBytesAsync(Remoto("y.bin"), y);
            await using GestorSesiones otroProceso = new(_sshd.Fabrica(Opciones), new LimitadorConexiones(Opciones, TimeProvider.System), new RegistroPeticiones(Opciones, TimeProvider.System), Opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh otra = new(otroProceso, Opciones) { ExclusionLocalPrueba = "otro proceso", PausaEntreTrozos = TimeSpan.FromMilliseconds(300) };
            ResultadoComando? finOtra = null;
            int veces = 0;
            HerramientasSsh primera = new(_gestor, Opciones)
            {
                AntesDeColocarBajadaPrueba = async () =>
                {
                    if (Interlocked.Increment(ref veces) != 1)
                        return;

                    ResultadoComando lanzada = await otra.BajarArchivoAsync(Destino, Remoto("y.bin"), "dest.bin", overwrite: false, timeoutSegundos: 120, esperarSegundos: 0).ComoComando();
                    // Hasta que la otra baja sus trozos o termina (sin poder usar el temporal).
                    await EsperasPrueba.EsperarHastaAsync(() => otra.Estado().Transferencias?.SingleOrDefault(t => t.Id == lanzada.Id) is { Fase: "bajando" } or { Estado: not EstadoPeticionEnum.Ejecutando }, TimeSpan.FromSeconds(30));
                    finOtra = lanzada;
                }
            };

            // Act
            ResultadoComando r = await primera.BajarArchivoAsync(Destino, Remoto("x.bin"), "dest.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 120).ComoComando();
            ResultadoComando fin = r.Estado.IsFinal() ? r : await EsperarFinAsync(primera, r.Id);
            ResultadoComando lanzadaOtra = finOtra ?? throw new InvalidOperationException("la otra bajada no llegó a lanzarse");
            ResultadoComando terminadaOtra = lanzadaOtra.Estado.IsFinal() ? lanzadaOtra : await EsperarFinAsync(otra, lanzadaOtra.Id);
            byte[] final = await File.ReadAllBytesAsync(Path.Combine(Recepcion, "dest.bin"));

            // Assert: la primera dice verificado el sha256 de x, y el archivo es x; la otra no se dio por bajada.
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            _ = fin.Salida.Should().Contain(Convert.ToHexStringLower(SHA256.HashData(x))).And.Contain("Verificado");
            _ = final.AsSpan().SequenceEqual(x).Should().BeTrue("lo que la bajada da por bajado y verificado es lo que queda en el archivo");
            _ = terminadaOtra.Estado.Should().Be(EstadoPeticionEnum.Error, terminadaOtra.Salida);
            _ = terminadaOtra.Salida.Should().Contain("lo tiene abierto otra bajada", "la otra dice por qué no pudo usar el temporal");
            _ = terminadaOtra.Salida.Should().NotContain("reanudar", "el temporal es de la primera: repetir la llamada no reanuda nada de la otra")
                .And.Contain("no se ha tocado: esta bajada no llegó a abrirlo");
        }

        // Lo mismo, pero la otra se cancela (ssh_cancel) justo al ir a abrir el temporal que tiene la primera: una bajada
        // cancelada borra lo bajado, y borraba por su nombre el temporal de la primera (en Linux y macOS su bloqueo no impide
        // borrar el nombre), que después no tenía nada que colocar.
        [Fact]
        public async Task OtroProcesoCanceladoAlAbrirElTemporal_NoBorraElDeLaQueLoTiene()
        {
            // Arrange
            byte[] x = Aleatorio(3 * Trozo);
            byte[] y = Aleatorio(3 * Trozo);
            await File.WriteAllBytesAsync(Remoto("x.bin"), x);
            await File.WriteAllBytesAsync(Remoto("y.bin"), y);
            await using GestorSesiones otroProceso = new(_sshd.Fabrica(Opciones), new LimitadorConexiones(Opciones, TimeProvider.System), new RegistroPeticiones(Opciones, TimeProvider.System), Opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh otra = new(otroProceso, Opciones) { ExclusionLocalPrueba = "otro proceso" };
            ResultadoComando? cancelada = null;
            HerramientasSsh primera = new(_gestor, Opciones)
            {
                AntesDeColocarBajadaPrueba = async () =>
                {
                    if (cancelada is not null)
                        return;

                    // La otra se detiene al ir a abrir el temporal que ya existe (el de la primera) hasta que se pide cancelarla.
                    TaskCompletionSource llegada = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    using ManualResetEventSlim permiso = new();
                    ParcialBajada.AntesDeAbrirElExistentePrueba.Value = existente =>
                    {
                        _ = llegada.TrySetResult();
                        _ = permiso.Wait(TimeSpan.FromSeconds(60));
                    };
                    ResultadoComando lanzada = await otra.BajarArchivoAsync(Destino, Remoto("y.bin"), "dest.bin", overwrite: false, timeoutSegundos: 120, esperarSegundos: 0).ComoComando();
                    await llegada.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    // CancelarAsync pide la cancelación antes de su primera espera: la otra la ve al seguir.
                    Task<ResultadoComando> cancelacion = otra.CancelarAsync(lanzada.Id).ComoComando();
                    permiso.Set();
                    ResultadoComando respuesta = await cancelacion;
                    cancelada = respuesta.Estado.IsFinal() ? respuesta : await EsperarFinAsync(otra, lanzada.Id);
                }
            };

            // Act
            ResultadoComando r = await primera.BajarArchivoAsync(Destino, Remoto("x.bin"), "dest.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 120).ComoComando();
            ResultadoComando fin = r.Estado.IsFinal() ? r : await EsperarFinAsync(primera, r.Id);
            ResultadoComando terminadaOtra = cancelada ?? throw new InvalidOperationException("la otra bajada no llegó a cancelarse");

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            _ = fin.Salida.Should().Contain(Convert.ToHexStringLower(SHA256.HashData(x))).And.Contain("Verificado");
            _ = (await File.ReadAllBytesAsync(Path.Combine(Recepcion, "dest.bin"))).AsSpan().SequenceEqual(x).Should().BeTrue("la primera coloca lo que bajó y comprobó");
            _ = terminadaOtra.Estado.Should().Be(EstadoPeticionEnum.Cancelado, terminadaOtra.Salida);
            _ = terminadaOtra.Salida.Should().NotContain("Se borró", "el temporal era de la primera")
                .And.Contain("no se ha borrado: lo tiene abierto otra bajada");
        }
    }
}

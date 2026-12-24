using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    public abstract partial class TransferenciaIntegracionTests
    {
        // Tras subir los trozos, el temporal del servidor ya no cuadra con el archivo local (otro proceso cambió su primer trozo
        // mientras se subía el último): se reenvían una vez los trozos distintos, lo colocado es el archivo local y la respuesta
        // lo dice.
        [Fact]
        public async Task Subir_ConUnTrozoCambiadoEnElTemporal_ReenviaEseTrozoYColoca()
        {
            // Arrange: con un solo canal los trozos van en orden: al empezar a leer el tercero, los dos primeros ya están escritos.
            byte[] datos = EnEnvio("r.bin", Aleatorio(3 * Trozo));
            int origenes = 0;
            HerramientasSsh h = new(_gestor, Opciones with { CanalesTransferencia = 1 })
            {
                EnvolverOrigenPrueba = origen => Interlocked.Increment(ref origenes) != 3 ? origen : new LecturaQueDispara(origen, () =>
                {
                    string parcial = Directory.GetFiles(DirectorioParciales, "*.parcial").Single();
                    using FileStream archivo = new(parcial, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    archivo.Write([.. datos.Take(16).Select(b => (byte)~b)]);
                })
            };

            // Act
            ResultadoComando r = await h.SubirArchivoAsync(Destino, "r.bin", Remoto("r.bin"), esperarSegundos: 120).ComoComando();

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = r.Salida.Should().Contain("tras reenviar 1 trozo(s) que no cuadraban");
            _ = File.ReadAllBytes(Remoto("r.bin")).Should().Equal(datos);
            _ = origenes.Should().Be(4, "los tres trozos y el reenvío del primero");
        }
    }
}

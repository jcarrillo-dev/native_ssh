using System.Collections.Concurrent;
using System.Linq;
using System.Security.Cryptography;
using FluentAssertions;
using NativeSsh.Buffers;

namespace NativeSsh.Test.Buffers
{
    // El dueño de un FlujoBorrable lo suelta (Borrar) desde otro hilo mientras el que escribe en él sigue vivo: el lector de un
    // canal exec que una cancelación abandonó. Las tres consecuencias que se midieron, cada una con el orden forzado (barreras
    // en las etapas de la escritura, FlujoBorrable.EnEscrituraPrueba; nunca tiempos):
    // (a) una escritura tardía alquila un array que nadie devuelve;
    // (b) un Crecer a la vez que Borrar devuelve dos veces el mismo array (dos alquileres lo recibirían);
    // (c) la copia en curso cae en un array que ya volvió al pool, que puede tener otro dueño.
    public sealed class FlujoBorrableConcurrenciaTests
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(30);

        [Fact]
        public void Write_TrasBorrar_NoAlquilaNiEscribe()
        {
            // Arrange
            FlujoBorrable flujo = new();
            flujo.Write("antes"u8);
            flujo.Borrar();
            ConcurrentQueue<byte[]> alquilados = new();

            // Act
            PoolFijado.AlAlquilarPrueba.Value = alquilados.Enqueue;
            Action escribir = () => flujo.Write(RandomNumberGenerator.GetBytes(64));
            try
            {
                _ = escribir.Should().Throw<ObjectDisposedException>("nadie lee lo que se escriba en un flujo ya soltado por su dueño");
            }
            finally
            {
                PoolFijado.AlAlquilarPrueba.Value = null;
            }

            // Assert
            _ = alquilados.Should().BeEmpty("una escritura tardía no debe alquilar un array que nadie devolverá");
            _ = flujo.Bufer.Should().BeEmpty();
        }

        [Fact]
        public async Task Borrar_DuranteLaCopia_NingunArrayDevueltoRecibeLoEscrito()
        {
            // Arrange: el flujo ya tiene su array; el que escribe se para con el sitio de la copia elegido.
            FlujoBorrable flujo = new();
            flujo.Write(new byte[16]);
            byte[] marcador = RandomNumberGenerator.GetBytes(64);
            using SemaphoreSlim dentro = new(0);
            using SemaphoreSlim seguir = new(0);
            ConcurrentQueue<byte[]> devueltos = new();
            PoolFijado.AlDevolverPrueba.Value = devueltos.Enqueue;
            Task escritor;
            try
            {
                escritor = Task.Run(() =>
                {
                    FlujoBorrable.EnEscrituraPrueba.Value = (visto, etapa) =>
                    {
                        if (!ReferenceEquals(visto, flujo) || etapa != FlujoBorrable.EtapaEscrituraEnum.AntesDeCopiar)
                            return;
                        _ = dentro.Release();
                        _ = seguir.Wait(Limite);
                    };
                    flujo.Write(marcador);
                });

                // Act: el dueño lo suelta con la copia a medio hacer, y la copia sigue.
                _ = (await dentro.WaitAsync(Limite)).Should().BeTrue("el que escribe llega a la copia");
                flujo.Borrar();
                _ = seguir.Release();
                await escritor.WaitAsync(Limite);
            }
            finally
            {
                PoolFijado.AlDevolverPrueba.Value = null;
            }

            // Assert
            _ = devueltos.Where(array => array.AsSpan().IndexOf(marcador) >= 0).Should().BeEmpty("lo que copia el que escribe no puede caer en un array que ya volvió al pool");
            _ = flujo.Bufer.Should().BeEmpty();
        }

        [Fact]
        public async Task Borrar_MientrasCrece_CadaArrayVuelveUnaSolaVez()
        {
            // Arrange: el flujo tiene un array lleno casi entero; la escritura siguiente lo hace crecer y se para antes de
            // soltar el anterior.
            FlujoBorrable flujo = new();
            flujo.Write(new byte[1000]);
            byte[] anterior = flujo.Bufer;
            using SemaphoreSlim dentro = new(0);
            using SemaphoreSlim seguir = new(0);
            (byte[] Array, bool IsAlquiler)[] vistos;
            using (SucesosPoolFijado sucesos = new())
            {
                Task escritor = Task.Run(() =>
                {
                    FlujoBorrable.EnEscrituraPrueba.Value = (visto, etapa) =>
                    {
                        if (!ReferenceEquals(visto, flujo) || etapa != FlujoBorrable.EtapaEscrituraEnum.AlCrecer)
                            return;
                        _ = dentro.Release();
                        _ = seguir.Wait(Limite);
                    };
                    flujo.Write(new byte[100]);
                });

                // Act
                _ = (await dentro.WaitAsync(Limite)).Should().BeTrue("la escritura llega a crecer");
                flujo.Borrar();
                _ = seguir.Release();
                await escritor.WaitAsync(Limite);
                vistos = sucesos.Vistos;
            }

            // Assert: el anterior, devuelto una vez; el nuevo, alquilado y devuelto (nadie se queda con él).
            _ = vistos.Count(s => !s.IsAlquiler && ReferenceEquals(s.Array, anterior)).Should().Be(1, "un array devuelto dos veces queda dos veces en el pool y dos alquileres lo reciben");
            _ = SucesosPoolFijado.SinDevolver(vistos).Should().BeEmpty("todo lo que el flujo alquiló vuelve al pool");
            _ = SucesosPoolFijado.DevueltosDosVeces(vistos).Should().BeEmpty();
        }
    }
}

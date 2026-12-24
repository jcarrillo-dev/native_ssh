using System.Buffers;
using System.Runtime.InteropServices;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.DependencyInjection;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    public sealed class FabricaPoolMemoriaBorrableTests
    {
        private sealed class FabricaQueGuarda : IMemoryPoolFactory<byte>
        {
            public List<PoolQueGuarda> Pools { get; } = [];

            public MemoryPool<byte> Create(MemoryPoolOptions? options = null)
            {
                PoolQueGuarda pool = new();
                Pools.Add(pool);
                return pool;
            }
        }

        private sealed class PoolQueGuarda : MemoryPool<byte>
        {
            public List<byte[]> Arrays { get; } = [];

            public int LiberacionesPropietarios { get; private set; }

            public bool IsLiberado { get; private set; }

            public override int MaxBufferSize => 4096;

            public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
            {
                byte[] array = new byte[Math.Max(minBufferSize, 128)];
                Arrays.Add(array);
                return new Propietario(array, () => LiberacionesPropietarios++);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    IsLiberado = true;
            }

            private sealed class Propietario(byte[] array, Action alLiberar) : IMemoryOwner<byte>
            {
                private bool _isLiberado;

                public Memory<byte> Memory => _isLiberado ? throw new ObjectDisposedException(nameof(Propietario)) : array;

                public void Dispose()
                {
                    if (_isLiberado)
                        return;
                    _isLiberado = true;
                    alLiberar();
                }
            }
        }

        [Fact]
        public void LiberarBloque_PoneACeroElArrayInternoYEsIdempotente()
        {
            // Arrange
            FabricaQueGuarda interna = new();
            FabricaPoolMemoriaBorrable fabrica = new(interna);
            MemoryPool<byte> pool = fabrica.Create();
            IMemoryOwner<byte> bloque = pool.Rent(96);
            "QZBLOQUE_BORRABLE_9876"u8.CopyTo(bloque.Memory.Span);
            bool isAntes = interna.Pools[0].Arrays[0].AsSpan().IndexOf("QZBLOQUE_BORRABLE_9876"u8) >= 0;

            // Act
            bloque.Dispose();
            bloque.Dispose();
            Action leerDespues = () => _ = bloque.Memory;
            pool.Dispose();

            // Assert
            _ = isAntes.Should().BeTrue();
            _ = interna.Pools[0].Arrays[0].AsSpan().IndexOf("QZBLOQUE_BORRABLE_9876"u8).Should().Be(-1);
            _ = interna.Pools[0].LiberacionesPropietarios.Should().Be(1);
            _ = leerDespues.Should().Throw<ObjectDisposedException>();
            _ = interna.Pools[0].IsLiberado.Should().BeTrue();
        }

        // El envoltorio conserva la fábrica que hubiera registrada, venga como instancia o como función: sin ella, los bloques
        // saldrían del pool compartido y no del de Kestrel.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Envolver_ConUnaFabricaRegistradaComoInstanciaOComoFuncion_LosBloquesSalenDeElla(bool isInstancia)
        {
            // Arrange
            FabricaQueGuarda registrada = new();
            ServiceCollection servicios = new();
            _ = isInstancia
                ? servicios.AddSingleton<IMemoryPoolFactory<byte>>(registrada)
                : servicios.AddSingleton<IMemoryPoolFactory<byte>>(_ => registrada);

            // Act
            FabricaPoolMemoriaBorrable.Envolver(servicios);
            using ServiceProvider proveedor = servicios.BuildServiceProvider();
            IMemoryPoolFactory<byte> fabrica = proveedor.GetRequiredService<IMemoryPoolFactory<byte>>();
            using MemoryPool<byte> pool = fabrica.Create();
            using IMemoryOwner<byte> bloque = pool.Rent(96);

            // Assert
            _ = fabrica.Should().BeOfType<FabricaPoolMemoriaBorrable>();
            _ = registrada.Pools.Should().ContainSingle().Which.Arrays.Should().ContainSingle();
        }

        [Fact]
        public void EnvolverConstructorHttp_ConservaPoolDeKestrelYPoneACeroAlLiberar()
        {
            // Arrange
            WebApplicationBuilder web = Arranque.CrearConstructorHttp();
            int maximoDeKestrel;
            using (ServiceProvider sinEnvolver = web.Services.BuildServiceProvider())
            using (MemoryPool<byte> poolDeKestrel = sinEnvolver.GetRequiredService<IMemoryPoolFactory<byte>>().Create())
                maximoDeKestrel = poolDeKestrel.MaxBufferSize;
            FabricaPoolMemoriaBorrable.Envolver(web.Services);
            using ServiceProvider proveedor = web.Services.BuildServiceProvider();
            IMemoryPoolFactory<byte> fabrica = proveedor.GetRequiredService<IMemoryPoolFactory<byte>>();
            using MemoryPool<byte> pool = fabrica.Create();
            IMemoryOwner<byte> bloque = pool.Rent(256);
            bool isRespaldadoPorArray = MemoryMarshal.TryGetArray(bloque.Memory, out ArraySegment<byte> segmento);
            "QZKESTREL_PINNED_POOL_4321"u8.CopyTo(bloque.Memory.Span);
            bool isAntes = segmento.AsSpan().IndexOf("QZKESTREL_PINNED_POOL_4321"u8) >= 0;

            // Act
            bloque.Dispose();

            // Assert
            _ = fabrica.Should().BeOfType<FabricaPoolMemoriaBorrable>();
            _ = maximoDeKestrel.Should().BeLessThan(MemoryPool<byte>.Shared.MaxBufferSize, "el pool de Kestrel es de bloques fijos y se distingue así del compartido");
            _ = pool.MaxBufferSize.Should().Be(maximoDeKestrel, "por debajo del envoltorio sigue el pool de Kestrel, no el compartido");
            _ = isRespaldadoPorArray.Should().BeTrue();
            _ = isAntes.Should().BeTrue();
            _ = segmento.AsSpan().IndexOf("QZKESTREL_PINNED_POOL_4321"u8).Should().Be(-1);
        }
    }
}

using System.Buffers;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Connections;

namespace NativeSsh.Transporte
{
    // Envuelve la fábrica de pools de memoria de Kestrel (IMemoryPoolFactory<byte>) para poner a cero cada bloque alquilado
    // justo antes de devolverlo al pool interno (IMemoryOwner<byte>.Dispose). Con un cierre abrupto por RST, SocketConnection
    // completa el PipeWriter de entrada con ConnectionResetException y libera los segmentos del Pipe al cerrarse el transporte,
    // sin que EntradaConexionBorrable llegue a recibirlos en TryRead; al borrar aquí al liberar cada propietario, ningún bloque
    // devuelto al PinnedBlockMemoryPool de Kestrel conserva bytes de la conexión en reposo.
    public sealed class FabricaPoolMemoriaBorrable(IMemoryPoolFactory<byte>? interna = null) : IMemoryPoolFactory<byte>
    {
        public static void Envolver(IServiceCollection servicios)
        {
            ArgumentNullException.ThrowIfNull(servicios);
            for (int i = servicios.Count - 1; i >= 0; i--)
            {
                ServiceDescriptor actual = servicios[i];
                if (!actual.IsKeyedService && actual.ServiceType == typeof(IMemoryPoolFactory<byte>))
                {
                    servicios[i] = ServiceDescriptor.Singleton<IMemoryPoolFactory<byte>>(sp => CrearDesdeDescriptor(actual, sp));
                    return;
                }
            }

            _ = servicios.AddSingleton<IMemoryPoolFactory<byte>>(_ => new FabricaPoolMemoriaBorrable());
        }

        public MemoryPool<byte> Create(MemoryPoolOptions? options = null) =>
            new PoolBorrable(interna is not null ? interna.Create(options) : MemoryPool<byte>.Shared, isPoseida: interna is not null);

        private static FabricaPoolMemoriaBorrable CrearDesdeDescriptor(ServiceDescriptor anterior, IServiceProvider servicios) =>
            anterior.ImplementationInstance is IMemoryPoolFactory<byte> instancia
                ? new FabricaPoolMemoriaBorrable(instancia)
                : anterior.ImplementationFactory is { } fabrica
                ? new FabricaPoolMemoriaBorrable((IMemoryPoolFactory<byte>)fabrica(servicios))
                : new FabricaPoolMemoriaBorrable();

        private sealed class PoolBorrable(MemoryPool<byte> interna, bool isPoseida) : MemoryPool<byte>
        {
            public override int MaxBufferSize => interna.MaxBufferSize;

            public override IMemoryOwner<byte> Rent(int minBufferSize = -1) => new PropietarioBorrable(interna.Rent(minBufferSize));

            protected override void Dispose(bool disposing)
            {
                if (disposing && isPoseida)
                    interna.Dispose();
            }
        }

        private sealed class PropietarioBorrable(IMemoryOwner<byte> interna) : IMemoryOwner<byte>
        {
            private IMemoryOwner<byte>? _interna = interna;

            public Memory<byte> Memory => (_interna ?? throw new ObjectDisposedException(nameof(PropietarioBorrable))).Memory;

            public void Dispose()
            {
                IMemoryOwner<byte>? propietario = Interlocked.Exchange(ref _interna, null);
                if (propietario is null)
                    return;

                try
                {
                    CryptographicOperations.ZeroMemory(propietario.Memory.Span);
                }
                finally
                {
                    propietario.Dispose();
                }
            }
        }
    }
}

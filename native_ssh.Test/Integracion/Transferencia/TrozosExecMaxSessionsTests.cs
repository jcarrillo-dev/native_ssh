using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // ssh_upload_file por la vía de reserva (servidor sin sftp: un canal exec con dd por trozo) contra un sshd real con
    // MaxSessions 2: el shell y un único canal de trozo a la vez, sin ninguna otra operación. El segundo trabajador ve su canal
    // rechazado de verdad por el servidor mientras el primero sube el suyo; el cruce de los dos (el primero termina su trozo y
    // encuentra la cola vacía antes de que el rechazado devuelva el suyo) se coloca con los ganchos de pruebas de los trozos
    // (HerramientasSsh.TrozosPrueba) y con una fábrica que abre el segundo canal solo cuando el servidor confirmó el primero,
    // sin plazos. Antes la subida fallaba diciendo que el servidor rechazó todos los canales «ocupado por otras
    // operaciones», con un trozo ya subido y el canal libre; ahora termina, con todos los trozos y por la vía exec.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class TrozosExecMaxSessionsTests : IAsyncLifetime
    {
        private const int Trozo = 64 * 1024;

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_trozosmax_{Guid.NewGuid():N}")).FullName;
        private readonly SshdPropio _sshd = new("MaxSessions 2");
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        [Fact]
        public async Task SegundoCanalRechazadoMientrasElPrimeroTermina_LaSubidaSigueConElCanalLibre()
        {
            // Arrange
            TaskCompletionSource rechazado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource colaVacia = new(TaskCreationOptions.RunContinuationsAsynchronously);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with
            {
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns"),
                TamanoTrozoTransferencia = Trozo,
                CanalesTransferencia = 2
            };
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            FabricaRetenedora fabrica = new(_sshd.Sshd.Fabrica(opciones), rechazado.Task);
            _gestor = new GestorSesiones(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones)
            {
                TrozosPrueba = new HerramientasSsh.GanchosTrozosPrueba(
                    AlRechazarseExec: async () =>
                    {
                        // El servidor ya rechazó este canal: el primero puede terminar su trozo; este devuelve el suyo a la cola
                        // solo cuando el primero la haya encontrado vacía.
                        _ = rechazado.TrySetResult();
                        await colaVacia.Task.WaitAsync(EsperasPrueba.LimiteShell);
                    },
                    AlVerColaVacia: () => colaVacia.TrySetResult())
            };
            BandejaLocal bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.Asegurar();
            byte[] datos = new byte[2 * Trozo];
            Random.Shared.NextBytes(datos);
            File.WriteAllBytes(Path.Combine(bandeja.Envio, "dos.bin"), datos);
            string remoto = Path.Combine(_directorio, "subido.bin");
            // El shell abierto ocupa una de las dos sesiones.
            _ = await h.EjecutarAsync(_sshd.Sshd.Destino.Clave, "true", esperarSegundos: 30).ComoComando();

            // Act
            ResultadoComando r = await h.SubirArchivoAsync(_sshd.Sshd.Destino.Clave, "dos.bin", remoto, esperarSegundos: 120).ComoComando();

            // Assert
            _ = rechazado.Task.IsCompleted.Should().BeTrue("el servidor rechazó de verdad el segundo canal");
            _ = r.Salida.Should().NotContain("rechazó todos los canales");
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = r.Salida.Should().Contain("Vía exec");
            _ = File.ReadAllBytes(remoto).Should().Equal(datos);
        }

        // Decorador de la fábrica real: el primer canal de trozo (exec con entrada) no termina su entrada hasta que el servidor
        // haya rechazado el segundo; el segundo no se abre hasta que el servidor confirmó el primero (así el rechazo es del
        // servidor: MaxSessions 2 con el shell y el primero).
        private sealed class FabricaRetenedora(IFabricaConexion interna, Task rechazado) : IFabricaConexion
        {
            private readonly TaskCompletionSource _primeroAbierto = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _canalesTrozo;

            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new ConexionRetenedora(await interna.ConectarAsync(destino, cancellationToken), this);

            private sealed class ConexionRetenedora(IConexionSsh interna, FabricaRetenedora fabrica) : IConexionSsh
            {
                public bool IsConectada => interna.IsConectada;
                public IPAddress? DireccionRemota => interna.DireccionRemota;
                public bool IsServidorWindows => interna.IsServidorWindows;
                public string? HuellaHost => interna.HuellaHost;
                public string? DescripcionSsh => interna.DescripcionSsh;

                public ICanalShell AbrirShell(bool isSinPerfil) => interna.AbrirShell(isSinPerfil);

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);

                public async Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    if (entrada is null)
                        return await interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

                    int orden = Interlocked.Increment(ref fabrica._canalesTrozo);
                    if (orden == 1)
                    {
                        using FlujoFinRetenido retenido = new(entrada, fabrica._rechazado);
                        return await interna.EjecutarExecConFlujoAsync(comando, retenido, salida, maxBytesErrores, alAvanzar, () =>
                        {
                            alConfirmarseApertura();
                            _ = fabrica._primeroAbierto.TrySetResult();
                        }, cancellationToken);
                    }

                    if (orden == 2)
                        await fabrica._primeroAbierto.Task.WaitAsync(EsperasPrueba.LimiteShell, cancellationToken);
                    return await interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);
                }

                public ICanalSftp AbrirSftp() => interna.AbrirSftp();

                public void Dispose() => interna.Dispose();
            }

            private readonly Task _rechazado = rechazado;
        }

        // La entrada del primer canal: da sus bytes y, al llegar al final, espera a que el segundo canal se haya rechazado.
        private sealed class FlujoFinRetenido(Stream interno, Task antesDelFin) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int leidos = interno.Read(buffer, offset, count);
                if (leidos == 0)
                    antesDelFin.WaitAsync(EsperasPrueba.LimiteShell).GetAwaiter().GetResult();
                return leidos;
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                int leidos = await interno.ReadAsync(buffer, cancellationToken);
                if (leidos == 0)
                    await antesDelFin.WaitAsync(EsperasPrueba.LimiteShell, cancellationToken);
                return leidos;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}

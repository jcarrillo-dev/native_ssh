using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // ssh_status de una bajada por sftp cuyo primer canal ya mueve bytes mientras el reparto aún no ha seguido (en producción,
    // esa continuación va al grupo de hilos y puede tardar): la transferencia ya dice su vía, sftp, y no sale sin ella.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class ViaEnElEstadoTests : IAsyncLifetime
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(10);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_via_{Guid.NewGuid():N}")).FullName;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        [Fact]
        public async Task BajadaPorSftp_ConElPrimerTrozoEnCurso_ElEstadoYaDiceLaVia()
        {
            // Arrange
            byte[] datos = new byte[1000];
            Random.Shared.NextBytes(datos);
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns")
            };
            _ = Directory.CreateDirectory(Path.GetDirectoryName(opciones.PrefijoParciales)!);
            FabricaPrimerTrozoRetenido fabrica = new(datos);
            TaskCompletionSource soltarReparto = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones)
            {
                TrozosPrueba = new HerramientasSsh.GanchosTrozosPrueba(null, null, () => soltarReparto.Task.WaitAsync(Limite))
            };
            ResultadoComando lanzada = await h.BajarArchivoAsync("ana@servidor", "/srv/uno.bin", "uno.bin", esperarSegundos: 0).ComoComando();
            await fabrica.LeyendoPrimero.Task.WaitAsync(Limite);

            // Act
            ResultadoEstado estado = h.Estado();
            soltarReparto.SetResult();
            fabrica.Soltar.SetResult();
            ResultadoComando fin = await h.LeerSalidaAsync(lanzada.Id, esperarSegundos: 10).ComoComando();

            // Assert
            _ = estado.Transferencias.Should().ContainSingle().Which.Via.Should().Be("sftp", "el canal sftp ya está moviendo el primer trozo");
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            _ = File.ReadAllBytes(Path.Combine(opciones.RutaBandeja, "recv", "uno.bin")).Should().Equal(datos);
        }

        // ssh_disconnect con una bajada por sftp en curso cuenta el canal sftp que corta entre los canales aparte del shell, sin
        // llamarlo canal exec (es lo que cuenta canalesExecActivos en ssh_status: también los canales sftp de las transferencias).
        [Fact]
        public async Task Desconectar_ConUnaBajadaPorSftpEnCurso_NombraElCanalCortadoSinLlamarloExec()
        {
            // Arrange
            byte[] datos = new byte[1000];
            Random.Shared.NextBytes(datos);
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns")
            };
            _ = Directory.CreateDirectory(Path.GetDirectoryName(opciones.PrefijoParciales)!);
            FabricaPrimerTrozoRetenido fabrica = new(datos);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            ResultadoComando lanzada = await h.BajarArchivoAsync("ana@servidor", "/srv/uno.bin", "uno.bin", esperarSegundos: 0).ComoComando();
            await fabrica.LeyendoPrimero.Task.WaitAsync(Limite);

            // Act
            ResultadoAccion desconexion = await h.DesconectarAsync("ana@servidor");
            fabrica.Soltar.SetResult();
            _ = await h.LeerSalidaAsync(lanzada.Id, esperarSegundos: 10).ComoComando();

            // Assert
            _ = desconexion.Mensaje.Should().Contain("El cierre cortó 1 canal aparte en curso").And.Contain("sftp").And.NotContain("canal exec");
        }

        // Un servidor con sftp: el sha256 del archivo por exec y los trozos por sftp; la primera lectura avisa y espera a Soltar.
        private sealed class FabricaPrimerTrozoRetenido(byte[] datos) : IFabricaConexion
        {
            private int _lecturas;

            public TaskCompletionSource LeyendoPrimero { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Soltar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                Task.FromResult<IConexionSsh>(new Conexion(this));

            private byte[] Comprobacion => Encoding.UTF8.GetBytes($"H sha256sum\nS {datos.Length}\nW {Convert.ToHexStringLower(SHA256.HashData(datos))}\n");

            private static ResultadoCanalExec Resultado(string comando, ReadOnlyMemory<byte> salida, long? bytesFlujo) => new(0, null, salida, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaErrores(ScriptExec.Nonce(comando)) + ConstructorComandoExec.LineaFinErrores(ScriptExec.Nonce(comando))), false, true)
            {
                NonceInicio = ScriptExec.Nonce(comando),
                Fin = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFin(ScriptExec.Nonce(comando), 0, (int)(bytesFlujo ?? salida.Length))),
                BytesFlujo = bytesFlujo
            };

            private sealed class Conexion(FabricaPrimerTrozoRetenido dueno) : IConexionSsh
            {
                public bool IsConectada => true;
                public IPAddress? DireccionRemota => IPAddress.Loopback;
                public bool IsServidorWindows => false;
                public string? HuellaHost => "SHA256:falsa";
                public string? DescripcionSsh => "falsa";

                public ICanalShell AbrirShell(bool isSinPerfil) => throw new NotSupportedException();

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    alConfirmarseApertura();
                    return Task.FromResult(Resultado(comando, dueno.Comprobacion, null));
                }

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    alConfirmarseApertura();
                    byte[] bytes = dueno.Comprobacion;
                    salida!.Write(bytes);
                    alAvanzar(bytes.Length);
                    return Task.FromResult(Resultado(comando, ReadOnlyMemory<byte>.Empty, bytes.Length));
                }

                public ICanalSftp AbrirSftp() => new CanalSftp(dueno);

                public void Dispose()
                {
                }
            }

            private sealed class CanalSftp(FabricaPrimerTrozoRetenido dueno) : ICanalSftp
            {
                public void Escribir(string ruta, long desplazamiento, Stream origen) => throw new NotSupportedException();

                public long Leer(string ruta, long desplazamiento, long longitud, Stream destino, Action<long> alAvanzar)
                {
                    if (Interlocked.Increment(ref dueno._lecturas) == 1)
                    {
                        _ = dueno.LeyendoPrimero.TrySetResult();
                        _ = dueno.Soltar.Task.Wait(Limite);
                    }

                    int n = (int)Math.Min(longitud, dueno.Datos.Length - desplazamiento);
                    destino.Write(dueno.Datos, (int)desplazamiento, n);
                    alAvanzar(n);
                    return n;
                }

                public void Dispose()
                {
                }
            }

            private byte[] Datos => datos;
        }
    }
}

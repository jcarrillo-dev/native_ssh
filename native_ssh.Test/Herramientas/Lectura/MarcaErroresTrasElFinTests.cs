using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Herramientas.Lectura
{
    // Un ~/.bashrc con 'exec 2> >(tee …)' repite en stdout la línea de inicio de stderr cuando el 'tee' quiere: si lo hace
    // después de la línea de fin del programa, esa línea llega detrás del fin (en ResultadoCanalExec.Fin, no en Salida). Es el
    // mismo perfil que la mezcla delante: el error dice que el perfil mezcla los errores con la salida, no que escribe después
    // de la orden. Por un canal exec de lectura y por uno con flujo (el sha256 de una bajada).
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class MarcaErroresTrasElFinTests : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_teetardio_{Guid.NewGuid():N}")).FullName;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MarcaDeErroresDetrasDelFin_DiceQueElPerfilMezclaLosErrores(bool isFlujo)
        {
            // Arrange
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns")
            };
            _ = Directory.CreateDirectory(Path.GetDirectoryName(opciones.PrefijoParciales)!);
            await using GestorSesiones gestor = new(new FabricaTeeTardio(), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);

            // Act: una bajada que falla dentro de esperarSegundos responde con el error.
            string mensaje = isFlujo
                ? (await FluentActions.Awaiting(() => h.BajarArchivoAsync("ana@servidor", "/srv/datos.bin", "datos.bin", esperarSegundos: 10).ComoComando()).Should().ThrowAsync<NativeSshException>()).Which.Message
                : (await FluentActions.Awaiting(() => h.LeerArchivoAsync("ana@servidor", "/etc/hosts")).Should().ThrowAsync<NativeSshException>()).Which.Message;

            // Assert
            _ = mensaje.Should().Contain("mezcla los errores de las órdenes de native_ssh con su salida").And.NotContain("escribe en la salida después de la orden");
        }

        // Cada canal exec: el programa arrancó (las dos marcas de inicio en su sitio), su salida y su línea de fin, y detrás de
        // ella la línea de inicio de stderr que repite el 'tee' tarde.
        private sealed class FabricaTeeTardio : IFabricaConexion
        {
            public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                Task.FromResult<IConexionSsh>(new Conexion());

            private static ResultadoCanalExec Resultado(string comando, ReadOnlyMemory<byte> salida, int bytes, long? bytesFlujo)
            {
                string nonce = ScriptExec.Nonce(comando);
                return new(0, null, salida, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaErrores(nonce) + ConstructorComandoExec.LineaFinErrores(nonce)), false, true)
                {
                    NonceInicio = nonce,
                    Fin = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFin(nonce, 0, bytes) + ConstructorComandoExec.LineaErrores(nonce)),
                    BytesFlujo = bytesFlujo
                };
            }

            private sealed class Conexion : IConexionSsh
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
                    byte[] salida = "contenido\n"u8.ToArray();
                    return Task.FromResult(Resultado(comando, salida, salida.Length, null));
                }

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    alConfirmarseApertura();
                    byte[] bytes = "H sha256sum\nS 3\nW 0000000000000000000000000000000000000000000000000000000000000000\n"u8.ToArray();
                    salida!.Write(bytes);
                    alAvanzar(bytes.Length);
                    return Task.FromResult(Resultado(comando, ReadOnlyMemory<byte>.Empty, bytes.Length, bytes.Length));
                }

                public ICanalSftp AbrirSftp() => throw new NotSupportedException();

                public void Dispose()
                {
                }
            }
        }
    }
}

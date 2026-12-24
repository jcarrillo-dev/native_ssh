using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    // El borrado de las salidas de guardarSalida al cerrar la sesión (BorrarGuardadosAlCerrarAsync) deja de esperar a su canal
    // al vencer su límite (2 s del servidor y 3 s de margen) y la sesión libera la conexión: si ese canal falla después (su
    // apertura seguía en curso), su fallo tiene quien lo observe (TareasAbandonadas). Antes solo se miraba si terminaba bien, y el
    // fallo quedaba como una excepción de tarea sin observar. Con el sshd de la suite y una fábrica que retiene el canal del
    // borrado hasta que la prueba lo suelta y entonces falla; la prueba espera a que se observe, sin esperas fijas (el límite es
    // el de producción).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class LimpiezaAlCerrarAbandonadaTests : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly TaskCompletionSource _soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            _ = _soltar.TrySetResult();
            if (_gestor is not null)
                await _gestor.DisposeAsync();
            _sshd.Dispose();
        }

        [Fact]
        public async Task Disconnect_ElCanalDelBorradoQueSeDejaFallaDespues_SuFalloSeObserva()
        {
            // Arrange
            InvalidOperationException fallo = new("el canal del borrado falló después de dejarlo");
            TaskCompletionSource<string> observado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void AlObservar(string que, Exception ex)
            {
                if (ReferenceEquals(ex, fallo) || (ex is AggregateException agregada && agregada.Flatten().InnerExceptions.Any(i => ReferenceEquals(i, fallo))))
                    _ = observado.TrySetResult(que);
            }

            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(new FabricaBorradoRetenido(_sshd.Sshd.Fabrica(opciones), _soltar.Task, fallo), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            _ = await h.EjecutarAsync(destino, "printf 'guardado\\n'", 30, 30, guardarSalida: true).ComoComando();
            TareasAbandonadas.OnFalloObservadoPruebaEvent += AlObservar;
            try
            {
                ResultadoAccion desconexion = await h.DesconectarAsync(destino);

                // Act
                _ = _soltar.TrySetResult();
                string que = await observado.Task.WaitAsync(TimeSpan.FromSeconds(30));

                // Assert
                _ = desconexion.Mensaje.Should().Contain("guardarSalida", "precondición: el cierre intentó borrar las salidas guardadas");
                _ = que.Should().NotBeNullOrEmpty();
            }
            finally
            {
                TareasAbandonadas.OnFalloObservadoPruebaEvent -= AlObservar;
            }
        }

        // La fábrica de verdad, salvo el canal exec del borrado de las salidas guardadas (su script cuenta '__ns_archivos'): no
        // atiende su token, espera a que la prueba lo suelte y entonces falla.
        private sealed class FabricaBorradoRetenido(IFabricaConexion interna, Task soltar, Exception fallo) : IFabricaConexion
        {
            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new Conexion(await interna.ConectarAsync(destino, cancellationToken).ConfigureAwait(false), soltar, fallo);

            private sealed class Conexion(IConexionSsh interna, Task soltar, Exception fallo) : IConexionSsh
            {
                public bool IsConectada => interna.IsConectada;
                public IPAddress? DireccionRemota => interna.DireccionRemota;
                public bool IsServidorWindows => interna.IsServidorWindows;
                public string? HuellaHost => interna.HuellaHost;
                public string? DescripcionSsh => interna.DescripcionSsh;

                public ICanalShell AbrirShell(bool isSinPerfil) => interna.AbrirShell(isSinPerfil);

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    ScriptExec.Decodificar(comando).Contains("__ns_archivos", StringComparison.Ordinal)
                        ? FallarAlSoltarAsync()
                        : interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

                public ICanalSftp AbrirSftp() => interna.AbrirSftp();

                public void Dispose() => interna.Dispose();

                private async Task<ResultadoCanalExec> FallarAlSoltarAsync()
                {
                    await soltar.ConfigureAwait(false);
                    throw fallo;
                }
            }
        }
    }
}

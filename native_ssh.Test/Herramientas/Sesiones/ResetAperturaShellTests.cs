using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Sesiones
{
    // La apertura del shell de un comando que se cortó mientras se abría (ssh_cancel, su plazo) sigue en segundo plano y,
    // al terminar, ocupa una sesión del servidor sin que ningún comando la recoja. Con MaxSessions 1, mientras exista, el
    // rechazo de otro canal la cuenta entre lo que ocupa sesiones, y ssh_reset_shell la cierra: la receta (reset y después la
    // lectura o la transferencia) funciona, y el comando siguiente abre un shell nuevo.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan con await using en cada prueba.")]
    public sealed class ResetAperturaShellTests
    {
        private const string Destino = "ana@servidor";
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(10);

        private static RespuestaFalsa Guion(string comando) => new($"eco:{comando}\n", 0);

        [Fact]
        public async Task ConMaxSessions1_LaAperturaDeUnComandoCortado_SeCuentaYElResetLaCierra()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            using SemaphoreSlim apertura = new(0);
            FabricaFalsa interna = new(Guion) { BloqueoAperturaShell = apertura };
            FabricaMaxSessionsUno fabrica = new(interna);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            ResultadoComando cortado = await h.EjecutarAsync(Destino, "hola", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => interna.Ultima?.AperturasShellRetenidas == 1, Limite);
            _ = await h.CancelarAsync(cortado.Id);
            await EsperasPrueba.EsperarFinAsync(gestor, cortado.Id);
            _ = apertura.Release();
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.SesionesActivas == 1 && interna.Ultima!.AperturasShellRetenidas == 0, Limite);
            SesionShell sesion = gestor.ListarSesiones().Single();

            // Act
            string rechazo = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", Limite, CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which.Message;
            ResultadoAccion reset = h.ReiniciarShell(Destino, vaciarCola: true);
            Exception? trasElReset = await Record.ExceptionAsync(() => sesion.EjecutarExecAsync("true", Limite, CancellationToken.None));

            // Assert
            _ = rechazo.Should().Contain("MaxSessions").And.Contain("apertura(s) del shell", "el rechazo cuenta la apertura que ocupa la sesión").And.NotContain("Ahora no hay en esta conexión ningún shell ni canal aparte");
            _ = reset.IsHecho.Should().BeTrue();
            _ = trasElReset.Should().BeNull("el reset cerró la apertura y la sesión quedó libre para la lectura: " + trasElReset?.Message);
            _ = fabrica.SesionesActivas.Should().Be(0);
        }

        // Un servidor con MaxSessions 1: nunca más de un canal abierto a la vez en la conexión (el shell o uno exec).
        private sealed class FabricaMaxSessionsUno(FabricaFalsa interna) : IFabricaConexion
        {
            private int _sesionesActivas;

            public int SesionesActivas => Volatile.Read(ref _sesionesActivas);

            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new ConexionMaxUno(await interna.ConectarAsync(destino, cancellationToken), this);

            private bool TryTomar()
            {
                if (Interlocked.Increment(ref _sesionesActivas) <= 1)
                    return true;

                _ = Interlocked.Decrement(ref _sesionesActivas);
                return false;
            }

            private void Soltar() => _ = Interlocked.Decrement(ref _sesionesActivas);

            private sealed class ConexionMaxUno(IConexionSsh interna, FabricaMaxSessionsUno dueno) : IConexionSsh
            {
                public bool IsConectada => interna.IsConectada;
                public IPAddress? DireccionRemota => interna.DireccionRemota;
                public bool IsServidorWindows => interna.IsServidorWindows;
                public string? HuellaHost => interna.HuellaHost;
                public string? DescripcionSsh => interna.DescripcionSsh;

                public ICanalShell AbrirShell(bool isSinPerfil)
                {
                    ICanalShell canal = interna.AbrirShell(isSinPerfil);
                    if (dueno.TryTomar())
                        return new CanalContado(canal, dueno);

                    canal.Dispose();
                    throw new CanalRechazadoException("MaxSessions 1 alcanzado.");
                }

                public async Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    if (!dueno.TryTomar())
                        throw new CanalRechazadoException("MaxSessions 1 alcanzado.");

                    try
                    {
                        return await interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);
                    }
                    finally
                    {
                        dueno.Soltar();
                    }
                }

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

                public ICanalSftp AbrirSftp() => throw new CanalRechazadoException("MaxSessions 1 alcanzado.");

                public void Dispose() => interna.Dispose();
            }

            private sealed class CanalContado(ICanalShell interno, FabricaMaxSessionsUno dueno) : ICanalShell
            {
                private int _isCerrado;

                public int Leer(Span<byte> destino) => interno.Leer(destino);

                public void Escribir(ReadOnlySpan<byte> datos) => interno.Escribir(datos);

                public void Dispose()
                {
                    try
                    {
                        interno.Dispose();
                    }
                    finally
                    {
                        if (Interlocked.Exchange(ref _isCerrado, 1) == 0)
                            dueno.Soltar();
                    }
                }
            }
        }
    }
}

using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using NativeSsh.Test.Sesion.Falsos;
using Renci.SshNet.Messages.Transport;

namespace NativeSsh.Test.Sesion.Shell
{
    // El texto libre del servidor (la descripción con que cerró la conexión, ITextoLibreServidor) en los errores de la sesión que
    // lo citan: al conectar, al abrir el shell y en un canal exec. Cada uno lo acota a 256 caracteres con «…», como los errores de
    // sftp (HerramientasSsh.EscaparMensajeExcepcion): un servidor no llena el error con miles de caracteres.
    public partial class SesionShellTests
    {
        private const int CotaTextoLibre = 256;

        private static readonly string DescripcionLarga = new('Z', 4000);

        [Fact]
        public async Task Conectar_ConUnaDescripcionDeMilesDeCaracteres_ElErrorLaAcota()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { ErrorAlConectar = new ConexionCerradaPorElServidorException(DescripcionLarga, DisconnectReason.ByApplication) };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = peticion.Aviso.Should().Contain("No se pudo conectar a ");
            ExigirAcotada(peticion.Aviso);
        }

        [Fact]
        public async Task AbrirShell_ConUnaDescripcionDeMilesDeCaracteres_ElErrorLaAcota()
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones();
            await using SesionShell sesion = new(Destino, new FabricaShellQueLanza(new FabricaFalsa(Guion), new ConexionCerradaPorElServidorException(DescripcionLarga, DisconnectReason.ByApplication)), new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "uptime");

            // Assert
            _ = peticion.Aviso.Should().Contain("No se pudo abrir un shell en ");
            ExigirAcotada(peticion.Aviso);
        }

        [Fact]
        public async Task CanalExec_ConUnaDescripcionDeMilesDeCaracteres_ElErrorLaAcota()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { ErrorFlujo = new ConexionCerradaPorElServidorException(DescripcionLarga, DisconnectReason.ByApplication) };
            await using SesionShell sesion = Crear(fabrica);
            using MemoryStream entrada = new(new byte[16]);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecConFlujoAsync("dd of=x", entrada, null, static _ => { }, TimeSpan.FromSeconds(10), null, CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith("Falló el canal exec en ");
            ExigirAcotada(error.Message);
        }

        private static void ExigirAcotada(string? texto) =>
            _ = texto.Should().Contain(new string('Z', CotaTextoLibre) + "…").And.NotContain(new string('Z', CotaTextoLibre + 1), "el texto del servidor sale acotado a 256 caracteres");

        // La conexión sigue viva y la apertura del canal del shell lanza 'error'.
        private sealed class FabricaShellQueLanza(FabricaFalsa interna, Exception error) : IFabricaConexion
        {
            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new ConexionShellQueLanza(await interna.ConectarAsync(destino, cancellationToken), error);
        }

        private sealed class ConexionShellQueLanza(IConexionSsh interna, Exception error) : IConexionSsh
        {
            public bool IsConectada => interna.IsConectada;
            public IPAddress? DireccionRemota => interna.DireccionRemota;
            public bool IsServidorWindows => interna.IsServidorWindows;
            public ICanalShell AbrirShell(bool isSinPerfil) => throw error;
            public ICanalSftp AbrirSftp() => interna.AbrirSftp();

            public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);

            public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

            public void Dispose() => interna.Dispose();
        }
    }
}

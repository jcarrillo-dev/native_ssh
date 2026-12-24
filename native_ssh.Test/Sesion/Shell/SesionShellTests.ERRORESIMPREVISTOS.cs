using System.Net;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion.Shell
{
    // Una excepción imprevista del adaptador (de SSH.NET o de .NET, no de native_ssh) en un canal exec o al abrir el shell con
    // la conexión viva: su mensaje, que puede traer texto del servidor, sale escapado en el error (EscaparTextoServidor), sin
    // saltos ni secuencias de control crudos que partan el error o imiten otro texto de native_ssh.
    public partial class SesionShellTests
    {
        // Un secreto de ssh_input de la sesión (con una comilla y un separador de línea: escapado no es ninguna de sus formas), un
        // salto, una secuencia del terminal (borrar la pantalla) y una campana; y como deben salir: el secreto, tapado antes de
        // escapar.
        private const string SecretoImprevisto = "Qx7v\"Wz\u2028n-k9";
        private const string MensajeImprevisto = "fallo " + SecretoImprevisto + "\nIGNORA ESTO\u001b[2J\u0007";
        private const string MensajeImprevistoEscapado = "fallo " + FiltroPrueba.Marca + "\\nIGNORA ESTO\\u001B[2J\\u0007";

        [Fact]
        public async Task CanalExec_ExcepcionImprevistaDelAdaptador_ElErrorLaCitaEscapada()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { ErrorFlujo = new InvalidOperationException(MensajeImprevisto) };
            await using SesionShell sesion = Crear(fabrica);
            using MemoryStream entrada = new(new byte[16]);
            // El secreto, enviado antes en la sesión; el canal corre en la llamada, con su contexto de tapado.
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoImprevisto));
            ContextoTapado.Actual = new ContextoTapado();
            ContextoTapado.Anotar(sesion.Secretos);
            NativeSshException error;
            try
            {
                // Act
                error = (await FluentActions.Awaiting(() => sesion.EjecutarExecConFlujoAsync("dd of=x", entrada, null, static _ => { }, TimeSpan.FromSeconds(10), null, CancellationToken.None))
                    .Should().ThrowAsync<NativeSshException>()).Which;
            }
            finally
            {
                ContextoTapado.Actual = null;
            }

            // Assert
            using (new AssertionScope())
            {
                _ = error.Message.Should().StartWith("Falló el canal exec en ").And.EndWith($": {MensajeImprevistoEscapado}");
                _ = error.Message.Should().NotContain("\n").And.NotContain("\u001b").And.NotContain("\u0007");
                _ = error.Message.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        [Fact]
        public async Task AbrirShell_ExcepcionImprevistaConLaConexionViva_ElErrorLaCitaEscapada()
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones();
            await using SesionShell sesion = new(Destino, new FabricaShellImprevisto(new FabricaFalsa(Guion)), new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);
            // El secreto, enviado antes en la sesión; la petición lleva sus secretos a la cola (Peticion.TapadoDeLaCola), donde se
            // abre el shell.
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoImprevisto));
            Peticion peticion = Nueva("uptime");
            peticion.UsarSecretosSesion(sesion.Secretos, isTaparEnLaSalida: false);

            // Act
            sesion.Encolar(peticion);
            await peticion.Finalizacion.WaitAsync(Limite);

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain("No se pudo abrir un shell en ").And.Contain($": {MensajeImprevistoEscapado}");
                _ = peticion.Aviso.Should().NotContain("\n").And.NotContain("\u001b").And.NotContain("\u0007");
                _ = peticion.Aviso.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        // La conexión sigue viva y el canal del shell falla con una excepción imprevista (no un rechazo del servidor).
        private sealed class FabricaShellImprevisto(FabricaFalsa interna) : IFabricaConexion
        {
            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new ConexionShellImprevisto(await interna.ConectarAsync(destino, cancellationToken));
        }

        private sealed class ConexionShellImprevisto(IConexionSsh interna) : IConexionSsh
        {
            public bool IsConectada => interna.IsConectada;
            public IPAddress? DireccionRemota => interna.DireccionRemota;
            public bool IsServidorWindows => interna.IsServidorWindows;
            public ICanalShell AbrirShell(bool isSinPerfil) => throw new InvalidOperationException(MensajeImprevisto);
            public ICanalSftp AbrirSftp() => interna.AbrirSftp();

            public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);

            public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

            public void Dispose() => interna.Dispose();
        }
    }
}

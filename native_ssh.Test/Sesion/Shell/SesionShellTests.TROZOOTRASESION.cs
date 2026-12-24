using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    // Los cortes del texto del servidor que pueden dejar al final el principio de un secreto (el stderr de un canal exec cortado,
    // lo último que escribió el perfil de un canal sin programa, lo último que escribió el login) lo quitan también si el
    // secreto es de otra sesión abierta: el log tapa con los secretos de todas ellas, y un trozo no casa con ninguno. Antes se
    // medía solo con los de la sesión que recibió el texto, y el principio del de otra salía en el error y en el log. Lo que
    // se ve: el texto acaba antes de ese trozo.
    public partial class SesionShellTests
    {
        private const string SecretoDeOtraSesion = "OtraSesion_Kq7Wz3Pm9Rt";
        private const string PrincipioDeOtraSesion = "OtraSesion_K";

        [Fact]
        public async Task CanalExecSinPrograma_StderrQueAcabaEnElPrincipioDeUnSecretoDeOtraSesion_NoLoCitaNiQuedaEnElLog()
        {
            // Arrange: el perfil escribe en stderr el principio del secreto de otra sesión abierta y sale antes de la orden.
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(SecretoDeOtraSesion));
            FabricaFalsa fabrica = new(c => c.EndsWith("\nleer", StringComparison.Ordinal) ? new(string.Empty, 1, BytesErrores: Encoding.UTF8.GetBytes("perfil " + PrincipioDeOtraSesion), IsSinPrograma: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);
            try
            {
                // Act
                NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("leer", TimeSpan.FromSeconds(10), CancellationToken.None))
                    .Should().ThrowAsync<NativeSshException>()).Which;

                // Assert
                using AssertionScope condiciones = new();
                _ = error.Message.Should().Contain("lo último que escribió en stderr: «perfil»").And.NotContain("OtraSes");
                _ = EnElLog(error.ToString()).Should().NotContain("OtraSes");
            }
            finally
            {
                otra.Liberar();
            }
        }

        [Fact]
        public async Task LoginQueSeCierra_TrasElPrincipioDeUnSecretoDeOtraSesion_NoLoCitaNiQuedaEnElLog()
        {
            // Arrange: el login escribe el principio del secreto de otra sesión abierta y se cierra.
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(SecretoDeOtraSesion));
            FabricaFalsa fabrica = new(Guion) { TextoLogin = "perfil " + PrincipioDeOtraSesion, IsSaleAlAbrir = true };
            await using SesionShell sesion = Crear(fabrica);
            try
            {
                // Act
                Peticion peticion = await EjecutarAsync(sesion, "hola");

                // Assert
                using AssertionScope condiciones = new();
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain("se cerró durante la inicialización").And.NotContain("OtraSes");
                _ = EnElLog(peticion.Aviso!).Should().NotContain("OtraSes");
            }
            finally
            {
                otra.Liberar();
            }
        }

        [Fact]
        public void ErroresDeUnCanalCortado_QueAcabanEnElPrincipioDeUnSecretoDeOtraSesion_NoLoCitanNiQuedaEnElLog()
        {
            // Arrange: el stderr de un canal al que pudo faltarle el final acaba en el principio del secreto de otra sesión abierta.
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(SecretoDeOtraSesion));
            ResultadoCanalExec resultado = new(1, null, ReadOnlyMemory<byte>.Empty, Encoding.UTF8.GetBytes("error: " + PrincipioDeOtraSesion), false) { IsErroresIncompletos = true };
            try
            {
                // Act
                string citado = HerramientasSsh.DepurarErrores(resultado, new SecretosSesion()).Citado;

                // Assert
                using AssertionScope condiciones = new();
                _ = citado.Should().StartWith("error:").And.NotContain("OtraSes");
                _ = EnElLog(citado).Should().NotContain("OtraSes");
            }
            finally
            {
                otra.Liberar();
            }
        }

        // Lo que deja en el log una línea con 'texto', por el proveedor que la tapa con los secretos de las sesiones abiertas.
        private static string EnElLog(string texto)
        {
            using LoggerPrueba registro = new();
            using ProveedorLogsTapado proveedor = new(new ProveedorDe(registro));
            proveedor.CreateLogger("NativeSsh.Sesion").Log(LogLevel.Error, new EventId(1), texto, null, static (linea, _) => linea);
            return registro.Entradas.Single().Mensaje;
        }

        private sealed class ProveedorDe(ILogger logger) : ILoggerProvider
        {
            public ILogger CreateLogger(string categoryName) => logger;

            public void Dispose()
            {
            }
        }
    }
}

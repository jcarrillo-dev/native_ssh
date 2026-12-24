using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Contenedor;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Matriz
{
    // sudo=true de verdad, sin credenciales en caché: la escritura espera la contraseña, que llega por ssh_input (con y sin
    // secreto=true, como la mandaría el modelo) cuando sudo la pide. Los datos ya están leídos antes de que exista sudo:
    // ningún dato se toma por un intento de contraseña (con 300 KiB, el lector de antes sí: «3 incorrect password attempts»),
    // una contraseña errónea deja pedir otra, y ssh_cancel con sudo esperando no escribe nada y deja el shell vivo. El efecto
    // se mide como root dentro del contenedor (Debian 13, con use_pty de serie).
    [SupportedOSPlatform("linux")]
    public sealed class EntornoSudoContrasena : IDisposable
    {
        public ContenedorImagenMatriz Servidor { get; } = new("debian", "SUDO");

        public void Dispose() => Servidor.Dispose();
    }

    [Trait("Categoria", "MatrizEfecto")]
    [Trait("Categoria", "Contenedor")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class SudoContrasenaTests(EntornoSudoContrasena entorno, ITestOutputHelper salida) : IClassFixture<EntornoSudoContrasena>
    {
        private ContenedorImagenMatriz Servidor => entorno.Servidor;

        private static string Texto(Peticion peticion)
        {
            byte[] bytes = new byte[(int)Math.Min(Math.Max(peticion.Salida.Longitud, 0), 1024 * 1024)];
            return Encoding.UTF8.GetString(bytes, 0, peticion.Salida.Leer(0, bytes).Copiados);
        }

        // La petición interna de la escritura cuando sudo ya pidió la contraseña 'veces' veces.
        private static async Task<Peticion> EsperarPeticionAsync(GestorSesiones gestor, int veces)
        {
            Peticion? encontrada = null;
            await EsperasPrueba.EsperarHastaAsync(() =>
            {
                encontrada = gestor.ListarPeticiones().FirstOrDefault(p => p.IsHerramienta && !p.IsFinalizada && CuentaPeticiones(Texto(p)) >= veces);
                return encontrada is not null;
            }, TimeSpan.FromSeconds(40));
            return encontrada!;
        }

        private static int CuentaPeticiones(string texto) => (texto.Length - texto.Replace("password for", string.Empty, StringComparison.Ordinal).Length) / "password for".Length;

        [TheoryContenedor]
        [InlineData(true, 1024, false)]
        [InlineData(false, 1024, false)]
        [InlineData(true, 300 * 1024, false)]
        [InlineData(false, 300 * 1024, false)]
        [InlineData(true, 1024, true)]
        public async Task EscrituraConSudo_LaContrasenaPorSshInput_EscribeLoPedido(bool isSecreto, int tamano, bool isErroneaPrimero)
        {
            // Arrange
            await using GestorSesiones gestor = Servidor.Gestor();
            HerramientasSsh h = Servidor.Herramientas(gestor, TimeSpan.FromSeconds(60));
            string destino = Servidor.Destino;
            string ruta = $"/root/ns_sudo_{Guid.NewGuid():N}.env";
            string secreto = $"SECRETO_{Guid.NewGuid():N}";
            string contenido = secreto + "=" + new string('v', tamano) + "\n";
            ResultadoComando sinCache = await h.EjecutarAsync(destino, "sudo -K; echo PID=$$", 20, 20).ComoComando();
            string pid = sinCache.Salida.Trim();

            // Act
            Task<ResultadoEscritura> escritura = h.EscribirArchivoAsync(destino, ruta, contenido, sudo: true);
            Peticion peticion = await EsperarPeticionAsync(gestor, 1);
            if (isErroneaPrimero)
            {
                _ = await h.EnviarEntradaAsync(peticion.IdTexto, "contrasena-mala", esperarSegundos: 0, secreto: isSecreto);
                peticion = await EsperarPeticionAsync(gestor, 2);
            }

            _ = await h.EnviarEntradaAsync(peticion.IdTexto, Servidor.Contrasena, esperarSegundos: 0, secreto: isSecreto);
            ResultadoEscritura r = await escritura;

            // Assert
            salida.WriteLine(r.Mensaje);
            string efecto = Servidor.Root("stat -c '%U %a' \"$1\"; sha256sum < \"$1\" | cut -c1-64; rm -f \"$1\"", ruta);
            _ = efecto.Should().Contain("root").And.Contain(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(contenido))));
            _ = r.Mensaje.Should().NotContain(secreto);
            _ = (await h.EjecutarAsync(destino, "echo PID=$$", 20, 20).ComoComando()).Salida.Trim().Should().Be(pid, "el shell sigue siendo el mismo");
        }

        // ssh_cancel con sudo esperando la contraseña: no se escribe nada, la respuesta lo dice y el shell sigue.
        [FactContenedor]
        public async Task EscrituraConSudo_CanceladaEsperandoLaContrasena_NoEscribe()
        {
            // Arrange
            await using GestorSesiones gestor = Servidor.Gestor();
            HerramientasSsh h = Servidor.Herramientas(gestor, TimeSpan.FromSeconds(60));
            string destino = Servidor.Destino;
            string ruta = $"/root/ns_sudo_{Guid.NewGuid():N}.env";
            string pid = (await h.EjecutarAsync(destino, "sudo -K; echo PID=$$", 20, 20).ComoComando()).Salida.Trim();

            // Act
            Task<ResultadoEscritura> escritura = h.EscribirArchivoAsync(destino, ruta, "X=1\n", sudo: true);
            Peticion peticion = await EsperarPeticionAsync(gestor, 1);
            _ = await h.CancelarAsync(peticion.IdTexto);
            Func<Task> esperar = () => escritura;

            // Assert
            NativeSshException ex = (await esperar.Should().ThrowAsync<NativeSshException>()).Which;
            _ = ex.Message.Should().Contain("No consta ninguna modificación de");
            _ = Servidor.Root("[ -e \"$1\" ] && echo existe || echo no_existe", ruta).Trim().Should().Be("no_existe");
            _ = (await h.EjecutarAsync(destino, "echo PID=$$", 20, 20).ComoComando()).Salida.Trim().Should().Be(pid, "el shell sigue siendo el mismo");
        }
    }
}

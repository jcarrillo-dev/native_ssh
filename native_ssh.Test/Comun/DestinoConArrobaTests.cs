using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Comun
{
    // Un usuario con '@' (una cuenta de dominio, 'ana@corp.example'): ssh parte el destino en la ÚLTIMA '@' (medido con
    // 'ssh -G -F /dev/null ana@corp.example@servidor': user ana@corp.example, hostname servidor). native_ssh lo lee igual en
    // el texto de un destino (también el usuario@servidor:puerto de una sesión, con que las pistas la vuelven a buscar) y en
    // una entrada de solo lectura. Antes partía en la primera: otro usuario y un servidor que no existe.
    public class DestinoConArrobaTests
    {
        [Theory]
        [InlineData("ana@corp.example@servidor", "ana@corp.example", "servidor", 22)]
        [InlineData("ana@corp.example@servidor:2222", "ana@corp.example", "servidor", 2222)]
        [InlineData("a@b@c@[::1]:2222", "a@b@c", "::1", 2222)]
        public void TryParse_UsuarioConArroba_ParteEnLaUltima(string entrada, string usuario, string servidor, int puerto)
        {
            // Act
            bool isLeido = DestinoSsh.TryParse(entrada, "local", out DestinoSsh destino);

            // Assert
            _ = isLeido.Should().BeTrue();
            _ = destino.Usuario.Should().Be(usuario);
            _ = destino.Servidor.Should().Be(servidor);
            _ = destino.Puerto.Should().Be(puerto);
        }

        [Fact]
        public void EntradaDeSoloLecturaConUsuarioConArroba_ProtegeEseUsuarioYNoOtro()
        {
            // Act
            bool isLeida = DestinosSoloLectura.TryParsear("ana@corp.example@127.0.0.1", out DestinosSoloLectura destinos, out string? error);

            // Assert
            _ = isLeida.Should().BeTrue(error);
            _ = destinos.IsSoloLecturaSinRed(DestinoSsh.Resuelto("ana@corp.example", "127.0.0.1", 22, [], null)).Should().BeTrue();
            _ = destinos.IsSoloLecturaSinRed(DestinoSsh.Resuelto("ana", "127.0.0.1", 22, [], null)).Should().BeFalse();
        }

        // Un usuario con un trozo vacío entre '@' (empieza o acaba por '@', o lleva '@@') no es ninguno que pueda existir: ni una
        // cuenta de dominio ('ana@corp.example') ni ningún usuario de Linux es así. No es un destino (se rechaza antes de
        // conectar) ni una entrada de solo lectura (que no se entiende: native_ssh no arranca). Es la misma regla en los dos.
        // Antes de partir en la última '@', 'usuario@@servidor' daba el servidor '@servidor' y '@root@servidor' un usuario
        // vacío, y los dos se rechazaban; partiendo en la última se aceptaban, y una entrada así protegía a un usuario que no
        // existe y dejaba escribible el servidor. 'usuario@' (la '@' al final del texto, sin servidor) ya se rechazaba.
        [Theory]
        [InlineData("usuario@@servidor")]
        [InlineData("usuario@@servidor:2222")]
        [InlineData("@root@servidor")]
        [InlineData("ana@@corp.example@servidor")]
        [InlineData("@@servidor")]
        [InlineData("usuario@")]
        public void UsuarioConUnTrozoVacioEntreArrobas_NiDestinoNiEntradaDeSoloLectura(string texto)
        {
            // Act
            bool isDestino = DestinoSsh.TryParse(texto, "local", out _);
            bool isEntrada = DestinosSoloLectura.TryParsear(texto, out _, out string? error);

            // Assert
            _ = isDestino.Should().BeFalse();
            _ = isEntrada.Should().BeFalse();
            _ = error.Should().Contain($"la entrada '{texto}' no es válida");
        }

        // La frase de la regla de la '@' va en el error de un destino que no se entiende solo si esa regla es la causa (también
        // cuando hay otra además): con un puerto que no vale, un espacio, sin servidor, el corchete sin cerrar o el usuario vacío
        // no la lleva, y con un usuario con '@' válido ('ana@corp.example') y otra cosa mal, tampoco.
        [Theory]
        [InlineData("usuario@127.0.0.1:99999", false)]
        [InlineData("usuario@127.0.0.1:0", false)]
        [InlineData("usuario x@127.0.0.1", false)]
        [InlineData("usuario@", false)]
        [InlineData("usuario@[::1", false)]
        [InlineData("ana@corp.example@127.0.0.1:0", false)]
        [InlineData("@servidor", false)]
        [InlineData("usuario@@servidor", true)]
        [InlineData("@root@servidor", true)]
        [InlineData("ana@@corp.example@servidor", true)]
        [InlineData("@@servidor", true)]
        [InlineData("usuario@@127.0.0.1:0", true)]
        [InlineData("@root x@127.0.0.1", true)]
        [InlineData("usuario@@", true)]
        public async Task DestinoNoValido_LaFraseDeLaArroba_SoloSiEsLaCausa(string destino, bool isConFrase)
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(_ => new("ok\n"));
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);

            // Act
            Func<Task> ejecutar = () => h.EjecutarAsync(destino, "uptime").ComoComando();

            // Assert
            string mensaje = (await ejecutar.Should().ThrowAsync<NativeSshException>()).Which.Message;
            _ = mensaje.Should().StartWith($"Destino '{destino}' no válido. Formato: usuario@servidor[:puerto], o [ipv6]:puerto.");
            _ = mensaje.Contains(FraseArroba, StringComparison.OrdinalIgnoreCase).Should().Be(isConFrase, mensaje);
            _ = fabrica.Conexiones.Should().Be(0);
        }

        // Lo mismo en una entrada de NATIVE_SSH_SOLO_LECTURA que no se entiende.
        [Theory]
        [InlineData("usuario@127.0.0.1:99999", false)]
        [InlineData("usuario@127.0.0.1:0", false)]
        [InlineData("usuario x@127.0.0.1", false)]
        [InlineData("usuario@", false)]
        [InlineData("usuario@[::1", false)]
        [InlineData("ana@corp.example@127.0.0.1:0", false)]
        [InlineData("@servidor", false)]
        [InlineData("usuario@@127.0.0.1", true)]
        [InlineData("@root@127.0.0.1", true)]
        [InlineData("ana@@corp.example@127.0.0.1", true)]
        [InlineData("@@127.0.0.1", true)]
        [InlineData("usuario@@127.0.0.1:0", true)]
        [InlineData("@root x@127.0.0.1", true)]
        public void EntradaNoValida_LaFraseDeLaArroba_SoloSiEsLaCausa(string entrada, bool isConFrase)
        {
            // Act
            bool isValida = DestinosSoloLectura.TryParsear(entrada, out _, out string? error);

            // Assert
            _ = isValida.Should().BeFalse();
            _ = error.Should().StartWith($"NATIVE_SSH_SOLO_LECTURA: la entrada '{entrada}' no es válida.");
            _ = error!.Contains(FraseArroba, StringComparison.OrdinalIgnoreCase).Should().Be(isConFrase, error);
        }

        // La regla, como la dicen los errores (sin distinguir la mayúscula del principio).
        private const string FraseArroba = "un usuario con '@' (una cuenta de dominio) no empieza ni acaba por '@' ni lleva '@@'";

        // Sin la configuración de ssh: un destino escrito así se rechaza antes de conectar (la fábrica no ve ninguna conexión).
        [Theory]
        [InlineData("usuario@@servidor")]
        [InlineData("@root@servidor")]
        [InlineData("ana@@corp.example@servidor")]
        public async Task DestinoEscritoConUnTrozoVacioEntreArrobas_SinConfiguracion_SeRechazaSinConectar(string destino)
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(_ => new("ok\n"));
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);

            // Act
            Func<Task> ejecutar = () => h.EjecutarAsync(destino, "uptime").ComoComando();

            // Assert
            _ = (await ejecutar.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().StartWith($"Destino '{destino}' no válido.");
            _ = fabrica.Conexiones.Should().Be(0, "se rechaza antes de conectar");
        }
    }
}

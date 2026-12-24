using System.Net;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Seguridad;

namespace NativeSsh.Test.Seguridad
{
    public sealed partial class DestinosSoloLecturaTests
    {
        [Theory]
        [InlineData("prod.ejemplo", "root@prod.ejemplo", true)]
        [InlineData("prod.ejemplo", "deploy@PROD.Ejemplo:2222", true)]
        [InlineData("prod.ejemplo.", "root@prod.ejemplo", true)]
        [InlineData("prod.ejemplo", "root@prod.ejemplo.", true)]
        [InlineData("prod.ejemplo", "root@otro.ejemplo", false)]
        [InlineData("deploy@prod.ejemplo", "deploy@prod.ejemplo", true)]
        [InlineData("deploy@prod.ejemplo", "root@prod.ejemplo", false)]
        [InlineData("prod.ejemplo:2222", "root@prod.ejemplo:2222", true)]
        [InlineData("prod.ejemplo:2222", "root@prod.ejemplo", false)]
        [InlineData("otro, root@prod.ejemplo:22", "root@prod.ejemplo", true)]
        [InlineData("*", "cualquiera@servidor:2200", true)]
        [InlineData("[::1]:22", "ana@[0:0:0:0:0:0:0:1]", true)]
        [InlineData("::1", "ana@[::1]:2200", true)]
        [InlineData("10.0.0.5", "ana@::ffff:10.0.0.5", true)]
        // Por dirección: el nombre cubre su IP y la IP cubre el nombre.
        [InlineData("prod.ejemplo", "root@10.0.0.5", true)]
        [InlineData("10.0.0.5", "root@prod.ejemplo", true)]
        [InlineData("deploy@prod.ejemplo", "root@10.0.0.5", false)]
        [InlineData("prod.ejemplo", "root@10.0.0.6", false)]
        // Loopback: localhost, 127.0.0.0/8, ::1 y 0.0.0.0 (y ::) son la misma máquina, sin preguntar al DNS.
        [InlineData("localhost", "ana@127.0.0.2", true)]
        [InlineData("localhost", "ana@0.0.0.0", true)]
        [InlineData("localhost", "ana@[::]", true)]
        [InlineData("localhost", "ana@::ffff:127.0.0.1", true)]
        [InlineData("127.0.0.1", "ana@localhost", true)]
        [InlineData("127.0.0.1", "ana@LOCALHOST.", true)]
        [InlineData("::1", "ana@127.0.0.1", true)]
        [InlineData("0.0.0.0", "ana@[::1]:22", true)]
        [InlineData("localhost", "ana@mi-portatil", true)]
        [InlineData("localhost:2222", "ana@127.0.0.1", false)]
        [InlineData("localhost", "ana@10.0.0.5", false)]
        public async Task Comparacion_PorUsuarioPuertoYServidor(string configuracion, string destino, bool isSoloLectura) =>
            _ = (await IsSoloLecturaAsync(configuracion, destino)).Should().Be(isSoloLectura);

        // Un literal IPv6 con zona ('%1', '%lo') es la misma dirección para conectar: la zona no cuenta al comparar (ni para
        // el loopback), tampoco en ssh_status. Antes IPAddress.Equals/IsLoopback comparaban también el ScopeId y el destino
        // con zona se tomaba por otro distinto, escribible.
        [Theory]
        [InlineData("localhost", "root@[::1%1]:22")]
        [InlineData("::1", "root@[::1%1]:22")]
        [InlineData("[::1]:22", "root@[::1%1]:22")]
        [InlineData("2001:db8::5", "root@[2001:db8::5%1]:22")]
        [InlineData("2001:db8::5", "root@2001:db8::5%1")]
        [InlineData("localhost", "root@[::1%lo]:22")]
        [InlineData("::1", "root@::1%lo")]
        [InlineData("fe80::1%2", "root@[fe80::1]:22")]
        [InlineData("fe80::1", "root@[fe80::1%eth0]:22")]
        // Por dirección: un nombre que resuelve a loopback (mi-portatil → 127.0.1.1) y el destino ::1 con zona.
        [InlineData("mi-portatil", "root@[::1%1]:22")]
        public async Task Ipv6ConZona_SigueSiendoSoloLectura(string configuracion, string destino)
        {
            // Arrange
            _ = DestinosSoloLectura.TryParsear(configuracion, out DestinosSoloLectura destinos, out string? error, ResolverFalso).Should().BeTrue(error);

            // Act
            ComprobacionSoloLectura comprobacion = await destinos.ComprobarAsync(Destino(destino), CancellationToken.None);
            bool? isSinRed = destinos.IsSoloLecturaSinRed(Destino(destino));

            // Assert
            _ = comprobacion.Should().Be(new ComprobacionSoloLectura(true, null), $"{destino} es la misma dirección que '{configuracion}'");
            _ = isSinRed.Should().BeTrue("ssh_status no debe decir que es escribible ni que no se sabe");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        [InlineData(" , ,")]
        public void SinConfiguracion_NingunDestino(string? configuracion)
        {
            // Act
            bool isValida = DestinosSoloLectura.TryParsear(configuracion, out DestinosSoloLectura destinos, out string? error);

            // Assert
            _ = isValida.Should().BeTrue();
            _ = error.Should().BeNull();
            _ = destinos.IsVacio.Should().BeTrue();
        }

        [Theory]
        [InlineData("@prod")]
        [InlineData("prod:0")]
        [InlineData("prod:70000")]
        [InlineData("prod:abc")]
        [InlineData("[::1")]
        [InlineData("[::1]x")]
        [InlineData("root@")]
        [InlineData("prod, mal entrada")]
        // Entradas que nunca podrían coincidir con un destino al que se conecte: también impiden arrancar.
        [InlineData("root@prod@")]
        // Un usuario con un trozo vacío entre '@' (empieza o acaba por '@', o lleva '@@'): no existe ninguno así.
        [InlineData("root@@prod")]
        [InlineData("@root@prod")]
        [InlineData("ana@@corp.example@prod")]
        [InlineData("prod, root@@prod")]
        [InlineData("prod.ejemplo:22:2222")]
        [InlineData("prod/ejemplo")]
        [InlineData("/")]
        [InlineData("ssh://prod.ejemplo")]
        [InlineData("*.prod.ejemplo")]
        [InlineData("[prod.ejemplo:22]")]
        // Sin letras ni dígitos: no son el nombre de ninguna máquina ('.' y '..' se quedan en nada sin el punto final).
        [InlineData(".")]
        [InlineData("..")]
        [InlineData("-")]
        [InlineData("_")]
        [InlineData("root@.")]
        [InlineData("root@-:22")]
        [InlineData("prod, _")]
        public void EntradaNoValida_ErrorQueLaNombra(string configuracion)
        {
            // Act
            bool isValida = DestinosSoloLectura.TryParsear(configuracion, out _, out string? error);

            // Assert
            _ = isValida.Should().BeFalse();
            _ = error.Should().StartWith("NATIVE_SSH_SOLO_LECTURA: la entrada '").And.Contain("no es válida. Usa '[usuario@]servidor[:puerto]'");
        }

        // ssh_status marca las sesiones sin esperar al DNS: true o false si ya se sabe (texto, IP, loopback o lo ya resuelto de
        // las entradas), null si depende de un nombre de entrada aún no resuelto o del nombre del destino (no se recuerda).
        [Fact]
        public async Task SinRed_SoloLoQueYaSeSabe()
        {
            // Arrange
            _ = DestinosSoloLectura.TryParsear("prod.ejemplo, deploy@10.0.0.7:2222, localhost", out DestinosSoloLectura destinos, out _, ResolverFalso).Should().BeTrue();

            // Act
            bool? isPorTexto = destinos.IsSoloLecturaSinRed(Destino("root@PROD.ejemplo"));
            bool? isOtroUsuario = destinos.IsSoloLecturaSinRed(Destino("root@10.0.0.7:2222"));
            bool? isLoopback = destinos.IsSoloLecturaSinRed(Destino("root@127.0.0.1"));
            bool? isSinResolver = destinos.IsSoloLecturaSinRed(Destino("root@10.0.0.5"));
            _ = await destinos.ComprobarAsync(Destino("root@10.0.0.5"), CancellationToken.None);
            bool? isYaResuelto = destinos.IsSoloLecturaSinRed(Destino("root@10.0.0.5"));
            _ = await destinos.ComprobarAsync(Destino("root@otro.ejemplo"), CancellationToken.None);
            bool? isResueltoDistinto = destinos.IsSoloLecturaSinRed(Destino("root@otro.ejemplo"));

            // Assert
            _ = isPorTexto.Should().BeTrue();
            _ = isLoopback.Should().BeTrue();
            _ = isSinResolver.Should().BeNull();
            _ = isOtroUsuario.Should().BeNull("prod.ejemplo aún no se ha resuelto");
            _ = isYaResuelto.Should().BeTrue();
            _ = isResueltoDistinto.Should().BeNull("el destino se resuelve en cada llamada: no se recuerda");
            _ = destinos.Entradas.ToArray().Should().Equal("prod.ejemplo", "deploy@10.0.0.7:2222", "localhost");
        }

        // Una entrada que es un alias de la configuración de ssh se compara por el HostName al que lleva (por texto y, si es un
        // nombre, por sus direcciones), conservando el usuario y el puerto de la entrada (sin ellos, cualquiera); el alias
        // como texto pedido sigue contando. El nombre del alias no se busca en el DNS: no es adonde conecta ssh.
        [Theory]
        [InlineData("prod", "root@10.0.0.5", true)]
        [InlineData("prod", "deploy@10.0.0.5:2222", true)]
        [InlineData("prod", "root@[::ffff:10.0.0.5]", true)]
        [InlineData("prod", "root@10.0.0.9", false)]
        // Un destino que se llama como la entrada y que la configuración no cambia (p. ej. un Match user): por su texto.
        [InlineData("prod", "root@prod", true)]
        [InlineData("prod", "root@otro.ejemplo", false)]
        [InlineData("deploy@prod", "deploy@10.0.0.5", true)]
        [InlineData("deploy@prod", "root@10.0.0.5", false)]
        [InlineData("prod:2222", "root@10.0.0.5:2222", true)]
        [InlineData("prod:2222", "root@10.0.0.5", false)]
        [InlineData("interno", "root@prod.ejemplo", true)]
        [InlineData("interno", "root@10.0.0.5", true)]
        [InlineData("interno", "root@otro.ejemplo", false)]
        [InlineData("fantasma", "root@noexiste.ejemplo", true)]
        [InlineData("*", "root@otro.ejemplo", true)]
        public async Task EntradaQueEsAlias_SeComparaPorSuHostName(string configuracion, string destino, bool isSoloLectura)
        {
            // Arrange
            DestinosSoloLectura destinos = ConConfiguracion(configuracion);

            // Act
            ComprobacionSoloLectura comprobacion = await destinos.ComprobarAsync(Destino(destino), CancellationToken.None);

            // Assert
            _ = comprobacion.Should().Be(new ComprobacionSoloLectura(isSoloLectura, null));
        }

        // El alias como texto pedido cuenta aunque ahora resuelva a otra máquina; uno que no está en la lista, no.
        [Theory]
        [InlineData("prod", "prod", true)]
        [InlineData("fantasma", "fantasma", true)]
        [InlineData("prod", "web", false)]
        public async Task EntradaQueEsAlias_ElTextoPedidoCuenta(string configuracion, string alias, bool isSoloLectura)
        {
            // Arrange
            DestinosSoloLectura destinos = ConConfiguracion(configuracion);

            // Act
            ComprobacionSoloLectura comprobacion = await destinos.ComprobarAsync(DestinoSsh.Resuelto("ana", "10.0.0.7", 22, null, alias), CancellationToken.None);

            // Assert
            _ = comprobacion.Should().Be(new ComprobacionSoloLectura(isSoloLectura, null));
        }

        // A ssh -G le llega la entrada como se escribió, con su usuario y su puerto si los lleva (como -l y -p); '*' no se
        // resuelve.
        [Fact]
        public async Task EntradaQueEsAlias_SeResuelveConSuUsuarioYPuerto()
        {
            // Arrange
            List<string> llamadas = [];
            string? Registrar(string? usuario, string servidor, int? puerto)
            {
                lock (llamadas)
                    llamadas.Add($"{usuario}|{servidor}|{puerto}");
                return null;
            }

            DestinosSoloLectura destinos = ConConfiguracion("deploy@Prod:2222, web, *", Registrar);

            // Act
            _ = await destinos.ComprobarAsync(Destino("root@10.0.0.9"), CancellationToken.None);

            // Assert
            _ = llamadas.Should().BeEquivalentTo("deploy|Prod|2222", "|web|");
        }

        // La comprobación de la sesión justo antes de enviar (la dirección conectada) y ssh_status usan el mismo HostName.
        [Fact]
        public async Task EntradaQueEsAlias_ConexionYSinRed()
        {
            // Arrange
            DestinosSoloLectura destinos = ConConfiguracion("prod");

            // Act
            ComprobacionSoloLectura conexion = await destinos.ComprobarConexionAsync(Destino("root@ventana.ejemplo"), new ExtremoConectado(IPAddress.Parse("10.0.0.5")), CancellationToken.None);
            ComprobacionSoloLectura otraConexion = await destinos.ComprobarConexionAsync(Destino("root@ventana.ejemplo"), new ExtremoConectado(IPAddress.Parse("10.0.0.9")), CancellationToken.None);
            bool? isSinRed = destinos.IsSoloLecturaSinRed(Destino("root@10.0.0.5"));
            bool? isSinRedOtro = destinos.IsSoloLecturaSinRed(Destino("root@10.0.0.9"));

            // Assert
            _ = conexion.Should().Be(new ComprobacionSoloLectura(true, null, DireccionConectada: IPAddress.Parse("10.0.0.5")));
            _ = otraConexion.Should().Be(new ComprobacionSoloLectura(false, null));
            _ = isSinRed.Should().BeTrue();
            _ = isSinRedOtro.Should().BeFalse();
        }

        // Con DNS real (/etc/hosts): localhost cubre 127.0.0.1.
        [Fact]
        public async Task Localhost_CubreSuDireccion()
        {
            // Arrange
            _ = DestinosSoloLectura.TryParsear("localhost", out DestinosSoloLectura destinos, out _).Should().BeTrue();

            // Act & Assert
            _ = (await destinos.IsSoloLecturaAsync(Destino("ana@127.0.0.1:22042"), CancellationToken.None)).Should().BeTrue();
        }
    }
}

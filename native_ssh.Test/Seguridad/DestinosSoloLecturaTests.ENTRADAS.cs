using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using NativeSsh.Seguridad;

namespace NativeSsh.Test.Seguridad
{
    public sealed partial class DestinosSoloLecturaTests
    {
        // Que el DNS diga que el nombre de una entrada no existe (HostNotFound) no la deja solo como texto: falla cerrado como
        // cualquier otro fallo. Con el nsswitch de systemd (resolve [!UNAVAIL=return]), un SERVFAIL o un REFUSED llegan también
        // como HostNotFound (medido), así que «no existe» no se distingue de «el DNS falla», y quien hace fallar el DNS no debe
        // poder escribir en la dirección protegida. El rechazo nombra la entrada.
        [Theory]
        [InlineData("noexiste.ejemplo", "root@otro.ejemplo", true, "noexiste.ejemplo")]
        [InlineData("noexiste.ejemplo", "root@10.0.0.5", true, "noexiste.ejemplo")]
        [InlineData("noexiste.ejemplo", "root@NOEXISTE.ejemplo.", true, null)]
        [InlineData("noexiste.ejemplo, prod.ejemplo", "root@10.0.0.5", true, null)]
        [InlineData("noexiste.ejemplo, nadie.ejemplo", "root@10.0.0.5", true, "noexiste.ejemplo")]
        [InlineData("deploy@noexiste.ejemplo", "root@10.0.0.5", false, null)]
        public async Task EntradaQueNoExiste_FallaCerrado(string configuracion, string destino, bool isSoloLectura, string? noResuelto)
        {
            // Arrange
            _ = DestinosSoloLectura.TryParsear(configuracion, out DestinosSoloLectura destinos, out string? error, ResolverFalso).Should().BeTrue(error);

            // Act
            ComprobacionSoloLectura comprobacion = await destinos.ComprobarAsync(Destino(destino), CancellationToken.None);

            // Assert
            _ = comprobacion.IsSoloLectura.Should().Be(isSoloLectura);
            _ = comprobacion.NoResuelto.Should().Be(noResuelto);
            _ = comprobacion.Entrada.Should().Be(noResuelto);
        }

        // Cualquier fallo al resolver una entrada falla cerrado: HostNotFound (NXDOMAIN o un nombre sin direcciones; con
        // nss-resolve, también SERVFAIL y REFUSED), TryAgain (SERVFAIL, REFUSED, sin respuesta o sin servidor con el módulo dns
        // de glibc), NoData, NoRecovery o un error genérico. No se sabe adónde apunta el nombre.
        [Theory]
        [InlineData(SocketError.HostNotFound)]
        [InlineData(SocketError.TryAgain)]
        [InlineData(SocketError.NoData)]
        [InlineData(SocketError.NoRecovery)]
        [InlineData(SocketError.SocketError)]
        public async Task EntradaQueNoSeResuelve_FallaCerradoSeaCualSeaElFallo(SocketError codigo)
        {
            // Arrange
            Task<IPAddress[]> Fallo(string nombre, CancellationToken _) => Task.FromException<IPAddress[]>(new SocketException((int)codigo));
            _ = DestinosSoloLectura.TryParsear("prod.ejemplo", out DestinosSoloLectura destinos, out _, Fallo).Should().BeTrue();

            // Act
            ComprobacionSoloLectura comprobacion = await destinos.ComprobarAsync(Destino("root@10.0.0.9"), CancellationToken.None);

            // Assert
            _ = comprobacion.Should().Be(new ComprobacionSoloLectura(true, "prod.ejemplo", Entrada: "prod.ejemplo"));
        }

        // Que el nombre no exista no se recuerda: si se crea, la llamada siguiente ya lo compara por sus direcciones.
        [Fact]
        public async Task EntradaQueNoExiste_FallaCerradoYNoSeRecuerda()
        {
            // Arrange
            int consultas = 0;
            Task<IPAddress[]> Creado(string nombre, CancellationToken _) =>
                Interlocked.Increment(ref consultas) == 1
                    ? Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound))
                    : Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") });

            _ = DestinosSoloLectura.TryParsear("nuevo.ejemplo", out DestinosSoloLectura destinos, out _, Creado).Should().BeTrue();

            // Act
            ComprobacionSoloLectura antes = await destinos.ComprobarAsync(Destino("root@10.0.0.5"), CancellationToken.None);
            ComprobacionSoloLectura despues = await destinos.ComprobarAsync(Destino("root@10.0.0.5"), CancellationToken.None);

            // Assert
            _ = antes.Should().Be(new ComprobacionSoloLectura(true, "nuevo.ejemplo", Entrada: "nuevo.ejemplo"));
            _ = despues.Should().Be(new ComprobacionSoloLectura(true, null));
        }

        // Una entrada que es un alias cuyo HostName no se resuelve también falla cerrado; el rechazo nombra el HostName y la
        // entrada tal como se escribió, y dice qué hacer (corregir la entrada o comprobar el DNS). Un destino que se llama como
        // su HostName coincide por texto.
        [Fact]
        public async Task EntradaQueEsAliasConHostNameQueNoSeResuelve_FallaCerradoYNombraLaEntrada()
        {
            // Arrange
            DestinosSoloLectura destinos = ConConfiguracion("fantasma");

            // Act
            ComprobacionSoloLectura otro = await destinos.ComprobarAsync(Destino("root@otro.ejemplo"), CancellationToken.None);
            ComprobacionSoloLectura porTexto = await destinos.ComprobarAsync(Destino("root@noexiste.ejemplo"), CancellationToken.None);
            string mensaje = DestinosSoloLectura.MensajeRechazo(otro, "root@otro.ejemplo:22", "ssh_exec")!;

            // Assert
            _ = otro.Should().Be(new ComprobacionSoloLectura(true, "noexiste.ejemplo", Entrada: "fantasma"));
            _ = porTexto.Should().Be(new ComprobacionSoloLectura(true, null));
            _ = mensaje.Should().Be("Rechazado: root@otro.ejemplo:22: no se pudo comprobar si es de solo lectura (no se resolvió noexiste.ejemplo, de la entrada 'fantasma' de NATIVE_SSH_SOLO_LECTURA); se rechaza por seguridad (configuración local de native_ssh, variable NATIVE_SSH_SOLO_LECTURA), así que ssh_exec no se ha ejecutado y no se ha enviado nada al servidor. ssh_read_file, ssh_search, ssh_find, ssh_list_dir, ssh_stat, ssh_download_file y ssh_logs (salvo podman, o un docker que sea podman o del que no se pueda comprobar que no lo es) siguen disponibles. No busques otra vía para modificar el servidor: la comprobación se repite en cada llamada y pasará cuando ese nombre se resuelva. Díselo al usuario: mientras no se resuelva, esa entrada rechaza las escrituras y ssh_set_cwd a todos los destinos con su usuario y puerto; si está mal escrita o el nombre ya no existe, quien configura native_ssh debe corregirla o quitarla de NATIVE_SSH_SOLO_LECTURA, y si no, comprobar el DNS (o /etc/hosts) de la máquina donde corre native_ssh.");
        }

        // El rechazo por una entrada que no se resuelve la nombra tal como se escribió, con su usuario y su puerto (no solo el
        // servidor), para que se pueda encontrar en NATIVE_SSH_SOLO_LECTURA; también si es un alias.
        [Theory]
        [InlineData("deploy@nadie.ejemplo:2222", "nadie.ejemplo")]
        [InlineData("deploy@fantasma:2222", "noexiste.ejemplo")]
        public async Task EntradaConUsuarioYPuertoQueNoSeResuelve_ElRechazoLaNombraEntera(string entrada, string noResuelto)
        {
            // Arrange
            DestinosSoloLectura destinos = ConConfiguracion(entrada);

            // Act
            ComprobacionSoloLectura comprobacion = await destinos.ComprobarAsync(Destino("deploy@10.0.0.6:2222"), CancellationToken.None);
            string mensaje = DestinosSoloLectura.MensajeRechazo(comprobacion, "deploy@10.0.0.6:2222", "ssh_exec")!;

            // Assert
            _ = comprobacion.Should().Be(new ComprobacionSoloLectura(true, noResuelto, Entrada: entrada));
            _ = mensaje.Should().Contain($"(no se resolvió {noResuelto}, de la entrada '{entrada}' de NATIVE_SSH_SOLO_LECTURA)");
        }

        // Si ssh -G no puede leer una entrada (plazo, salida repetida...), no se sabe a qué máquina lleva: falla cerrado con un
        // mensaje que lo dice, salvo que el destino coincida con otra entrada.
        [Fact]
        public async Task EntradaQueSshNoPuedeLeer_FallaCerrado()
        {
            // Arrange
            DestinosSoloLectura destinos = ConConfiguracion("mal, prod");

            // Act
            ComprobacionSoloLectura otro = await destinos.ComprobarAsync(Destino("root@10.0.0.9"), CancellationToken.None);
            ComprobacionSoloLectura laOtraEntrada = await destinos.ComprobarAsync(Destino("root@10.0.0.5"), CancellationToken.None);
            string mensaje = DestinosSoloLectura.MensajeRechazo(otro, "root@10.0.0.9:22", "ssh_exec")!;

            // Assert
            _ = otro.Should().Be(new ComprobacionSoloLectura(true, "mal", IsErrorConfiguracion: true));
            _ = laOtraEntrada.Should().Be(new ComprobacionSoloLectura(true, null));
            _ = mensaje.Should().Contain("no se pudo leer la entrada mal con la configuración de ssh (ssh -G)");
        }

        // Una subida o una escritura volcada que ya envió algo y se detiene porque la sesión no sabe a qué dirección está
        // conectada: el rechazo no dice que no se envió nada al servidor, sino lo que se envió.
        [Fact]
        public void ConLoYaEnviado_ConDireccionDesconocida_DiceLoEnviado()
        {
            // Arrange
            string rechazo = DestinosSoloLectura.MensajeNoComprobado("ana@ventana.ejemplo:22", "ssh_write_file", noResuelto: null, momento: ComprobacionEnum.AntesDelShell);

            // Act
            string resultado = DestinosSoloLectura.ConLoYaEnviado(rechazo, "ssh_write_file", "ssh_write_file se detuvo a medias");

            // Assert
            _ = rechazo.Should().Contain("así que la escritura de ssh_write_file no se ha enviado al servidor (la sesión lo comprobó antes de abrir el shell)");
            _ = resultado.Should().Contain("así que ssh_write_file se detuvo a medias.")
                .And.NotContain("no se ha enviado al servidor");
        }
    }
}

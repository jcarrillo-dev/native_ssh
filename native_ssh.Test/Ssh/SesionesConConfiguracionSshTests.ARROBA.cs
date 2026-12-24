using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Ssh
{
    // Un usuario con '@' (una cuenta de dominio: 'ana@corp.example'), como en OpenSSH, que parte el destino en la última '@'
    // y lo pasa entero con -l (medido con 'ssh -G'). Con la configuración de ssh (ssh -G de verdad): el texto de destino
    // que ssh_status enseña de una sesión, y el que dan las pistas, pasado otra vez como destino, elige esa misma sesión; un
    // servidor de solo lectura sigue rechazando las escrituras con ese usuario escrito y por su alias; y lo demás de la
    // validación del destino escrito (sin '-' al principio, sin '/', ':' ni espacios en el usuario) no cambia. Antes el
    // usuario escrito con '@' se rechazaba: el destino que ssh_status daba de esa sesión no servía para volver a ella.
    public sealed partial class SesionesConConfiguracionSshTests
    {
        private const string UsuarioDominio = "ana@corp.example";

        private void EscribirDominio() =>
            File.WriteAllText(_configuracion, $"Host dominio\n  HostName 127.0.0.1\n  User {UsuarioDominio}\n  Port 2222\n  IdentityFile /k/a\n");

        // Muchos alias a la misma sesión del usuario con '@'; el último puede cambiar de HostName.
        private void EscribirAliasDominio(int cantidad, bool isUltimoCambiado = false) =>
            File.WriteAllText(_configuracion, string.Concat(Enumerable.Range(1, cantidad).Select(i =>
                $"Host a{i:000}\n  HostName {(i == cantidad && isUltimoCambiado ? "localhost" : "127.0.0.1")}\n  User {UsuarioDominio}\n  Port 2222\n  IdentityFile /k/a\n")));

        [Fact]
        public async Task UsuarioConArroba_ElDestinoQueEnsenaSshStatus_VuelveALaMismaSesion()
        {
            // Arrange
            EscribirDominio();
            await Ejecutar("dominio");
            string texto = Herramientas.Estado(null).Sesiones.Single().Destino;

            // Act
            ResultadoEstado porTexto = Herramientas.Estado(texto);
            ResultadoAccion cierre = await Herramientas.DesconectarAsync(texto);

            // Assert
            _ = texto.Should().Be($"{UsuarioDominio}@127.0.0.1:2222");
            _ = porTexto.Sesiones.Should().ContainSingle().Which.Destino.Should().Be(texto);
            _ = cierre.IsHecho.Should().BeTrue(cierre.Mensaje);
            _ = _gestor.ListarSesiones().Should().BeEmpty();
        }

        // Pasado el tope de alias, con la configuración del último cambiada: la pista nombra la sesión con su usuario@servidor:
        // puerto y dice que se cierra con él; y ese texto la cierra.
        [Fact]
        public async Task UsuarioConArroba_ElDestinoQueDanLasPistas_CierraLaSesion()
        {
            // Arrange
            const int TopeAlias = 64;
            int cantidad = TopeAlias + 1;
            EscribirAliasDominio(cantidad);
            await Ejecutar([.. Enumerable.Range(1, cantidad).Select(i => $"a{i:000}")]);
            EscribirAliasDominio(cantidad, isUltimoCambiado: true);
            string clave = $"{UsuarioDominio}@127.0.0.1:2222";

            // Act
            ResultadoAccion pista = await Herramientas.DesconectarAsync($"a{cantidad:000}");
            ResultadoAccion cierre = await Herramientas.DesconectarAsync(clave);

            // Assert
            _ = pista.Mensaje.Should().Contain($"{clave}, que se cierra con {clave}");
            _ = cierre.IsHecho.Should().BeTrue(cierre.Mensaje);
            _ = _gestor.ListarSesiones().Should().BeEmpty();
        }

        // El User de 'prod' cambió con su sesión viva a uno con '@': la pista de ssh_disconnect con 'prod' sugiere un destino que
        // la cierra, y lo hace. (Antes la pista decía que ese destino se rechazaba: UserQueUnDestinoNoAdmite_… con «ana@corp».)
        [Fact]
        public async Task UserConArrobaQueCambio_LaPistaSugiereUnDestinoQueLaCierra()
        {
            // Arrange
            EscribirProdCambiado("User deploy", "User ana@corp");
            await Ejecutar("prod");
            EscribirProd();

            // Act
            ResultadoAccion pista = await Herramientas.DesconectarAsync("prod");
            ResultadoAccion cierre = await Herramientas.DesconectarAsync("ana@corp@prod:2222");

            // Assert
            _ = pista.Mensaje.Should().Contain("ana@corp@127.0.0.1:2222, que se cierra con ana@corp@prod:2222");
            _ = cierre.IsHecho.Should().BeTrue(cierre.Mensaje);
            _ = _gestor.ListarSesiones().Should().BeEmpty();
        }

        [Theory]
        [InlineData("x@y@127.0.0.1:2222")]
        [InlineData($"{UsuarioDominio}@127.0.0.1:2222")]
        [InlineData("dominio")]
        public async Task ServidorDeSoloLectura_ConUnUsuarioConArroba_RechazaLaEscritura(string destino)
        {
            // Arrange
            EscribirDominio();
            _ = DestinosSoloLectura.TryParsear("127.0.0.1", out DestinosSoloLectura soloLectura, out string? error).Should().BeTrue(error);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", ConfiguracionSsh = _configuracion, SoloLectura = soloLectura };
            await using GestorSesiones gestor = new(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorConfiguracionSsh(opciones, NullLogger<ResolutorConfiguracionSsh>.Instance));
            HerramientasSsh herramientas = new(gestor, opciones);

            // Act
            Func<Task> escribir = () => herramientas.EjecutarAsync(destino, "touch /tmp/x").ComoComando();

            // Assert
            _ = (await escribir.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().StartWith("Rechazado:").And.Contain("modo solo lectura");
        }

        // Lo demás de la validación del destino escrito no cambia: ni un '-' al principio, ni '/', ':' o '%' en el usuario, ni
        // en el servidor lo que no admitía.
        [Theory]
        [InlineData("-x@y@127.0.0.1")]
        [InlineData("x@y/z@127.0.0.1")]
        [InlineData("x:y@z@127.0.0.1")]
        [InlineData("x@y%z@127.0.0.1")]
        [InlineData("x@y@-127.0.0.1")]
        [InlineData("x@y@web%x")]
        public void DestinoEscrito_LoDemasDeLaValidacionNoCambia(string texto)
        {
            // Act
            Action leer = () => _gestor.ParsearDestino(texto);

            // Assert
            _ = leer.Should().Throw<NativeSshException>().Which.Message.Should().Contain("no válido para leerlo con la configuración de ssh");
        }

        // Con la configuración de ssh, la misma regla que sin ella y que en las entradas de solo lectura: un usuario con un trozo
        // vacío entre '@' (empieza o acaba por '@', o lleva '@@') no existe, y el destino no es válido (no llega a ssh -G).
        // 'ana@corp.example@…' sigue valiendo (DestinoEscritoConUsuarioConArroba_SeLeeComoSsh).
        [Theory]
        [InlineData("usuario@@127.0.0.1:2222")]
        [InlineData("@root@127.0.0.1:2222")]
        [InlineData("ana@@corp.example@dominio")]
        [InlineData("@@dominio")]
        public void DestinoEscritoConUnTrozoVacioEntreArrobas_ConConfiguracion_NoEsValido(string texto)
        {
            // Arrange
            EscribirDominio();

            // Act
            Action leer = () => _gestor.ParsearDestino(texto);

            // Assert
            _ = leer.Should().Throw<NativeSshException>().Which.Message.Should().StartWith($"Destino '{texto}' no válido.");
        }

        // Con la configuración de ssh, la frase de la regla de la '@' también va solo cuando esa regla es la causa.
        [Theory]
        [InlineData("ana@corp.example@127.0.0.1:0", false)]
        [InlineData("usuario@127.0.0.1:99999", false)]
        [InlineData("usuario@@127.0.0.1:2222", true)]
        public void DestinoNoValido_ConConfiguracion_LaFraseDeLaArroba_SoloSiEsLaCausa(string texto, bool isConFrase)
        {
            // Arrange
            EscribirDominio();

            // Act
            Action leer = () => _gestor.ParsearDestino(texto);

            // Assert
            string mensaje = leer.Should().Throw<NativeSshException>().Which.Message;
            _ = mensaje.Should().StartWith($"Destino '{texto}' no válido.");
            _ = mensaje.Contains("Un usuario con '@' (una cuenta de dominio) no empieza ni acaba por '@' ni lleva '@@'.", StringComparison.Ordinal).Should().Be(isConFrase, mensaje);
        }

        [Fact]
        public void DestinoEscritoConUsuarioConArroba_SeLeeComoSsh()
        {
            // Arrange
            EscribirDominio();

            // Act
            DestinoSsh destino = _gestor.ParsearDestino($"{UsuarioDominio}@127.0.0.1:2222");

            // Assert
            _ = destino.Usuario.Should().Be(UsuarioDominio);
            _ = destino.Servidor.Should().Be("127.0.0.1");
            _ = destino.Puerto.Should().Be(2222);
        }
    }
}

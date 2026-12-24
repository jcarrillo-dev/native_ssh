using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // El reintento cuando el puerto que dio Libre() ya está en uso al escuchar (PuertosPruebas.EnPuertoLibre, con el que
    // arrancan SshdPropio y SshdLocal.EnPuertoLibre, y la copia de ServidorHttpBinario), forzado: el gancho de Libre() ocupa el
    // primer puerto que da (LadronPuertos), como otro que lo toma entre la sonda y la escucha, y lo que se arranca tiene que
    // escuchar en otro. Las copias de la negociación de la clave del host y de MedidaFlujoHttpTests se fuerzan en sus clases.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class PuertoTomadoTests
    {
        [Fact]
        public void SshdPropio_ConElPuertoTomadoAlEscuchar_ArrancaEnOtro()
        {
            // Arrange
            using LadronPuertos ladron = new();

            // Act
            using SshdPropio sshd = new(string.Empty);

            // Assert
            _ = ladron.Robados.Should().ContainSingle("el gancho tomó el primer puerto");
            _ = sshd.Sshd.Puerto.Should().NotBe(ladron.Robados[0]);
        }

        // El ladrón solo cuenta como robado el puerto que retiene. Si otro tiene el primero mientras lo intenta (y lo suelta
        // justo después), no lo cuenta y toma el siguiente: el sshd no arranca en ninguno de los dos.
        [Fact]
        public void Ladron_ConOtroDuenoPasajeroEnElPrimerPuerto_NoLoCuentaYTomaElSiguiente()
        {
            // Arrange
            int? pasajero = null;
            using LadronPuertos ladron = new(puerto =>
            {
                if (pasajero is not null)
                    return null;
                pasajero = puerto;
                TcpListener escucha = new(IPAddress.Loopback, puerto);
                escucha.Start();
                return escucha;
            });

            // Act
            using SshdPropio sshd = new(string.Empty);

            // Assert
            _ = pasajero.Should().NotBeNull("el dueño pasajero tuvo el primer puerto");
            _ = ladron.Robados.Should().ContainSingle("el ladrón tomó un puerto").Which.Should().NotBe(pasajero!.Value, "no lo tomó él: lo tenía otro");
            _ = sshd.Sshd.Puerto.Should().NotBe(ladron.Robados[0]).And.NotBe(pasajero.Value);
        }

        [Fact]
        public async Task BinarioPorHttp_ConElPuertoTomadoAlEscuchar_ArrancaEnOtro()
        {
            // Arrange
            using LadronPuertos ladron = new();

            // Act
            await using ServidorHttpBinario servidor = await ServidorHttpBinario.ArrancarEnPuertoLibreAsync(new Dictionary<string, string> { [NativeSsh.Transporte.TokenHttp.VariableToken] = "token-del-puerto-tomado" });

            // Assert
            _ = ladron.Robados.Should().ContainSingle("el gancho tomó el primer puerto");
            _ = servidor.Puerto.Should().NotBe(ladron.Robados[0]);
        }
    }
}

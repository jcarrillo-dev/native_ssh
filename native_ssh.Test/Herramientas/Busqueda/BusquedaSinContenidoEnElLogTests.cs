using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Herramientas.Busqueda
{
    // Con NATIVE_SSH_NIVEL_LOG en Debug, ssh_search no escribe en el log nada de lo que leyó del servidor (ni el contenido de
    // un archivo ni un nombre): de un registro ilegible, o de lo que llegó sin NUL al final, el log dice el modo y cuántos
    // caracteres tenía. La respuesta sí lo enseña, marcado: va al modelo, no al log.
    public sealed class BusquedaSinContenidoEnElLogTests
    {
        private const string Canario = "CANARIO-contenido-7c1f";

        [Theory]
        [InlineData("Contexto", "/srv/a.txt\u0000x:" + Canario + "\n")]
        [InlineData("Recuento", "/srv/a.txt\u000012x" + Canario + "\n")]
        [InlineData("Recuento", "/srv/a.txt\u000099999999999999999999" + "\n/srv/" + Canario + "\u00001\n")]
        [InlineData("Lineas", "/srv/a.txt\u00001:bien\n/srv/" + Canario)]
        [InlineData("Contexto", "/srv/a.txt\u00001:bien\n/srv/" + Canario)]
        [InlineData("Recuento", "/srv/a.txt\u00001\n/srv/" + Canario)]
        public void RegistroIlegibleOColaSinNul_ElLogNoLlevaLoLeido(string modo, string salida)
        {
            // Arrange
            using LoggerPrueba bitacora = new();

            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, MarcasLecturaFalsas.MotorPrueba + "grep -E\n" + salida, string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", "/srv", 50, Enum.Parse<HerramientasSsh.ModoBusquedaEnum>(modo), bitacora: bitacora);

            // Assert
            _ = bitacora.Entradas.Should().NotBeEmpty("el registro raro se anota en el log");
            foreach (EntradaLog entrada in bitacora.Entradas)
                _ = entrada.Mensaje.Should().NotContain(Canario).And.NotContain("CANARIO");
            _ = texto.Should().NotBeNull();
        }
    }
}

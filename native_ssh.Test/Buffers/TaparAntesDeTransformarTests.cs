using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Respuestas;

namespace NativeSsh.Test.Buffers
{
    // Lo que native_ssh escapa, sanea o recorta del texto del servidor antes de responder se tapa antes de transformarlo, con
    // los secretos de ssh_input de las sesiones de la llamada (ContextoTapado): transformado, el filtro de las respuestas no lo
    // reconocía y salía entero o en trozo. Cada sitio, con un secreto que su transformación cambia (un corchete que se escapa,
    // un « que se quita) o que su recorte parte.
    public sealed class TaparAntesDeTransformarTests : IDisposable
    {
        private const string Marca = "[native_ssh: secreto oculto]";

        private readonly SecretosSesion _secretos = new();

        public TaparAntesDeTransformarTests() => ContextoTapado.Actual = new ContextoTapado();

        // El contexto de la llamada es un AsyncLocal: se quita para que no lo vea otra prueba en el mismo flujo.
        public void Dispose() => ContextoTapado.Actual = null;

        private void Registrar(string secreto)
        {
            _ = _secretos.Registrar(Encoding.UTF8.GetBytes(secreto));
            ContextoTapado.Anotar(_secretos);
        }

        // Ningún trozo del secreto de 'minimo' caracteres o más.
        private static void SinTrozo(string texto, string secreto, int minimo)
        {
            for (int inicio = 0; inicio + minimo <= secreto.Length; inicio++)
                _ = texto.Should().NotContain(secreto.Substring(inicio, minimo));
        }

        [Fact]
        public void EscaparTextoServidor_ConCorchete_NoDejaElSecretoEscapado()
        {
            // Arrange
            Registrar("Cor]chete-Sec-8a1");

            // Act
            string texto = HerramientasSsh.EscaparTextoServidor("stderr: Cor]chete-Sec-8a1 fin", isCorchete: true);

            // Assert
            _ = texto.Should().NotContain("chete-Sec").And.Contain("[native_ssh: secreto oculto");
        }

        [Fact]
        public void Marcar_UnDatoConElSecretoYUnCorchete_NoLoDejaEscapado()
        {
            // Arrange
            Registrar("Mar]car\"Sec-3b2");
            MethodInfo marcar = typeof(HerramientasSsh).GetMethod("Marcar", BindingFlags.NonPublic | BindingFlags.Static)!;

            // Act
            string texto = (string)marcar.Invoke(null, ["linea con Mar]car\"Sec-3b2 dentro"])!;

            // Assert
            _ = texto.Should().NotContain("car\\\"Sec").And.Contain("[native_ssh: secreto oculto");
        }

        [Fact]
        public void EscaparNombre_UnNombreQueSeEscapa_NoDejaElSecretoEscapado()
        {
            // Arrange
            Registrar("Nom\"bre\\😀-77");
            MethodInfo escapar = typeof(HerramientasSsh).GetMethod("EscaparNombre", BindingFlags.NonPublic | BindingFlags.Static)!;
            StringBuilder listado = new();

            // Act
            _ = escapar.Invoke(null, [listado, "[n_Nom\"bre\\😀-77"]);

            // Assert
            _ = listado.ToString().Should().NotContain("bre\\\\😀").And.Contain(Marca);
        }

        [Fact]
        public void Sanear_UnValorConCiteYRecortado_NoDejaElSecretoNiUnTrozo()
        {
            // Arrange
            Registrar("San«ear»Sec-0123456789");
            Registrar("RecorteSec-0123456789AB");

            // Act
            string sinCita = HerramientasSsh.Sanear("valor San«ear»Sec-0123456789 fin");
            string recortado = HerramientasSsh.Sanear(new string('v', 190) + "RecorteSec-0123456789AB");

            // Assert
            _ = sinCita.Should().NotContain("SanearSec").And.Contain(Marca);
            SinTrozo(recortado, "RecorteSec-0123456789AB", 4);
            _ = recortado.Should().EndWith("…");
        }

        [Fact]
        public void SalidaDelScriptEnUnError_AcotadaASuFinal_NoDejaElFinalDeUnSecreto()
        {
            // Arrange: los últimos 2000 caracteres empiezan en medio del secreto.
            const string Secreto = "Qz7Xk9WvTmPrLsNbCD";
            Registrar(Secreto);
            string salida = new string('s', 3000) + Secreto + new string('t', 1990);

            // Act
            string descrita = InformeEscritura.DescribirSalidaDelScript(salida);
            string acotada = InformeEscritura.AcotarSalidaDelScript(salida);

            // Assert: sin trozo, y con lo que no es el secreto (el final de la salida).
            SinTrozo(descrita, Secreto, 4);
            SinTrozo(acotada, Secreto, 4);
            _ = descrita.Should().StartWith(" Salida del script").And.EndWith(new string('t', 1990));
            _ = acotada.Should().StartWith("Salida del script").And.EndWith(new string('t', 1990));
        }

        [Fact]
        public void LineaDelPerfilSinBash_AcotadaA300_NoDejaElPrincipioDeUnSecreto()
        {
            // Arrange
            const string Secreto = "PerfilSec-0123456789EF";
            Registrar(Secreto);

            // Act
            string limpia = RespuestaSinBash.Limpiar(new string('p', 290) + Secreto);

            // Assert: sin trozo, y con lo que no es el secreto (el principio de la línea).
            SinTrozo(limpia, Secreto, 4);
            _ = limpia.Should().StartWith(new string('p', 290));
        }
    }
}

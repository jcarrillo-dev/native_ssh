using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Buffers
{
    // Ninguna limpieza recompone un secreto después de tapar: con dos secretos relacionados (una contraseña y su variante, el
    // corto dentro del largo), el largo partido por lo que la limpieza quita (un color, un separador de Unicode, un espacio de
    // anchura cero) lleva dentro el corto entero. Cada sitio que limpia lo que dio el servidor busca en crudo y en lo limpio
    // sobre el original y tapa la unión: si tapaba en crudo, limpiaba y volvía a buscar, el corto ya era la marca y del largo
    // salía lo que no es del corto ('!db'). Y la frontera de las respuestas, con varias sesiones en la llamada, busca los
    // secretos de todas sobre el texto original: buscando la segunda sobre lo ya tapado por la primera, salía el resto.
    public sealed class LimpiezaConSecretosRelacionadosTests
    {
        private const string Corto = "Base2024";
        private const string Largo = "Base2024!db";

        private static SecretosSesion Sesion(params string[] secretos)
        {
            SecretosSesion sesion = new();
            foreach (string secreto in secretos)
                _ = sesion.Registrar(Encoding.UTF8.GetBytes(secreto));
            return sesion;
        }

        private static byte[] U(string texto) => Encoding.UTF8.GetBytes(texto);

        // La salida de una herramienta por el shell, entera (HerramientasSsh.ReconstruirTapada): grep --color pinta el largo.
        [Fact]
        public void ATextoTapado_ElLargoConUnColorEnMedio_SaleEnteroComoLaMarca()
        {
            // Act
            string texto = ConversorTexto.ATextoTapado(U($"password={Corto}\u001b[01;31m\u001b[K!db\u001b[m\u001b[K\nmas\n"), Sesion(Corto, Largo), isComoTerminal: false);

            // Assert
            _ = texto.Should().Be("password=[native_ssh: secreto oculto]\nmas\n");
        }

        // La vista previa de guardarSalida.
        [Fact]
        public void VistaPrevia_ElLargoConUnColorEnMedio_SaleEnteroComoLaMarca()
        {
            // Act
            string vista = SalidaGuardada.ComponerVistaPrevia(U($"password={Corto}\u001b[01;31m\u001b[K!db\u001b[m\u001b[K\nmas\n"), 2, isSinSaltoFinal: false, isCortadaAlFinal: false, Sesion(Corto, Largo));

            // Assert
            _ = vista.Should().Be("password=[native_ssh: secreto oculto]\nmas\n");
        }

        // La última línea de la vista previa, cortada por el script a mitad del largo, que lleva dentro el corto entero: lo que al
        // final puede ser el principio de un secreto se busca también en lo que queda al limpiarla (el largo partido por un
        // color solo se ve ahí). Buscado solo en crudo y en la línea ya tapada (con el corto como la marca), salía su resto.
        [Fact]
        public void VistaPrevia_CortadaDentroDelLargoQueLlevaElCorto_NoDaSuResto()
        {
            // Act: el script cortó la última línea tras '!d', a mitad del largo.
            string vista = SalidaGuardada.ComponerVistaPrevia(U($"password={Corto}\u001b[0m!d"), 1, isSinSaltoFinal: true, isCortadaAlFinal: true, Sesion(Corto, Largo));

            // Assert
            _ = vista.Should().StartWith("password=").And.NotContain("!d").And.NotContain(Corto);
        }

        // Un valor que cita ssh_info (Sanear quita, entre otros, U+200B) y una línea de un servidor sin bash
        // (RespuestaSinBash.Limpiar quita, entre otros, U+2028).
        [Theory]
        [InlineData("\u200b", true)]
        [InlineData("\u2028", false)]
        public void SanearYLimpiar_ElLargoPartidoPorLoQueSeQuita_SaleEnteroComoLaMarca(string partidor, bool isSanear)
        {
            // Arrange
            SecretosSesion sesion = Sesion(Corto, Largo);
            string valor = $"valor {Corto}{partidor}!db fin";
            ContextoTapado? antes = ContextoTapado.Actual;
            string texto;
            try
            {
                ContextoTapado.Actual = ContextoTapado.DeLaCola(sesion);

                // Act
                texto = isSanear ? HerramientasSsh.Sanear(valor) : RespuestaSinBash.Limpiar(valor, sesion);
            }
            finally
            {
                ContextoTapado.Actual = antes;
            }

            // Assert
            _ = texto.Should().Be("valor [native_ssh: secreto oculto] fin");
        }

        // La frontera de una respuesta que toca dos sesiones (ssh_status sin destino), cada una con uno de los dos secretos:
        // el largo de la segunda lleva dentro el corto de la primera.
        [Fact]
        public void Frontera_DosSesionesConSecretosQueSeSolapan_NoDejaElResto()
        {
            // Arrange
            SecretosSesion primera = Sesion(Corto);
            SecretosSesion segunda = Sesion(Largo);

            // Act
            string texto = FiltroTapado.TaparTexto($"\"comando\":\"[ssh_write_file] /srv/{Largo}/f.txt\"", [primera, segunda], out int tapados);

            // Assert
            _ = texto.Should().Be("\"comando\":\"[ssh_write_file] /srv/[native_ssh: secreto oculto]/f.txt\"");
            _ = tapados.Should().Be(1);
        }
    }
}

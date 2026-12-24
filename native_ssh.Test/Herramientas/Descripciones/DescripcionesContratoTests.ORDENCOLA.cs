using FluentAssertions;
using NativeSsh.Configuracion;

namespace NativeSsh.Test.Herramientas.Descripciones
{
    // El orden de la cola del shell tiene su límite dicho donde se promete: las herramientas que van por la cola (por HTTP, o
    // con otro texto de destino, no se garantiza), las instructions, y ssh_upload_file, cuya colocación va detrás de lo
    // anterior pero a la que nadie espera (se espera con ssh_output).
    public sealed partial class DescripcionesContratoTests
    {
        private const string LimiteOrdenCola = "Por HTTP, o con otro texto de destino, no se garantiza el orden; ahí, espera la respuesta antes de lanzar lo que dependa de ella.";

        [Theory]
        [InlineData("ssh_exec")]
        [InlineData("ssh_write_file")]
        [InlineData("ssh_replace_file_content")]
        public void ColaDelShell_DiceElLimiteDelOrden(string herramienta) =>
            _ = Descripcion(herramienta).Should().Contain(LimiteOrdenCola);

        [Fact]
        public void Subida_SuColocacionVaDetrasPeroNadieLaEspera() =>
            _ = Descripcion("ssh_upload_file").Should().Contain("la colocación final sí va por su cola, como ssh_write_file, detrás de lo que llegó antes, pero lo que llega después no la espera (la subida puede tardar): si depende del archivo subido, espera a su final con ssh_output.");

        [Fact]
        public void Instrucciones_DicenElLimiteDelOrden() =>
            _ = InstruccionesServidor.Texto.Should().Contain("van por él en cola (por HTTP o con otro texto de destino, sin orden: espera la respuesta);");
    }
}

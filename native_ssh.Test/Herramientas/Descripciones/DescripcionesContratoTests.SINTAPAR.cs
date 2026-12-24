using FluentAssertions;

namespace NativeSsh.Test.Herramientas.Descripciones
{
    // ssh_upload_file dice que copia el contenido tal cual, sin tapar, y que no hace falta leerlo ni calcular su hash: un modelo
    // que duda de si un .env llega tapado lo leería o sacaría su hash para comprobarlo.
    public sealed partial class DescripcionesContratoTests
    {
        [Fact]
        public void Subida_DiceQueCopiaSinTaparYQueNoHaceFaltaComprobarlo() =>
            _ = Descripcion("ssh_upload_file").Should().Contain("Lo copia tal cual, sin tapar (un secreto dentro de un .env llega intacto), y ya compara el sha256: no hace falta leerlo ni calcular su hash para comprobarlo.");

        // ssh_download_file dice lo mismo de la bajada: la copia de la bandeja es el archivo del servidor tal cual, sin tapar.
        [Fact]
        public void Bajada_DiceQueCopiaSinTapar() =>
            _ = Descripcion("ssh_download_file").Should().Contain("Lo copia tal cual, sin tapar (un secreto dentro de un .env llega intacto a la bandeja).");

        // El parámetro 'secreto' de ssh_input dice lo que tapa (lo que el destino devuelva después de enviarlo y hasta
        // ssh_disconnect) y que lo devuelto antes no está cubierto, como el tema de secretos y docs/seguridad.md: sin eso, el
        // modelo podía creer tapado lo que el servidor ya le había dado en claro.
        [Fact]
        public void Input_Secreto_DiceQueLoDevueltoAntesDeEnviarloNoEstaCubierto() =>
            _ = Parametro("ssh_input", "secreto").Should().Contain("con 4 bytes o más, en lo que devuelva este destino después de enviarlo y hasta ssh_disconnect (ssh_reset_shell no lo olvida); lo que devolvió antes de enviarlo no está cubierto y puede salir en claro, entero o en parte;");
    }
}

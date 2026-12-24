using FluentAssertions;

namespace NativeSsh.Test.Herramientas.Descripciones
{
    public sealed partial class DescripcionesContratoTests
    {
        // 'escrituraBloqueada' sale en las sesiones de ssh_status cuando una escritura al shell lleva segundos sin que el
        // servidor la acepte: la descripción lo nombra justo tras isSinPerfil, con qué hacer, como los demás campos.
        [Fact]
        public void Status_NombraEscrituraBloqueadaTrasIsSinPerfil() =>
            _ = Descripcion("ssh_status").Should().Contain("(ssh_reset_shell con sinPerfil=true). 'escrituraBloqueada', si aparece en una sesión, dice que una escritura a su shell lleva segundos sin que el servidor la acepte y qué hacer (ssh_disconnect la libera). Si hay destinos en modo solo lectura");
    }
}

using FluentAssertions;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // La guarda al arrancar de la vista del anfitrión (VistaDelAnfitrion.Exigir) mira la clase de prueba que la pide por su
    // tipo, no por su nombre: una clase anidada que se llame como una de la lista de docs/pruebas.md no la pide en su nombre.
    public sealed class VistaDelAnfitrionTests
    {
        [Fact]
        public void Exigir_DesdeUnaClaseAnidadaConElNombreDeUnaDeLaLista_Falla()
        {
            // Arrange
            Action exigir = SshdLocalIdioma.Pedir;

            // Act y Assert
            _ = VistaDelAnfitrion.Documentadas(VistaDelAnfitrion.RutaPruebasMd()).Should().Contain(nameof(SshdLocalIdioma), "la clase anidada se llama como una de la lista");
            _ = exigir.Should().Throw<InvalidOperationException>().WithMessage($"*Arnés de pruebas cerrado*{nameof(VistaDelAnfitrionTests)}*no está en la lista*");
        }

        // La lista que lee el arnés es la de docs/pruebas.md, entera y sin nada más: un nombre de clase entre comillas
        // invertidas en otro punto de esa lista (p. ej. al describir otro sshd) daría la vista del anfitrión a esa clase.
        [Fact]
        public void Documentadas_SonLasSeisClasesDeLaLista()
        {
            // Act
            IReadOnlySet<string> lista = VistaDelAnfitrion.Documentadas(VistaDelAnfitrion.RutaPruebasMd());

            // Assert
            _ = lista.Should().BeEquivalentTo(["SshdLocalAislado", "SshdLocalSftp", "SshdLocalIdioma", "LogsIntegracionTests", "LogsRevisionDeltaTests", "ConfinamientoSshdTests"]);
        }

        // La lista da nombres sin espacio de nombres: vale una clase de primer nivel con un nombre de la lista que no lleve
        // ninguna otra de primer nivel. Con dos que se llamen igual (aquí, los dos Timer de .NET), no vale ninguna; una anidada,
        // tampoco.
        [Fact]
        public void IsPermitida_SoloLaDePrimerNivelConUnNombreUnico()
        {
            // Arrange
            HashSet<string> lista = ["Timer", "SpecialFolder"];

            // Act y Assert
            _ = VistaDelAnfitrion.IsPermitida(typeof(System.Threading.Timer), lista, [typeof(System.Threading.Timer), typeof(string)]).Should().BeTrue();
            _ = VistaDelAnfitrion.IsPermitida(typeof(System.Threading.Timer), lista, [typeof(System.Threading.Timer), typeof(System.Timers.Timer)]).Should().BeFalse("otra clase de primer nivel se llama igual");
            _ = VistaDelAnfitrion.IsPermitida(typeof(Environment.SpecialFolder), lista, [typeof(Environment.SpecialFolder)]).Should().BeFalse("es anidada");
            _ = VistaDelAnfitrion.IsPermitida(typeof(string), lista, [typeof(string)]).Should().BeFalse("no está en la lista");
        }

        // Se llama como la clase de la lista que arranca el sshd en español, pero es otra: anidada en esta.
        private static class SshdLocalIdioma
        {
            public static void Pedir() => VistaDelAnfitrion.Exigir();
        }
    }
}

using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // La reserva del temporal de una transferencia se suelta antes de publicar su final y, por si algo falla en medio, otra vez
    // al terminar: esa segunda vez no puede quitarle la reserva a la transferencia que ya la tomó entre medias.
    public sealed class ReservaTemporalTests
    {
        [Fact]
        public void SoltarTemporal_SoloSueltaLaReservaDeSuPeticion()
        {
            // Arrange
            string clave = $"prueba:{Guid.NewGuid():N}";
            try
            {
                _ = HerramientasSsh.TomarTemporal(clave, "a").Should().BeTrue();
                HerramientasSsh.SoltarTemporal(clave, "a");
                _ = HerramientasSsh.TomarTemporal(clave, "b").Should().BeTrue("la de 'a' ya se soltó");

                // Act: 'a' la suelta otra vez (al terminar, tras haberla soltado antes de publicar su final).
                HerramientasSsh.SoltarTemporal(clave, "a");

                // Assert
                _ = HerramientasSsh.ReservaDeTemporal(clave).Should().Be("b", "la reserva es de 'b' hasta que 'b' la suelte");
                _ = HerramientasSsh.TomarTemporal(clave, "c").Should().BeFalse("'b' sigue con ella");
            }
            finally
            {
                HerramientasSsh.SoltarTemporal(clave, "b");
            }
        }
    }
}

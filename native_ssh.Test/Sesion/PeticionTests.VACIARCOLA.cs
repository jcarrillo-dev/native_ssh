using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Sesion
{
    // La marca de ssh_reset_shell con vaciarCola=true (Peticion.IsParadaPorVaciarCola) solo la pone el final que termina la
    // petición, bajo el mismo candado: con la petición ya terminada, o con su final reservado por otro (el reset que la cortó),
    // TryFinalizar, TryReservarFinal y SolicitarCancelacion con isPorVaciarCola devuelven false, no la marcan y no cambian su
    // final. Si no, en una carrera con ssh_cancel, lo que esperaba a un ssh_set_cwd parado así diría que lo paró
    // ssh_reset_shell con vaciarCola=true: la causa equivocada.
    public partial class PeticionTests
    {
        [Theory]
        [InlineData("TryFinalizar", "terminada", false)]
        [InlineData("TryFinalizar", "terminada", true)]
        [InlineData("TryFinalizar", "reservada", false)]
        [InlineData("TryFinalizar", "reservada", true)]
        [InlineData("TryReservarFinal", "terminada", false)]
        [InlineData("TryReservarFinal", "terminada", true)]
        [InlineData("TryReservarFinal", "reservada", false)]
        [InlineData("TryReservarFinal", "reservada", true)]
        [InlineData("SolicitarCancelacion", "terminada", false)]
        [InlineData("SolicitarCancelacion", "terminada", true)]
        [InlineData("SolicitarCancelacion", "reservada", false)]
        [InlineData("SolicitarCancelacion", "reservada", true)]
        public void VaciarCola_ConOtroFinalYa_DevuelveFalseNoLaMarcaNiCambiaSuFinal(string metodo, string previo, bool isEjecutando)
        {
            // Arrange: la petición, encolada o ya en el bucle, con su final ya puesto (un ssh_cancel) o reservado (un reset).
            Peticion peticion = Nueva();
            if (isEjecutando)
                _ = peticion.TryMarcarEjecutando();
            bool isPrevio = previo == "terminada"
                ? peticion.TryFinalizar(EstadoPeticionEnum.Cancelado, 130, "aviso de ssh_cancel")
                : peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, "aviso del reset");

            // Act
            bool isHecho = metodo switch
            {
                "TryFinalizar" => peticion.TryFinalizar(EstadoPeticionEnum.Cancelado, 130, "aviso del vaciado", isPorVaciarCola: true),
                "TryReservarFinal" => peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, "aviso del vaciado", isPorVaciarCola: true),
                _ => peticion.SolicitarCancelacion(plazo: null, "aviso del vaciado", isPorVaciarCola: true)
            };
            bool isFinalizadaTrasLaLlamada = peticion.IsFinalizada;
            bool isPublicada = peticion.PublicarFinalReservado();

            // Assert
            _ = isPrevio.Should().BeTrue();
            _ = isHecho.Should().BeFalse($"{metodo} no termina una petición {previo}");
            _ = peticion.IsParadaPorVaciarCola.Should().BeFalse($"{metodo} no es el final que la termina: no la marca");
            _ = isFinalizadaTrasLaLlamada.Should().Be(previo == "terminada", "una petición reservada solo la termina quien la reservó");
            _ = isPublicada.Should().Be(previo == "reservada");
            _ = (peticion.Estado, peticion.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, previo == "terminada" ? "aviso de ssh_cancel" : "aviso del reset"), "su final es el de antes");
        }

        // El control: cuando es el final que la termina (o el que se reserva), la marca. SolicitarCancelacion solo la termina
        // en la cola (Encolado); con la petición ya en el bucle, pide su cancelación, que la termina después con otro final, y
        // no la marca.
        [Theory]
        [InlineData("TryFinalizar", false, true)]
        [InlineData("TryFinalizar", true, true)]
        [InlineData("TryReservarFinal", false, true)]
        [InlineData("TryReservarFinal", true, true)]
        [InlineData("SolicitarCancelacion", false, true)]
        [InlineData("SolicitarCancelacion", true, false)]
        public void VaciarCola_ConElFinalQueLaTermina_LaMarca(string metodo, bool isEjecutando, bool isMarcaEsperada)
        {
            // Arrange
            Peticion peticion = Nueva();
            if (isEjecutando)
                _ = peticion.TryMarcarEjecutando();

            // Act
            bool isHecho = metodo switch
            {
                "TryFinalizar" => peticion.TryFinalizar(EstadoPeticionEnum.Cancelado, 130, "aviso del vaciado", isPorVaciarCola: true),
                "TryReservarFinal" => peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, "aviso del vaciado", isPorVaciarCola: true),
                _ => peticion.SolicitarCancelacion(plazo: null, "aviso del vaciado", isPorVaciarCola: true)
            };

            // Assert
            _ = isHecho.Should().BeTrue();
            _ = peticion.IsParadaPorVaciarCola.Should().Be(isMarcaEsperada);
        }
    }
}

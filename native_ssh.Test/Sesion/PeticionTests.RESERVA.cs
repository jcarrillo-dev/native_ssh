using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Sesion
{
    // El final que ssh_reset_shell reserva para la petición que tiene el bucle (Peticion.TryReservarFinal) y publica tras
    // cerrar su canal: mientras tanto nadie más la termina ni dice de ella lo que no la terminó, y su comando ya no se envía.
    public partial class PeticionTests
    {
        [Fact]
        public async Task FinalReservado_NadieMasLaTerminaYSePublicaElReservado()
        {
            // Arrange
            Peticion peticion = Nueva();
            _ = peticion.TryMarcarEjecutando();

            // Act
            bool isReservada = peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, "aviso del reset");
            bool isFinalizadaPorOtro = peticion.TryFinalizar(EstadoPeticionEnum.ShellPerdido, -1, "otro");
            bool isConTexto = peticion.TryFinalizarConTexto(EstadoPeticionEnum.Completado, 0, "texto", null);
            bool isRechazoSoloLectura = peticion.TryRechazarSoloLectura("solo lectura", isSinComprobar: false);
            bool isRechazoOtraSesion = peticion.TryRechazarOtraSesion("otra sesión");
            bool isTerminadaAntes = peticion.IsFinalizada;
            bool isNoEnviable = peticion.IsTerminadaOReservada;
            bool isPublicada = peticion.PublicarFinalReservado();
            await peticion.Finalizacion.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = (isReservada, isFinalizadaPorOtro, isConTexto, isRechazoSoloLectura, isRechazoOtraSesion).Should().Be((true, false, false, false, false));
            _ = (isTerminadaAntes, isNoEnviable, isPublicada).Should().Be((false, true, true));
            _ = (peticion.Estado, peticion.CodigoSalida, peticion.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, 130, (string?)"aviso del reset"));
            _ = (peticion.IsRechazadaSoloLectura, peticion.IsRechazadaOtraSesion).Should().Be((false, false), "los rechazos que no la terminaron no dejan su señal");
            _ = peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, null).Should().BeFalse("ya terminó");
        }

        [Fact]
        public void FinalReservado_UnaTerminadaNoSeReserva()
        {
            // Arrange
            Peticion peticion = Nueva();
            _ = peticion.TryMarcarEjecutando();
            _ = peticion.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);

            // Act & Assert
            _ = peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, null).Should().BeFalse();
            _ = peticion.PublicarFinalReservado().Should().BeFalse();
            _ = (peticion.Estado, peticion.CodigoSalida).Should().Be((EstadoPeticionEnum.Completado, 0));
        }
    }
}

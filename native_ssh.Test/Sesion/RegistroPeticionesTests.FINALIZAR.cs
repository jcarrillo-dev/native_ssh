using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion
{
    // La poda solo corría al registrar una petición. Tras una ráfaga de más de
    // MaxPeticionesRetenidas peticiones en vuelo que terminan sin que llegue ninguna nueva, quedaban todas retenidas con sus
    // búferes. Ahora también se poda cuando una termina; las que quedan (las más recientes) se siguen leyendo con ssh_output.
    public partial class RegistroPeticionesTests
    {
        [Fact]
        public async Task RafagaQueTerminaSinPeticionesNuevas_SePodaAlFinalizar()
        {
            // Arrange
            RegistroPeticiones registro = new(new OpcionesNativeSsh { MaxPeticionesRetenidas = 4 }, _reloj);
            List<Peticion> peticiones = [];
            for (int i = 0; i < 10; i++)
            {
                Peticion peticion = Nueva();
                registro.Registrar(peticion);
                peticion.Salida.Escribir([1, 2, 3]);
                peticiones.Add(peticion);
                _reloj.Avanzar(TimeSpan.FromSeconds(1));
            }

            // Act
            foreach (Peticion peticion in peticiones)
            {
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);
                _reloj.Avanzar(TimeSpan.FromSeconds(1));
            }

            await EsperasPrueba.EsperarHastaAsync(() => registro.Cantidad <= 4, TimeSpan.FromSeconds(5));

            // Assert
            _ = registro.Cantidad.Should().Be(4);
            foreach (Peticion retenida in peticiones.GetRange(6, 4))
                _ = registro.Buscar(retenida.IdTexto).Should().BeSameAs(retenida, "las más recientes se siguen leyendo");
            _ = peticiones[0].Salida.Leer(0, new byte[10]).HasDatosDescartados.Should().BeTrue("la salida de las quitadas se libera");
        }
    }
}

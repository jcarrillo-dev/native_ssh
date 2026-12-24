using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Test.Configuracion;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Buffers
{
    // Los secretos de una sesión que se cerró a mitad de una llamada (su cierre no la esperó más) ya no se pueden buscar: cada camino que
    // tapa un texto suelto da la marca sola, nunca el texto. Y un secreto que solo queda entero en el texto ya limpio.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class TapadoConLaSesionLiberadaTests
    {
        private const string Secreto = "Lib3radoKq9Zx";
        private const string Linea = "permiso denegado: " + Secreto + "=/x";

        private static SecretosSesion ConSecreto(string secreto)
        {
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(secreto));
            return sesion;
        }

        [Fact]
        public void TextoSuelto_ConLaSesionLiberada_SaleComoLaMarca()
        {
            // Arrange
            SecretosSesion sesion = ConSecreto(Secreto);
            sesion.Liberar();
            byte[] datos = Encoding.UTF8.GetBytes(Linea);

            // Act
            string entero = TapadoSecretos.ATexto(datos, [sesion], out int tapados);
            string cortado = TapadoSecretos.ATextoSinTrozo(datos, datos.Length - 3, isFinalIncompleto: false, sesion);
            string campo = FiltroTapado.TaparTrozo(Linea, 0, Linea.IndexOf('=', StringComparison.Ordinal), sesion);

            // Assert
            _ = (entero, tapados).Should().Be((TapadoSecretos.Marca, 1));
            _ = cortado.Should().Be(TapadoSecretos.Marca);
            _ = campo.Should().Be(TapadoSecretos.Marca);
        }

        // Un secreto de varias líneas que solo queda entero al quitar lo que un retorno de carro sobrescribe.
        [Fact]
        public void SecretoDeVariasLineas_QueJuntaUnRetornoDeCarro_SaleTapado()
        {
            // Arrange
            SecretosSesion sesion = ConSecreto("clave-uno\nclave-dos");
            try
            {
                // Act
                string texto = ConversorTexto.ATextoTapado(Encoding.UTF8.GetBytes("clave-uno\nprogreso 50%\rclave-dos\nfin\n"), sesion, isComoTerminal: true);

                // Assert
                _ = texto.Should().Be($"{TapadoSecretos.Marca}\nfin\n");
            }
            finally
            {
                sesion.Liberar();
            }
        }
    }
}

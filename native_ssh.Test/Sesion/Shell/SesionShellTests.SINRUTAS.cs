using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    // El error de la apertura cuando la medida de las rutas no vale (DescribirSinRutas) cita el motivo tal como lo compuso
    // RutasShell, que ya acotó y escapó lo que midió el shell: no lo vuelve a sanear. Antes lo recortaba ya escapado, se
    // llevaba la comilla de cierre de la cita y podía partir un \uXXXX por la mitad.
    public partial class SesionShellTests
    {
        [Fact]
        public async Task SinRutas_SttyGLargoConSeparadores_LaCitaSaleEnteraConSuCierre()
        {
            // Arrange: un 'stty -g' de 600 caracteres con separadores de línea repartidos (escapados ocupan 6 caracteres cada uno). Con
            // dígitos: una letra repetida la tapa un secreto hecho solo de ella que tenga registrado otra prueba a la vez
            // (PaginadorSecretosFuzzTests, de solo mayúsculas).
            string sttyG = string.Concat(Enumerable.Repeat("123456789\u2028", 60));
            FabricaFalsa fabrica = new(Guion) { SttyGMedido = sttyG };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain("no las encontró ('stty -g' no dio el estado del terminal ('123456789\\u2028").And.Contain("…')). Vuelve a intentarlo");
                _ = peticion.Aviso.Should().NotContain("\u2028");
                _ = peticion.Aviso.Should().NotMatchRegex(@"\\u[0-9A-Fa-f]{0,3}(?![0-9A-Fa-f])", "ningún escape partido");
            }
        }

        // Lo que midió el shell lleva un secreto de la sesión (un perfil que lo deja en el terminal): la cita lo tapa con los
        // secretos de la sesión del shell antes de escaparlo, sin el contexto de ninguna llamada.
        [Fact]
        public async Task SinRutas_SttyGConUnSecretoDeLaSesion_LaCitaLoTapaSinElContexto()
        {
            // Arrange
            const string Secreto = "Qx7v\"Wz\u2028n-k9";
            FabricaFalsa fabrica = new(Guion) { SttyGMedido = "ruido " + Secreto + " fin" };
            await using SesionShell sesion = Crear(fabrica);
            _ = sesion.Secretos.Registrar(System.Text.Encoding.UTF8.GetBytes(Secreto));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain("('ruido " + NativeSsh.Buffers.TapadoSecretos.Marca + " fin')");
                _ = peticion.Aviso.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        [Fact]
        public async Task SinRutas_BashEnUnaRutaLarga_ElErrorDiceLaLongitud()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { BashMedido = "/" + new string('b', 599) };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = peticion.Aviso.Should().Contain("600 caracteres").And.NotContain("de caracteres seguros");
        }
    }
}

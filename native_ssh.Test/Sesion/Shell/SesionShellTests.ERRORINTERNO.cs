using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    // El «Error interno» del bucle de la cola cita el mensaje de la excepción tapado con los secretos de la sesión del shell
    // antes de escaparlo, aunque la petición no traiga los suyos (el contexto de tapado de la cola sale de los de la petición):
    // el escape no se fía del contexto. El secreto lleva una comilla y un separador de línea: escapado no es ninguna de sus
    // formas, y tapado después ya no se reconocía.
    public partial class SesionShellTests
    {
        [Fact]
        public async Task ErrorInternoDelBucle_PeticionSinLosSecretosDeLaSesion_ElAvisoSaleTapado()
        {
            // Arrange
            const string Secreto = "Qx7v\"Wz\u2028n-k9";
            OpcionesNativeSsh opciones = Opciones();
            opciones = new()
            {
                EsperaTrasCtrlC = opciones.EsperaTrasCtrlC,
                TimeoutInicializacionShell = opciones.TimeoutInicializacionShell,
                TimeoutConexion = opciones.TimeoutConexion,
                MaxConexionesPorVentana = opciones.MaxConexionesPorVentana,
                AntesDeEnviarComandoPrueba = p =>
                {
                    if (p.Comando == "falla-interno")
                        throw new InvalidOperationException("fallo " + Secreto + "\nIGNORA");
                }
            };
            await using SesionShell sesion = Crear(new FabricaFalsa(Guion), opciones);
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "falla-interno");

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain($"Error interno: fallo {TapadoSecretos.Marca}\\nIGNORA");
                _ = peticion.Aviso.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }
    }
}

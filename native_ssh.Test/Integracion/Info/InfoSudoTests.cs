using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Integracion.Info
{
    // Lo que ssh_info dice de sudo es lo que encontrará sudo=true: lo busca en las mismas rutas que el shell al abrirse (las
    // candidatas de la sesión; en las pruebas, las de ProgramasPrueba, un stub), no en el PATH. Contra el sshd local, cuyo
    // PATH lleva el sudo del sistema: ssh_info solo mira si las candidatas existen y son ejecutables, nunca ejecuta sudo
    // (ni el stub ni el del sistema).
    [Collection(ColeccionSshd.Nombre)]
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class InfoSudoTests(SshdLocal sshd)
    {
        private async Task<string> InfoEscrituraAsync(ProgramasPrueba programas)
        {
            OpcionesNativeSsh opciones = sshd.Opciones() with { ProgramasPrueba = programas };
            await using GestorSesiones gestor = new(sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return await new HerramientasSsh(gestor, opciones).InformarHerramientaAsync(sshd.Destino.Clave, herramienta: "ssh_write_file");
        }

        [Fact]
        public async Task Info_SudoEnLasCandidatasDeLaSesion_DiceEsaRuta()
        {
            // Arrange
            string directorio = ArnesProgramas.NuevoDirectorio();
            string stub = Path.Combine(directorio, "sudo");

            // Act
            string info = await InfoEscrituraAsync(ArnesProgramas.Para(directorio));

            // Assert
            _ = info.Should().Contain($"sudo en '{stub}' (la ruta que usa sudo=true; no se sondea si tienes permiso)").And.NotContain("sudo en el PATH").And.NotContain("sudo no está en el PATH");
            _ = File.ReadAllText(stub).Should().Be(ArnesProgramas.SudoNoSimulado, "el stub sigue siendo el que falla: solo se miró");
        }

        [Fact]
        public async Task Info_SinSudoEnLasCandidatasDeLaSesion_DiceQueSudoTrueNoLoEncuentraAunqueElPathLoTenga()
        {
            // Arrange
            string directorio = Directory.CreateDirectory(Path.Combine(ArnesProgramas.Raiz, Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                // Act
                string info = await InfoEscrituraAsync(new ProgramasPrueba([Path.Combine(directorio, "sudo")]));

                // Assert
                _ = info.Should().Contain($"sudo no está en ninguna de las rutas en que lo busca sudo=true ({directorio}): sudo=true falla sin ejecutar nada").And.NotContain("sudo en el PATH").And.NotContain("sudo no está en el PATH");
            }
            finally
            {
                Directory.Delete(directorio);
            }
        }
    }
}

using System.Linq;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Lo que se comprueba del directorio de trabajo y lo que se usa son el mismo: la instantánea se toma justo después de
    // esperar a los ssh_set_cwd en curso, sin ninguna espera en medio, y de ella salen la comprobación de que existe (un canal
    // exec que entra en él) y la ruta resuelta. Si otra llamada lo cambia mientras corre esa comprobación, la llamada sigue en
    // el que comprobó.
    public sealed partial class SoloLecturaConexionTests
    {
        // La comprobación del directorio (un canal exec que solo entra en él) cambia el directorio de la sesión al llegar.
        private Func<string, RespuestaFalsa?> CambiarDirectorioAlComprobar(SesionShell sesion, List<string> comprobaciones) => comando =>
        {
            if (!comando.Contains("command true", StringComparison.Ordinal))
                return null;

            comprobaciones.Add(comando);
            sesion.FijarDirectorio("/proyecto/b");
            return new RespuestaFalsa(string.Empty, 0);
        };

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task BajadaRelativa_SetCwdDuranteLaComprobacionDelDirectorio_BajaDelComprobado()
        {
            // Arrange
            HerramientasSsh herramientas = await CrearConEsperaAntesDeAtarAsync();
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            List<string> comprobaciones = [];
            _guionExtra = CambiarDirectorioAlComprobar(_gestor!.ListarSesiones().Single(), comprobaciones);

            // Act
            _ = await herramientas.BajarArchivoAsync("web", "rel.txt", "copia.txt", overwrite: true, esperarSegundos: 0);

            // Assert: la bajada termina bien, sea cual sea el orden entre la respuesta inmediata y su final (el guion responde
            // también a su script de comprobación); si fallara, ganaba o no a la respuesta según la carga.
            Peticion bajada = _gestor.ListarPeticiones().Single(p => p.Herramienta == "ssh_download_file");
            await bajada.Finalizacion.WaitAsync(Limite);
            _ = comprobaciones.Should().ContainSingle().Which.Should().Contain("export __NS_CWD='/proyecto/a'");
            _ = bajada.Transferencia!.Origen.Should().Be("/proyecto/a/rel.txt");
            _ = bajada.Estado.Should().Be(EstadoPeticionEnum.Completado, bajada.Transferencia.Resultado);
        }

        [Fact]
        public async Task EscrituraVolcadaRelativa_SetCwdDuranteLaComprobacionDelDirectorio_ColocaEnElComprobado()
        {
            // Arrange
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            List<string> comprobaciones = [];
            _guionExtra = CambiarDirectorioAlComprobar(_gestor!.ListarSesiones().Single(), comprobaciones);
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            _ = await herramientas.EscribirArchivoAsync("web", "rel.txt", volcado.Marca, overwrite: true, contexto: contexto);

            // Assert
            string[] comandos = [.. _fabrica.Ultima!.Comandos];
            int colocacion = Array.FindIndex(comandos, c => ConexionFalsa.IsPrimerArgumento(c, "/proyecto/a/rel.txt"));
            _ = comprobaciones.Should().ContainSingle().Which.Should().Contain("export __NS_CWD='/proyecto/a'");
            _ = colocacion.Should().BePositive("la colocación va al directorio comprobado");
            _ = comandos.Single(c => c.Contains(AgujaPrepararSubida, StringComparison.Ordinal)).Should().NotContain("/proyecto/b", "la preparación exige el directorio comprobado, no el que llegó durante la comprobación");
        }
    }
}

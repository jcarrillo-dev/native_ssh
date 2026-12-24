using FluentAssertions;
using NativeSsh.Comun;

namespace NativeSsh.Test.Sesion.Falsos
{
    // El bash falso no publica a medias lo que cuenta: cuando sube un recuento que las pruebas esperan (ShellsAbiertos,
    // Conexiones), lo contado ya está en su sitio (CanalActual, Ultima). Si no, una prueba que espera al recuento y después lee
    // el objeto lo lee vacío o el anterior: SesionShellTests.Reset_ConLaAperturaDeUnComandoCortadoYaTerminada_… salió roja así,
    // con un NullReferenceException. El gancho corre justo al contar, en la ventana que esas pruebas podían pisar.
    public sealed class FabricaFalsaTests
    {
        private static DestinoSsh Destino()
        {
            _ = DestinoSsh.TryParse("ana@servidor", "ana", out DestinoSsh destino);
            return destino;
        }

        [Fact]
        public async Task AbrirShell_AlContarlo_YaEsElCanalActual()
        {
            // Arrange
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("x\n"));
            using ConexionFalsa conexion = (ConexionFalsa)await fabrica.ConectarAsync(Destino(), CancellationToken.None);
            List<(int Shells, CanalFalso? Canal)> alContar = [];
            conexion.AlContarShell = () => alContar.Add((conexion.ShellsAbiertos, conexion.CanalActual));

            // Act
            using CanalFalso primero = (CanalFalso)conexion.AbrirShell(isSinPerfil: false);
            using CanalFalso segundo = (CanalFalso)conexion.AbrirShell(isSinPerfil: false);

            // Assert
            _ = alContar.Should().Equal((1, primero), (2, segundo));
        }

        [Fact]
        public async Task ConectarAsync_AlContarla_YaEsLaUltima()
        {
            // Arrange
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("x\n"));
            List<(int Conexiones, ConexionFalsa? Ultima)> alContar = [];
            fabrica.AlContarConexion = () => alContar.Add((fabrica.Conexiones, fabrica.Ultima));

            // Act
            using ConexionFalsa primera = (ConexionFalsa)await fabrica.ConectarAsync(Destino(), CancellationToken.None);
            using ConexionFalsa segunda = (ConexionFalsa)await fabrica.ConectarAsync(Destino(), CancellationToken.None);

            // Assert
            _ = alContar.Should().Equal((1, primera), (2, segunda));
        }
    }
}

using FluentAssertions;

namespace NativeSsh.Test.Utilidades
{
    // El otro grupo de RequisitoEnum.OtroGrupo sale de /proc/self/status y /proc/self/gid_map: el gid real o uno de los
    // suplementarios que no es el uid, y solo si está mapeado en el espacio de nombres de usuario. En uno sin los grupos del
    // anfitrión, 'Groups:' los da como el de desbordamiento (65534), al que no se puede dar un fichero (chgrp: EINVAL).
    public sealed class RequisitosPruebaTests
    {
        [Theory]
        [InlineData("1000 1000 1000 1000", "1000 998 10", "0 0 4294967295", "998")]
        [InlineData("1000 1000 1000 1000", "65534 65534 1000", "1000 1000 1", null)]
        [InlineData("1000 1000 1000 1000", "", "0 0 4294967295", null)]
        [InlineData("100 100 100 100", "", "0 0 4294967295", "100")]
        [InlineData("1000 1000 1000 1000", "65534 1000 1001", "1000 1000 2", "1001")]
        [InlineData("1000 1000 1000 1000", "65534 1000", "0 0 1\n1000 1000 1", null)]
        public void ElegirOtroGrupo_SoloUnoMapeadoQueNoEsElUid(string gid, string grupos, string gidMap, string? esperado)
        {
            // Arrange
            string[] status = ["Name:\tdotnet", "Uid:\t1000\t1000\t1000\t1000", $"Gid:\t{gid.Replace(' ', '\t')}", $"Groups:\t{grupos}"];

            // Act
            string? grupo = RequisitosPrueba.ElegirOtroGrupo(status, gidMap.Split('\n'));

            // Assert
            _ = grupo.Should().Be(esperado);
        }
    }
}

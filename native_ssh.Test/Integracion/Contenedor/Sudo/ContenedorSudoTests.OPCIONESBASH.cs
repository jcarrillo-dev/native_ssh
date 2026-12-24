using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Las opciones con que queda el shell de la sesión recién abierto, en el bash de cada distribución (4.2 a 5.3): las de un bash
    // interactivo normal con el mismo entorno, salvo las que la apertura apaga a propósito (OpcionesShellTests, con el bash de
    // esta máquina). 'inherit_errexit' existe desde bash 4.4: en CentOS 7, 'shopt -u inherit_errexit' falla siempre, y con
    // 'errexit' heredada un fallo en esa línea cerraría el shell.
    public sealed partial class ContenedorSudoTests
    {
        public static TheoryData<string, string> OpcionesPorDistro()
        {
            TheoryData<string, string> datos = [];
            foreach (string distro in new[] { ContenedorSudo.Debian, ContenedorSudo.Alpine, ContenedorSudo.CentOs, ContenedorSudo.Ubi, Rocky8, Ubuntu2004, CentOs7 })
                foreach (string perfil in new[] { ":", "set -eu; export SHELLOPTS", "shopt -s shift_verbose; export BASHOPTS", "shopt -s inherit_errexit 2>/dev/null; export BASHOPTS", "export POSIXLY_CORRECT=y" })
                    datos.Add(distro, perfil);
            return datos;
        }

        [TheoryContenedor]
        [MemberData(nameof(OpcionesPorDistro))]
        public async Task ShellRecienAbierto_TieneLasOpcionesDeUnBashNormal(string distro, string perfil)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            await ConPerfilAsync(entorno, OpcionesBash.Perfil(perfil), async () =>
            {
                HerramientasSsh h = entorno.Herramientas();

                // Act
                ResultadoComando sesion = await h.EjecutarAsync(entorno.Destino, OpcionesBash.Orden, 30, 30).ComoComando();
                string normal = entorno.Servidor.ComoUsuario("cat -- \"$1\" && rm -f -- \"$1\"", OpcionesBash.Archivo);

                // Assert
                salida.WriteLine($"{distro}, {perfil}\n{sesion.Estado} {sesion.Aviso}\nnormal:\n{normal}\nsesión:\n{sesion.Salida}");
                _ = sesion.Estado.Should().Be(EstadoPeticionEnum.Completado, sesion.Aviso);
                _ = OpcionesBash.Cambiadas(normal, sesion.Salida).Should().Equal(OpcionesBash.ApagadasAProposito(normal)).And.Contain(["history", "monitor"]);
            });
        }
    }
}

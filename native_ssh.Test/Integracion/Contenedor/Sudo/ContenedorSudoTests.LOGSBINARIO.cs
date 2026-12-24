using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Con filtro, una línea con un NUL o con bytes que no son UTF-8 hacía que el GNU grep de
    // las distribuciones reales dijera «binary file matches» y callara las líneas que casan. Con grep -a salen todas, y la
    // respuesta avisa del UTF-8 inválido y de los NUL (el grep de busybox corta la línea en el NUL, pero la da).
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Logs_Pm2_FiltroConLineaBinaria_NoCallaLineas(string distro)
        {
            await using Entorno entorno = Preparar(distro);
            string app = $"rv{Guid.NewGuid():N}"[..12];
            string entornoExec = entorno.Servidor.ComoUsuario("echo \"LANG=${LANG-} LC_ALL=${LC_ALL-} $(locale 2>/dev/null | grep LC_CTYPE) grep=$(grep --version 2>&1 | head -1)\"");
            _ = entorno.Servidor.ComoUsuario("mkdir -p ~/.pm2/logs && printf 'ERROR uno\\nERROR dos \\377\\375 latin1\\nERROR tres\\n' > ~/.pm2/logs/\"$1\"-out.log && printf 'ERROR a\\nERROR b \\000 nul\\nERROR c\\n' > ~/.pm2/logs/\"$1\"-error.log", app);
            HerramientasSsh herramientas = entorno.Herramientas();
            try
            {
                string sinFiltro = await IntentoAsync(() => herramientas.LeerLogsAsync(entorno.Destino, "pm2", app));
                string conFiltro = await IntentoAsync(() => herramientas.LeerLogsAsync(entorno.Destino, "pm2", app, filtro: "ERROR"));
                salida.WriteLine($"[{distro}] entorno del canal: {entornoExec}");
                salida.WriteLine($"[{distro}] SIN FILTRO:\n{sinFiltro.Replace("\0", "\\0", StringComparison.Ordinal)}");
                salida.WriteLine($"[{distro}] CON FILTRO:\n{conFiltro.Replace("\0", "\\0", StringComparison.Ordinal)}");
                _ = conFiltro.Should().Contain("ERROR uno").And.Contain("ERROR dos").And.Contain("ERROR tres").And.Contain("ERROR a").And.Contain("ERROR b").And.Contain("ERROR c", "el filtro no debe callar las líneas que casan")
                    .And.Contain(HerramientasSsh.AvisoContenidoNoUtf8).And.NotContain("binary file matches");
                _ = distro == ContenedorSudo.Alpine
                    ? conFiltro.Should().Contain("El grep de este servidor es el de busybox: con filtro, una línea con un byte NUL sale cortada en él.")
                    : conFiltro.Should().Contain(HerramientasSsh.AvisoNulLogs);
            }
            finally
            {
                _ = entorno.Servidor.ComoUsuario("rm -f ~/.pm2/logs/\"$1\"-*.log", app);
            }
        }
    }
}

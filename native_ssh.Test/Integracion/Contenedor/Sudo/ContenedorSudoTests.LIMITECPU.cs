using System.Linq;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // El límite de CPU de los guiones que van por el shell, con sudo de verdad (que corre el guion como root) y sin él, con los
    // bash de Debian, CentOS 7 (4.2) y Alpine.
    public sealed partial class ContenedorSudoTests
    {
        // Un 'mktemp' delante del de verdad que anota su límite de CPU: en /usr/local/bin, el primero del PATH del usuario y del
        // secure_path de Debian y de Alpine, y en /usr/sbin, el primero del de CentOS 7 (/sbin, un enlace a él).
        private static void PonerMktempQueAnota(Entorno entorno, string registro) =>
            _ = entorno.Root("""
                real=$(command -v mktemp) || exit 3
                for d in /usr/local/bin /usr/sbin; do
                  printf '#!/bin/sh\n%s\nexec %s "$@"\n' "$1" "$real" > "$d/mktemp" && chmod 755 "$d/mktemp" || exit 3
                done
                : > "$2" && chmod 666 "$2"
                """, GuionesPorElShell.AnotarLimite(registro), registro);

        // previo: el límite, en segundos, que un comando anterior deja en el shell de la sesión (0, ninguno). Solo el blando: el
        // duro no lo puede subir nadie en un contenedor sin root de verdad, y así el guion, que con sudo es de root, sí podría.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, false, 0)]
        [InlineData(ContenedorSudo.Debian, true, 0)]
        [InlineData(ContenedorSudo.Debian, true, 100)]
        [InlineData(CentOs7, false, 0)]
        [InlineData(CentOs7, true, 0)]
        [InlineData(CentOs7, true, 100)]
        [InlineData(ContenedorSudo.Alpine, false, 0)]
        [InlineData(ContenedorSudo.Alpine, true, 0)]
        [InlineData(ContenedorSudo.Alpine, true, 100)]
        public async Task GuionPorElShell_TieneElLimiteDeCpuDelPlazoMayor(string distro, bool isSudo, int previo)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string registro = $"{entorno.DirectorioUsuario}/limites";
            PonerMktempQueAnota(entorno, registro);
            try
            {
                if (isSudo)
                    await entorno.AutenticarSudoAsync(herramientas);
                if (previo > 0)
                    _ = (await herramientas.EjecutarAsync(entorno.Destino, $"ulimit -S -t {previo}", esperarSegundos: 10).ComoComando()).CodigoSalida.Should().Be(0);

                // Act
                ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync(entorno.Destino, $"{(isSudo ? entorno.DirectorioRoot : entorno.DirectorioUsuario)}/nuevo.txt", "hola\n", sudo: isSudo);

                // Assert
                string[] vistos = entorno.Root("cat \"$1\"", registro).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                _ = vistos.Distinct().Should().Equal([previo > 0 ? $"{previo} 3600" : GuionesPorElShell.LimiteDelGuion], resultado.Mensaje);
            }
            finally
            {
                _ = entorno.Servidor.RootConCodigo("rm -f /usr/local/bin/mktemp /usr/sbin/mktemp");
            }
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, false)]
        [InlineData(ContenedorSudo.Debian, true)]
        [InlineData(CentOs7, false)]
        [InlineData(CentOs7, true)]
        [InlineData(ContenedorSudo.Alpine, false)]
        [InlineData(ContenedorSudo.Alpine, true)]
        public async Task ConUnLimiteDeCpuMasBajo_LasHerramientasRespondenLoMismo_YElShellConservaElSuyo(string distro, bool isSudo)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh herramientas, string bandeja) = HerramientasTransferencia(entorno);
            string directorio = isSudo ? entorno.DirectorioRoot : entorno.DirectorioUsuario;
            try
            {
                await File.WriteAllTextAsync(Path.Combine(bandeja, "send", GuionesPorElShell.NombreSubida), "subido\n");
                string original = await GuionesPorElShell.LimiteDelShellAsync(herramientas, entorno.Destino);
                if (isSudo)
                    await entorno.AutenticarSudoAsync(herramientas);
                (List<string> sinLimite, List<string> limitesSin) = await GuionesPorElShell.UsarAsync(herramientas, entorno.Destino, directorio, isSudo);
                _ = entorno.Root("rm -f \"$1/escrito.txt\" \"$1/subido.txt\"", directorio);
                _ = (await herramientas.EjecutarAsync(entorno.Destino, "ulimit -t 100", esperarSegundos: 10).ComoComando()).CodigoSalida.Should().Be(0);

                // Act
                (List<string> conLimite, List<string> limitesCon) = await GuionesPorElShell.UsarAsync(herramientas, entorno.Destino, directorio, isSudo);
                _ = herramientas.ReiniciarShell(entorno.Destino);
                string trasReiniciar = await GuionesPorElShell.LimiteDelShellAsync(herramientas, entorno.Destino);

                // Assert
                salida.WriteLine(string.Join('\n', sinLimite));
                _ = sinLimite.SkipLast(GuionesPorElShell.Errores).Should().NotContain(r => r.StartsWith("ERROR", StringComparison.Ordinal));
                _ = sinLimite.TakeLast(GuionesPorElShell.Errores).Should().OnlyContain(r => r.StartsWith("ERROR", StringComparison.Ordinal));
                _ = conLimite.Should().Equal(sinLimite);
                _ = limitesSin.Should().AllBe(original);
                _ = limitesCon.Should().AllBe("100 100");
                _ = trasReiniciar.Should().Be(original);
            }
            finally
            {
                Directory.Delete(bandeja, recursive: true);
            }
        }
    }
}

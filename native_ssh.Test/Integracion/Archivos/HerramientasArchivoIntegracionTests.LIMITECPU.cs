using System.Linq;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Archivos
{
    // El límite de CPU de los guiones que van por el shell (GestorSesiones.TimeoutMaximo): lo tiene el proceso del guion y nadie
    // más, y no se nota en nada de lo que responden las herramientas.
    public sealed partial class HerramientasArchivoIntegracionTests
    {
        // previo: el límite que un comando anterior deja en el shell de la sesión. Uno más bajo no se sube, aunque se pueda (solo
        // el blando, o con sudo): es de quien lo puso. Si es solo el blando, el duro se pone igual.
        [Theory]
        [InlineData("", false, "")]
        [InlineData("", true, "")]
        [InlineData("ulimit -t 100", false, "100 100")]
        [InlineData("ulimit -t 100", true, "100 100")]
        [InlineData("ulimit -S -t 100", false, "100 3600")]
        [InlineData("ulimit -S -t 100", true, "100 3600")]
        [InlineData("ulimit -t 7200", false, "")]
        public async Task GuionPorElShell_TieneElLimiteDeCpuDelPlazoMayor(string previo, bool isSudo, string esperado)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string registro = Path.Combine(_programas, ".limites");
            await SustituirComandoAsync(herramientas, "mktemp", $"{GuionesPorElShell.AnotarLimite(registro)}\nexec /usr/bin/mktemp \"$@\"");
            if (isSudo)
                await SimularSudoAsync(herramientas);
            _ = (await herramientas.EjecutarAsync(Destino, previo.Length == 0 ? ":" : previo, esperarSegundos: 10).ComoComando()).CodigoSalida.Should().Be(0);

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync(Destino, Ruta("nuevo.txt"), "hola\n", sudo: isSudo);

            // Assert
            _ = (await File.ReadAllTextAsync(Ruta("nuevo.txt"))).Should().Be("hola\n", resultado.Mensaje);
            string[] vistos = await File.ReadAllLinesAsync(registro);
            _ = vistos.Distinct().Should().Equal(esperado.Length == 0 ? GuionesPorElShell.LimiteDelGuion : esperado);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ConUnLimiteDeCpuMasBajo_LasHerramientasRespondenLoMismo_YElShellConservaElSuyo(bool isSudo)
        {
            // Arrange
            string bandeja = Path.Combine(Path.GetTempPath(), $"ns_limite_{Guid.NewGuid():N}");
            BandejaLocal.Crear(bandeja, Path.GetTempPath(), Environment.UserName).Asegurar();
            await File.WriteAllTextAsync(Path.Combine(bandeja, "send", GuionesPorElShell.NombreSubida), "subido\n");
            // Sin confinar, la subida que se corte se quedaría en el directorio de subidas de quien pasa las pruebas (GuardianSubidas).
            string parciales = Directory.CreateDirectory(Path.Combine(bandeja, "parciales")).FullName;
            HerramientasSsh herramientas = Herramientas(_sshd.Opciones() with { RutaBandeja = bandeja, PrefijoParciales = Path.Combine(parciales, "ns") });
            try
            {
                if (isSudo)
                    await SimularSudoAsync(herramientas);
                string original = await GuionesPorElShell.LimiteDelShellAsync(herramientas, Destino);
                (List<string> sinLimite, List<string> limitesSin) = await GuionesPorElShell.UsarAsync(herramientas, Destino, _directorio, isSudo);
                foreach (string archivo in Directory.GetFiles(_directorio))
                    File.Delete(archivo);
                _ = (await herramientas.EjecutarAsync(Destino, "ulimit -t 100", esperarSegundos: 10).ComoComando()).CodigoSalida.Should().Be(0);

                // Act
                (List<string> conLimite, List<string> limitesCon) = await GuionesPorElShell.UsarAsync(herramientas, Destino, _directorio, isSudo);
                _ = herramientas.ReiniciarShell(Destino);
                string trasReiniciar = await GuionesPorElShell.LimiteDelShellAsync(herramientas, Destino);

                // Assert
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

using System.Text;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    // La línea de fin del programa de los canales exec (con el nonce de la llamada y su código): el resultado solo vale si
    // stdout termina exactamente en ella. Algo detrás es lo que el shell de login escribió después de la orden (un 'trap …
    // EXIT', un trabajo en segundo plano): error con esa causa y «sin comprobar» para quien tenga un efecto. Sin ella, la
    // salida no llegó entera: error, salvo con un código de señal (128+n), que dicen quienes leen.
    public partial class SesionShellTests
    {
        [Fact]
        public async Task CanalExec_ConAlgoDetrasDeLaMarcaDeFin_ErrorQueNombraLaCausa()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\ndespues", StringComparison.Ordinal) ? new("hola", 0, IsSalidaDespues: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("despues", TimeSpan.FromSeconds(10), CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("escribe en la salida después de la orden").And.NotContain("adios").And.NotContain("__NS_");
            _ = SesionShell.IsResultadoSinComprobar(error).Should().BeTrue();
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task CanalExec_SinMarcaDeFin_ErrorQueNombraLaCausa(int codigo)
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nsin-fin", StringComparison.Ordinal) ? new("hola", codigo, IsSinMarcaFin: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("sin-fin", TimeSpan.FromSeconds(10), CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("no termina en su marca de fin").And.NotContain("__NS_");
            _ = SesionShell.IsResultadoSinComprobar(error).Should().BeTrue();
        }

        [Fact]
        public async Task CanalExec_SinMarcaDeFinConCodigoDeSenal_LoDiceQuienLee()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nmatado", StringComparison.Ordinal) ? new("parcial", 137, IsSinMarcaFin: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            ResultadoCanalExec resultado = await sesion.EjecutarExecAsync("matado", TimeSpan.FromSeconds(10), CancellationToken.None);

            // Assert
            _ = (resultado.CodigoSalida, Encoding.UTF8.GetString(resultado.Salida.Span)).Should().Be((137, "parcial"));
        }

        // Algo por stderr detrás de la línea de fin de stderr (un 'trap' del shell de login que escribe en stderr): tampoco es
        // un error del script.
        [Fact]
        public async Task CanalExec_ConAlgoDetrasDeLaMarcaDeFinDeErrores_ErrorQueNombraLaCausa()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nerr-despues", StringComparison.Ordinal) ? new("hola", 1, IsErroresDespues: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("err-despues", TimeSpan.FromSeconds(10), CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("escribe en la salida después de la orden").And.NotContain("adios");
        }

        // La marca de stderr de la llamada en stdout es error aunque también llegue por stderr (un 'tee' a las dos).
        [Fact]
        public async Task CanalExec_ConLaMarcaDeStderrTambienEnStdout_ErrorDeMezcla()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nmezcla", StringComparison.Ordinal) ? new("hola", 0, IsMarcaErroresEnSalida: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("mezcla", TimeSpan.FromSeconds(10), CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("mezcla los errores").And.NotContain("__NS_");
            _ = SesionShell.IsResultadoSinComprobar(error).Should().BeTrue();
        }

        // Otro proceso (un trabajo en segundo plano de ~/.bashrc) escribe en la salida MIENTRAS corre
        // la orden, entre las líneas de inicio y de fin: el nonce no lo distingue, pero los bytes no son los que contó el programa.
        // Antes, lo ajeno pasaba como salida del script (ssh_search daba coincidencias falsas con isError=false).
        [Fact]
        public async Task CanalExec_OtroProcesoEscribeMientrasCorreLaOrden_ErrorQueNombraLaCausa()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\ndurante", StringComparison.Ordinal) ? new("hola\nmundo", 0, IsEscritoDurante: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("durante", TimeSpan.FromSeconds(10), CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("Otro proceso escribe en la salida mientras corre la orden").And.NotContain("FALSO").And.NotContain("__NS_");
            _ = SesionShell.IsResultadoSinComprobar(error).Should().BeTrue();
        }

        // Sin recuento (el programa no pudo arrancar el contador, p. ej. por un 'ulimit -n' bajo en
        // el perfil), error que nombra también el límite de descriptores; nunca el resultado.
        [Fact]
        public async Task CanalExec_SinRecuento_ErrorQueNombraElLimiteDeDescriptores()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nsin-recuento", StringComparison.Ordinal) ? new("hola", 0, IsSinRecuento: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("sin-recuento", TimeSpan.FromSeconds(10), CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("no pudo contar").And.Contain("ulimit -n").And.NotContain("__NS_");
            _ = SesionShell.IsResultadoSinComprobar(error).Should().BeTrue();
        }

        // Con el plazo vencido (124) o un SIGKILL (137) el programa no espera el recuento; el código llega a quien lee, que da
        // el error del plazo o de la señal.
        [Theory]
        [InlineData(124)]
        [InlineData(137)]
        [InlineData(143)]
        public async Task CanalExec_SinRecuentoConCodigoDePlazo_ElCodigoLlegaAQuienLee(int codigo)
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nplazo", StringComparison.Ordinal) ? new("parcial", codigo, IsSinRecuento: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            ResultadoCanalExec resultado = await sesion.EjecutarExecAsync("plazo", TimeSpan.FromSeconds(10), CancellationToken.None);

            // Assert
            _ = resultado.CodigoSalida.Should().Be(codigo);
            _ = resultado.Salida.IsEmpty.Should().BeTrue("la salida no se comprobó");
        }

        [Fact]
        public async Task CanalExec_ConLaMarcaDeFin_ElCodigoEsElSuyoYNoEstaEnLaSalida()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nbien", StringComparison.Ordinal) ? new("hola", 7) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            ResultadoCanalExec resultado = await sesion.EjecutarExecAsync("bien", TimeSpan.FromSeconds(10), CancellationToken.None);

            // Assert
            _ = (resultado.CodigoSalida, Encoding.UTF8.GetString(resultado.Salida.Span)).Should().Be((7, "hola"));
        }
    }
}

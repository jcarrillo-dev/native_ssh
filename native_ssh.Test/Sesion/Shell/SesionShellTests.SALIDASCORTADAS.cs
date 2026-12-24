using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    // Un perfil que corta las salidas de los comandos sin terminal a sus primeros N bytes ('exec 2> >(head -c N >&2)', y también
    // stdout): lo que llega termina en un trozo de una línea del programa. Antes, ese trozo salía crudo en los errores (un error
    // real seguido de la línea de fin de stderr cortada; '_' y '__', que no se reconocían) y, con las dos salidas cortadas, la
    // causa era «el shell de login terminó antes» citando la marca.
    public partial class SesionShellTests
    {
        // El stderr del programa en estas pruebas: su línea de inicio (47 bytes), «Error: x\n» (9) y su línea de fin (48).
        private const int LargoInicioErrores = 47;
        private const int LargoErrorScript = 9;
        private const int LargoFinErrores = 48;

        [Fact]
        public async Task CanalExec_StderrCortadoEnCadaPosicion_SinTrozosDeMarcaYConLaCausaSiSePerdio()
        {
            // Arrange
            int total = LargoInicioErrores + LargoErrorScript + LargoFinErrores;
            List<string> fallos = [];
            for (int n = 1; n <= total; n++)
            {
                int corte = n;
                FabricaFalsa fabrica = new(c => c.EndsWith("\ncortado", StringComparison.Ordinal) ? new("hola\nError: x", 1, CorteErrores: corte) : Guion(c));
                await using SesionShell sesion = Crear(fabrica);

                // Act
                ResultadoCanalExec resultado = await sesion.EjecutarExecAsync("cortado", TimeSpan.FromSeconds(10), CancellationToken.None);

                // Assert: nunca un trozo de la marca en los errores; con el trozo quitado, el aviso de que stderr llegó cortado.
                string errores = System.Text.Encoding.UTF8.GetString(resultado.Errores.Span);
                bool isTrozo = n < LargoInicioErrores || (n > LargoInicioErrores + LargoErrorScript && n < total);
                string esperados = n <= LargoInicioErrores ? "" : n < LargoInicioErrores + LargoErrorScript ? "Error: x\n"[..(n - LargoInicioErrores)] : "Error: x\n";
                if (errores != esperados || resultado.IsErroresCortados != isTrozo || resultado.CodigoSalida != 1 || errores.Contains('_'))
                    fallos.Add($"N={n}: «{errores}» cortados={resultado.IsErroresCortados} código={resultado.CodigoSalida}");
            }

            // Assert
            _ = fallos.Should().BeEmpty();
        }

        [Fact]
        public async Task CanalExec_LasDosSalidasCortadas_ElPerfilLasCortaNuncaTerminoAntes()
        {
            // Arrange: con menos de 43 bytes de stdout no llega su línea de inicio entera, y con menos de 47 de stderr, tampoco la de
            // stderr; con N=0 no llega nada (eso sí puede ser un shell que terminó antes).
            List<string> fallos = [];
            for (int n = 1; n < 43; n++)
            {
                int corte = n;
                FabricaFalsa fabrica = new(c => c.EndsWith("\nambas", StringComparison.Ordinal) ? new("hola", 141, CorteErrores: corte, CorteSalida: corte) : Guion(c));
                await using SesionShell sesion = Crear(fabrica);

                // Act
                Exception? error = await Record.ExceptionAsync(() => sesion.EjecutarExecAsync("ambas", TimeSpan.FromSeconds(10), CancellationToken.None));

                // Assert
                if (error is not NativeSshException { Message: var mensaje } || !mensaje.Contains("corta su salida y sus errores") || mensaje.Contains("terminó antes") || mensaje.Contains("__NS_") || mensaje.Contains("«_") || !SesionShell.IsResultadoSinComprobar(error))
                    fallos.Add($"N={n}: {error?.Message}");
            }

            // Assert
            _ = fallos.Should().BeEmpty();
        }

        // Un error del script que termina en '_' no es un trozo de la marca: un trozo sin el nonce solo cuenta al principio de una
        // línea.
        [Fact]
        public async Task CanalExec_ErrorQueTerminaEnGuionBajo_SeConserva()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.EndsWith("\nguion", StringComparison.Ordinal) ? new("hola\nError: falta x_", 1, CorteErrores: LargoInicioErrores + 15) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            ResultadoCanalExec resultado = await sesion.EjecutarExecAsync("guion", TimeSpan.FromSeconds(10), CancellationToken.None);

            // Assert
            _ = System.Text.Encoding.UTF8.GetString(resultado.Errores.Span).Should().Be("Error: falta x_");
            _ = resultado.IsErroresCortados.Should().BeFalse();
        }
    }
}

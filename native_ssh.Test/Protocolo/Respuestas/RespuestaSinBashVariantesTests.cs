using FluentAssertions;
using NativeSsh.Protocolo.Respuestas;

namespace NativeSsh.Test.Protocolo.Respuestas
{
    // Variantes de env y timeout cuando falta bash en el servidor: BuscarLinea extrae la línea limpia y Describir construye el
    // diagnóstico completo nombrando al programa lanzador en las formas reconocidas por PatronLanzadoPor, que son también las
    // de busybox ("can't execute 'bash'") y las que no llevan comillas.
    public sealed class RespuestaSinBashVariantesTests
    {
        [Theory]
        [InlineData("env: ‘bash’: No such file or directory", true, "el env con que native_ssh lanza bash desde el shell de login respondió: «env: ‘bash’: No such file or directory»")]
        [InlineData("env: 'bash': No such file or directory", true, "el env con que native_ssh lanza bash desde el shell de login respondió: «env: 'bash': No such file or directory»")]
        [InlineData("env: can't execute 'bash': No such file or directory", true, "el env con que native_ssh lanza bash desde el shell de login respondió: «env: can't execute 'bash': No such file or directory»")]
        [InlineData("timeout: failed to run command 'bash': No such file or directory", false, "el timeout con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «timeout: failed to run command 'bash': No such file or directory»")]
        [InlineData("timeout: failed to run command ‘bash’: No such file or directory", false, "el timeout con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «timeout: failed to run command ‘bash’: No such file or directory»")]
        public void BuscarLineaYDescribir_FormasReconocidasDeEnvYTimeout_AtribuyenAlProgramaLanzador(string stderrCrudo, bool isLogin, string fragmentoEsperado)
        {
            // Act
            string? linea = RespuestaSinBash.BuscarLinea($"ruido previo\r\n{stderrCrudo}\r\n");
            string mensaje = RespuestaSinBash.Describir("ana@servidor:22", linea ?? string.Empty, isLogin);

            // Assert
            _ = linea.Should().Be(stderrCrudo);
            _ = RespuestaSinBash.IsMensajeSinBash(mensaje).Should().BeTrue();
            _ = mensaje.Should().StartWith("El servidor ana@servidor:22 no tiene bash (").And.Contain(fragmentoEsperado).And.EndWith("No se ejecutó nada.");
        }

        [Theory]
        [InlineData("timeout: can't execute 'bash': No such file or directory", false, "el timeout con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «timeout: can't execute 'bash': No such file or directory»")]
        [InlineData("timeout: bash: No such file or directory", false, "el timeout con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «timeout: bash: No such file or directory»")]
        [InlineData("env: bash: No such file or directory", true, "el env con que native_ssh lanza bash desde el shell de login respondió: «env: bash: No such file or directory»")]
        public void BuscarLineaYDescribir_FormasBusyBoxTimeoutYSinComillas_ExtraenLineaYDescribenFaltaDeBash(string stderrCrudo, bool isLogin, string fragmentoEsperado)
        {
            // Act
            string? linea = RespuestaSinBash.BuscarLinea($"ruido previo\r\n{stderrCrudo}\r\n");
            string mensaje = RespuestaSinBash.Describir("ana@servidor:22", linea ?? string.Empty, isLogin);

            // Assert
            _ = linea.Should().Be(stderrCrudo);
            _ = RespuestaSinBash.IsMensajeSinBash(mensaje).Should().BeTrue();
            _ = mensaje.Should().StartWith("El servidor ana@servidor:22 no tiene bash (").And.Contain(fragmentoEsperado).And.EndWith("No se ejecutó nada.");
        }
    }
}

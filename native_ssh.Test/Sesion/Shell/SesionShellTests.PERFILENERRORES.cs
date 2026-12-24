using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion.Shell
{
    // Lo último que escribió el perfil del servidor, citado en un error. El de un canal exec cuyo perfil sale antes de la orden
    // de native_ssh (DescribirShellSinPrograma) sale tapado, acotado y escapado, en ese orden: el tope cuenta los caracteres del
    // perfil, no los del escape. El de un login que no completa la inicialización (UltimasLineas, con RespuestaSinBash.Limpiar)
    // sale sin controles ni separadores de línea y de párrafo de Unicode, tapado antes de quitar los separadores: un secreto de
    // ssh_input puede llevarlos (no son controles), y quitados antes ya no se reconocería.
    public partial class SesionShellTests
    {
        // Con una comilla y un separador de línea: escapado o sin el separador, no es ninguna de sus formas.
        private const string SecretoPerfil = "Qx7v\"Wz\u2028n-k9";

        [Fact]
        public async Task CanalExecSinPrograma_LoUltimoDelPerfilConControlesYUnSecreto_SaleTapadoYEscapado()
        {
            // Arrange: el perfil escribe una última línea con el secreto, un retorno de carro, un separador de línea, una
            // secuencia ANSI y un C1, y sale antes de la orden.
            string errores = "aviso previo\nperfil " + SecretoPerfil + " x\rwarn: NativeSsh.FalsoCR[998]\u2028warn: NativeSsh.FalsoLS[996]\u001b[2K\u001b[1Gwarn: NativeSsh.FalsoESC[997]\u0085warn: NativeSsh.FalsoNEL[995]\n";
            FabricaFalsa fabrica = new(c => c.EndsWith("\nleer", StringComparison.Ordinal) ? new(string.Empty, 1, BytesErrores: Encoding.UTF8.GetBytes(errores), IsSinPrograma: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoPerfil));

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("leer", TimeSpan.FromSeconds(10), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            using (new AssertionScope())
            {
                _ = error.Message.Should().Contain("lo último que escribió en stderr: «perfil " + FiltroPrueba.Marca + " x\\rwarn: NativeSsh.FalsoCR[998]\\u2028warn: NativeSsh.FalsoLS[996]\\u001B[2K\\u001B[1Gwarn: NativeSsh.FalsoESC[997]\\u0085warn: NativeSsh.FalsoNEL[995]»");
                _ = error.Message.Should().NotContain("\r").And.NotContain("\u2028").And.NotContain("\u001b").And.NotContain("\u0085");
                _ = error.Message.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        // Una línea de más de 300 caracteres se acota antes de escapar: la secuencia que cae justo antes del corte sale entera y
        // escapada, y detrás van los caracteres que quedan hasta 300 del texto del perfil.
        [Fact]
        public async Task CanalExecSinPrograma_UnaLineaLargaConControlesJuntoAlCorte_SeAcotaAntesDeEscapar()
        {
            // Arrange: 290 'x', una secuencia ANSI de 4 caracteres y 20 'y' (314 en total).
            string linea = new string('x', 290) + "\u001b[2K" + new string('y', 20);
            FabricaFalsa fabrica = new(c => c.EndsWith("\nleer", StringComparison.Ordinal) ? new(string.Empty, 1, BytesErrores: Encoding.UTF8.GetBytes(linea + "\n"), IsSinPrograma: true) : Guion(c));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("leer", TimeSpan.FromSeconds(10), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("«" + new string('x', 290) + "\\u001B[2K" + new string('y', 6) + "…»").And.NotContain("\u001b");
        }

        // El login no completa la inicialización a su tiempo: lo último que escribió sale tapado y sin los separadores.
        [Fact]
        public async Task InicializacionQueNoTermina_LoUltimoQueEscribioConSeparadoresYUnSecreto_SaleTapadoYSinSeparadores()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion, login: LoginFalsoEnum.ComeInicializacion, retrasoLogin: TimeSpan.FromSeconds(5))
            {
                TextoLogin = "perfil " + SecretoPerfil + " fin\u2028warn: NativeSsh.FalsoLS[996] separador\u2029warn: NativeSsh.FalsoPS[994] párrafo\r\n"
            };
            await using SesionShell sesion = Crear(fabrica, Opciones(timeoutInicializacionSegundos: 1));
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoPerfil));
            Peticion peticion = Nueva("hola");
            peticion.UsarSecretosSesion(sesion.Secretos, isTaparEnLaSalida: false);

            // Act
            sesion.Encolar(peticion);
            await peticion.Finalizacion.WaitAsync(Limite);

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain("no completó la inicialización en 1 s").And.Contain("lo último que escribió: «")
                    .And.Contain("perfil " + FiltroPrueba.Marca + " finwarn: NativeSsh.FalsoLS[996] separadorwarn: NativeSsh.FalsoPS[994] párrafo»");
                _ = peticion.Aviso.Should().NotContain("\u2028").And.NotContain("\u2029").And.NotContain("Qx7v").And.NotContain("n-k9");
            }
        }
    }
}

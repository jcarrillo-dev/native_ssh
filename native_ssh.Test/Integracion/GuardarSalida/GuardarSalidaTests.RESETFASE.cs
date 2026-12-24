using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    // ssh_reset_shell y ssh_disconnect frente a un comando con guardarSalida que ya terminó: el reset no cambia el resultado de
    // un comando cuyo marcador final ya llegó (se queda con su código), y la respuesta no anuncia para leer un archivo que el
    // reset o ssh_disconnect mandaron borrar.
    public sealed partial class GuardarSalidaTests
    {
        // El aviso entero, con su paréntesis: dónde se sabe si el borrado no se pudo hacer (la respuesta de ssh_disconnect, que lo
        // reintenta y dice cuántas quedan; tras un reset, la del ssh_reset_shell siguiente, porque el reset no lee el resultado del suyo).
        private const string FraseBorradoTrasTerminar = "mandó borrarla después con las demás salidas guardadas de su shell (si no se pudo borrar, lo dice la respuesta de ssh_disconnect, o la del ssh_reset_shell siguiente si fue un reset)";

        // Lo que hace el bucle con el marcador final ya recibido, antes de leer la vista previa (AntesDeVistaPreviaPrueba): avisa
        // de que llegó ahí y espera a que la prueba lo suelte.
        private sealed class VistaPreviaRetenida
        {
            public TaskCompletionSource Llegada { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource Soltar { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Retener()
            {
                _ = Llegada.TrySetResult();
                return Soltar.Task;
            }
        }

        private HerramientasSsh Herramientas(Func<Peticion, Task> antesDeVistaPrevia)
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { PrefijoGuardado = Prefijo, AntesDeVistaPreviaPrueba = antesDeVistaPrevia };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        // El reset llega con el marcador final del comando ya recibido, mientras el bucle lee la vista previa: el comando
        // termina Completado con su código (7), no Cancelado con 130, y su aviso no dice que lea un archivo que el reset mandó
        // borrar.
        [Fact]
        public async Task ResetConElMarcadorFinalYaRecibido_TerminaCompletadoConSuCodigo()
        {
            VistaPreviaRetenida retenida = new();
            HerramientasSsh h = Herramientas(_ => retenida.Retener());
            for (int i = 0; i < 5; i++)
            {
                // Arrange
                retenida.Llegada = new(TaskCreationOptions.RunContinuationsAsynchronously);
                retenida.Soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
                ResultadoComando r = await GuardarAsync(h, $"printf 'hecho_{i}\\n'; (exit 7)", esperarSegundos: 0);

                // Act
                ResultadoAccion reinicio;
                try
                {
                    await retenida.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(60));
                    reinicio = h.ReiniciarShell(Destino);
                }
                finally
                {
                    _ = retenida.Soltar.TrySetResult();
                }

                ResultadoComando final = await h.LeerSalidaAsync(r.Id, esperarSegundos: 60).ComoComando();

                // Assert
                string visto = $"vuelta {i}: {final.Estado} codigo={final.CodigoSalida} aviso='{final.Aviso}' reinicio='{reinicio.Mensaje}'";
                salida.WriteLine(visto);
                _ = (final.Estado, final.CodigoSalida).Should().Be((EstadoPeticionEnum.Completado, 7), "el marcador final ya había llegado: el reset no cambia el resultado; " + visto);
                _ = final.Aviso.Should().NotContain("Léela", visto).And.Contain(FraseBorradoTrasTerminar, visto);
            }
        }

        // ssh_output de un comando con guardarSalida que terminó antes de un ssh_reset_shell o de ssh_disconnect: no anuncia el
        // archivo para leerlo («Léela por tramos…»), porque esos dos borran los archivos de guardarSalida de la sesión.
        [Theory]
        [InlineData("reset")]
        [InlineData("disconnect")]
        public async Task TerminadoAntesDelResetODeLaDesconexion_NoAnunciaElArchivoParaLeerlo(string modo)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando r = await EsperarFinAsync(h, await GuardarAsync(h, "printf 'uno\\ndos\\n'"));
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = r.Aviso.Should().Contain("Léela");

            // Act
            _ = modo == "reset" ? h.ReiniciarShell(Destino) : await h.DesconectarAsync(Destino);
            ResultadoComando despues = await h.LeerSalidaAsync(r.Id).ComoComando();

            // Assert
            _ = despues.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = despues.Aviso.Should().NotContain("Léela").And.Contain(FraseBorradoTrasTerminar);
        }
    }
}

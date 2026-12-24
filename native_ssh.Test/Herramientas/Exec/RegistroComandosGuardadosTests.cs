using System.Diagnostics.CodeAnalysis;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Exec;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Exec
{
    // ssh_exec con guardarSalida=true deja su comando en HerramientasSsh.SalidasGuardadas, recortado y saneado como en
    // ssh_status (sin saltos de línea y a 120 caracteres); sin guardarSalida, no.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed class RegistroComandosGuardadosTests : IAsyncLifetime
    {
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;

        public RegistroComandosGuardadosTests()
        {
            FabricaFalsa fabrica = new(comando => new RespuestaFalsa($"eco:{comando}\n"));
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            _gestor = new GestorSesiones(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => _gestor.DisposeAsync().AsTask();

        [Fact]
        public async Task ConGuardarSalida_RecuerdaElComandoRecortadoYSinSaltos()
        {
            // Arrange
            string largo = "echo uno\necho dos\r\n" + new string('x', 200);

            // Act
            ResultadoComando r = await _herramientas.EjecutarAsync("servidor", largo, esperarSegundos: 0, guardarSalida: true).ComoComando();

            // Assert
            _ = HerramientasSsh.SalidasGuardadas.TryBuscarGuardadoPrueba(r.Id, out ComandosGuardados.Recordado recordado).Should().BeTrue();
            _ = recordado.Destino.Should().Be("ana@servidor:22", "la clave del destino, la de ssh_status");
            _ = recordado.Comando.Should().HaveLength(120).And.StartWith("echo uno echo dos xxx").And.EndWith("…").And.NotContainAny("\n", "\r");
        }

        // Sin ninguna marca del envoltorio (el falso no da ninguna) no se sabe si el comando se ejecutó: la respuesta no afirma
        // que no, dice dónde estaría su salida y que ssh_reset_shell la borra.
        [Fact]
        public async Task ConGuardarSalidaSinNingunaMarca_NoAfirmaQueNoSeEjecuto()
        {
            // Act
            ResultadoComando r = await _herramientas.EjecutarAsync("servidor", "echo hola", esperarSegundos: 30, guardarSalida: true).ComoComando();

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = r.Aviso.Should().NotContain("NO se ejecutó").And.Contain("No se pudo confirmar").And.Contain($"/{r.Id}.out").And.Contain("ssh_reset_shell");
        }

        [Fact]
        public async Task SinGuardarSalida_NoLoRecuerda()
        {
            // Act
            ResultadoComando r = await _herramientas.EjecutarAsync("servidor", "echo hola", esperarSegundos: 0).ComoComando();

            // Assert
            _ = HerramientasSsh.SalidasGuardadas.TryBuscarGuardadoPrueba(r.Id, out _).Should().BeFalse();
        }

        [Fact]
        public void Tope_CubreUnaSesionLlenaDeSalidasGuardadas()
        {
            // Arrange
            OpcionesNativeSsh opciones = new();

            // Act
            int sesionLlena = opciones.MaxShellsConGuardado * NativeSsh.Protocolo.Salida.SalidaGuardada.MaxArchivosPorShell;

            // Assert
            _ = HerramientasSsh.SalidasGuardadas.Capacidad.Should().Be(HerramientasSsh.MaxComandosGuardados).And.BeGreaterThanOrEqualTo(sesionLlena);
        }
    }
}

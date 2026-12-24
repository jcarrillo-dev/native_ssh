using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.SetCwd
{
    // ssh_set_cwd interrumpido con un shell real: el error se construye con la petición ya terminada. Con el plazo vencido
    // en la cola, el estado que dice el error es el que queda en el registro (el de ssh_status); cancelada por el token
    // mientras el shell se abre (login de 3 s, SshdLocalLoginLento.ForceCommand), el error dice que el comando no llegó a
    // enviarse, porque cuando lo dice la petición ya terminó sin enviarlo.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed partial class SetCwdInterrumpidoTests : IAsyncLifetime
    {
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;
        private OpcionesNativeSsh? _opciones;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd?.Dispose();
            }
        }

        private HerramientasSsh Herramientas(string? forceCommand = null)
        {
            _sshd = new SshdPropio(string.Empty, forceCommand);
            _opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(_opciones), new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, _opciones);
        }

        private string Destino => _sshd!.Sshd.Destino.Clave;

        [Fact]
        public async Task PlazoVencidoEnLaCola_ElEstadoDelErrorEsElDelRegistro()
        {
            // Arrange: un comando que no termina ocupa el shell; la fijación espera detrás de él.
            HerramientasSsh h = Herramientas();
            ResultadoComando ocupado = await h.EjecutarAsync(Destino, "cat", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, ocupado.Id);
            HerramientasSsh rapida = new(_gestor!, _opciones!) { TimeoutForzado = TimeSpan.FromSeconds(1) };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => rapida.FijarDirectorioAsync(Destino, "/tmp"))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = await h.CancelarAsync(ocupado.Id);

            // Assert
            Match dicho = EstadoYPeticion().Match(error.Message);
            _ = dicho.Success.Should().BeTrue(error.Message);
            Peticion peticion = _gestor!.BuscarPeticion(dicho.Groups["id"].Value);
            _ = peticion.Estado.ToString().Should().Be(dicho.Groups["estado"].Value, $"el error dice un estado y ssh_status otro: {error.Message}");
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = error.Message.Should().Contain("El comando no llegó a enviarse al shell: el directorio de trabajo sigue siendo $HOME (~).");
        }

        [Fact]
        public async Task CanceladoPorElTokenMientrasElShellSeAbre_DiceQueNoSeEnvioConLaPeticionYaTerminada()
        {
            // Arrange: el primer comando abre el shell (3 s de login); ssh_reset_shell obliga a que la fijación vuelva a abrirlo.
            HerramientasSsh h = Herramientas(SshdLocalLoginLento.ForceCommand);
            ResultadoComando inicial = await h.EjecutarAsync(Destino, "true", esperarSegundos: 30).ComoComando();
            _ = inicial.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = h.ReiniciarShell(Destino);
            using CancellationTokenSource cancelacion = new();

            // Act: se cancela cuando la petición de la fijación ya salió de la cola y el shell se está abriendo.
            Task<ResultadoDirectorioTrabajo> fijacion = h.FijarDirectorioAsync(Destino, "/tmp", cancelacion.Token);
            Peticion? enCurso = null;
            await EsperasPrueba.EsperarHastaAsync(() => (enCurso = _gestor!.ListarPeticiones().FirstOrDefault(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Ejecutando)) is not null, EsperasPrueba.LimiteShell);
            await cancelacion.CancelAsync();
            Exception? error = await Record.ExceptionAsync(() => fijacion);
            bool isTerminadaAlResponder = enCurso!.IsFinalizada;
            bool isEnviada = enCurso.IsComandoEnviado;

            // Assert
            _ = isEnviada.Should().BeFalse("el comando no llegó al shell: se canceló mientras se abría");
            string mensaje = error.Should().BeAssignableTo<OperationCanceledException>().Which.Message;
            _ = mensaje.Should().Contain("El comando no llegó a enviarse al shell", "la petición terminó sin enviarse");
            _ = isTerminadaAlResponder.Should().BeTrue($"el error se construyó con la petición aún en {enCurso.Estado}: {mensaje}");
        }

        [GeneratedRegex(@"\(estado: (?<estado>[A-Za-z]+)\); se ha cancelado la petición (?<id>[0-9a-f]{32})")]
        private static partial Regex EstadoYPeticion();
    }
}

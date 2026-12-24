using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Test.Buffers;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Integracion.CanalesExec
{
    // Con el canal exec de verdad (SSH.NET contra el sshd local): lo que devolvió va en los flujos del adaptador, y borrar el
    // resultado devuelve sus arrays, a cero, al pool de arrays fijados.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd se libera en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ResultadoCanalExecBorradoTests : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _sshd.Dispose();
            return Task.CompletedTask;
        }

        [Fact]
        public async Task Borrar_ConElCanalReal_DevuelveSusArraysACero()
        {
            // Arrange
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            await using GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            ResultadoCanalExec resultado = await gestor.EjecutarExecAsync(_sshd.Sshd.Destino.Clave, "printf 'CLAVE_SIN_BORRAR=%s\\n' 4711; printf 'aviso-4711\\n' >&2", TimeSpan.FromSeconds(30), CancellationToken.None);
            string salida = Encoding.ASCII.GetString(resultado.Salida.Span);
            string errores = Encoding.ASCII.GetString(resultado.Errores.Span);

            // Act
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(resultado.Borrar);

            // Assert: el de stdout y el de stderr.
            _ = salida.Should().Contain("CLAVE_SIN_BORRAR=4711");
            _ = errores.Should().Contain("aviso-4711");
            _ = devueltos.Should().HaveCount(2).And.OnlyContain(d => d.IsACero);
        }
    }
}

using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.CanalesExec
{
    // Con el canal exec de verdad: cancelar una operación con flujos la termina al momento y deja vivo el canal hasta que el
    // servidor lo cierra (cuando acaba su proceso), y quien llamó suelta su flujo de salida. Lo que el lector del canal tenía
    // retenido (el final de stdout, por si era la línea de fin) no se escribe en ese flujo al cerrarse el canal: nadie lo lee ya
    // y su dueño pudo devolverlo (un archivo cerrado, un búfer del pool).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed class SalidaCanalAbandonadoTests : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_abandonado_{Guid.NewGuid():N}")).FullName;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _sshd.Dispose();
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        [Fact]
        public async Task Cancelar_ConElCanalVivo_NadaSeEscribeEnLaSalidaTrasSoltarla()
        {
            // Arrange: el script escribe menos de lo que el lector retiene y espera a que la prueba lo deje terminar.
            string empezado = Path.Combine(_directorio, "empezado");
            string listo = Path.Combine(_directorio, "listo");
            SesionShell sesion = _sshd.Sshd.Sesion();
            await using (sesion.ConfigureAwait(false))
            {
                SalidaVigilada salida = new();
                using CancellationTokenSource corte = new();
                Task<ResultadoCanalExec> canal = sesion.EjecutarExecConFlujoAsync($"printf 'retenido'; : > '{empezado}'; timeout 30 sh -c 'until [ -e \"$1\" ]; do sleep 0.05; done' sh '{listo}'", null, salida, static _ => { }, TimeSpan.FromSeconds(60), null, corte.Token);
                // El programa ya escribió en el servidor (lo que el lector retendrá llega antes que el cierre del canal).
                await EsperasPrueba.EsperarHastaAsync(() => File.Exists(empezado) || canal.IsCompleted, TimeSpan.FromSeconds(30));
                _ = canal.IsCompleted.Should().BeFalse("el script espera a la prueba");

                // Act: la operación sale con la cancelación y quien llamó suelta su salida; después el servidor cierra el canal.
                corte.Cancel();
                Exception? error = await Record.ExceptionAsync(() => canal);
                salida.Soltar();
                await File.WriteAllTextAsync(listo, string.Empty);
                await EsperasPrueba.EsperarHastaAsync(() => sesion.CanalesExecActivos == 0, TimeSpan.FromSeconds(60));

                // Assert
                _ = error.Should().BeAssignableTo<OperationCanceledException>("la operación sale al cancelarse, sin esperar al canal");
                _ = salida.EscritosTrasSoltar.Should().Be(0, "nadie lee ya esa salida: lo retenido no se escribe en ella al cerrarse el canal");
            }
        }

        // (1) Una cancelación que llega mientras se abre el canal: el lector de stdout arranca después, lee hasta el cierre (con lo
        // retenido) y comprueba el aborto antes de que la cancelación se ate al canal, y escribe lo retenido en la salida que
        // quien llamó ya soltó. El gancho coloca la carrera: con los lectores arrancados, espera a que el de stdout termine antes
        // de atar la cancelación. Sin el gancho, en la base: 0 de 30 sola y 0 de 10 con carga ligera; salió en suites completas.
        [Fact]
        public async Task CancelarAntesDeAtarLaCancelacionAlCanal_LoRetenidoNoSeEscribeTrasSoltar()
        {
            // Arrange
            CanalExecSshNet.EnCopiaPrueba.Value = static (etapa, lector) =>
            {
                if (etapa == CanalExecSshNet.EtapaCopiaEnum.LectoresArrancados && lector is not null)
                    _ = lector.Wait(TimeSpan.FromSeconds(60));
            };

            // Act y Assert
            _ = (await CancelarYSoltarAsync("printf 'retenido'")).Should().Be(0, "nadie lee ya esa salida: lo retenido no se escribe en ella al cerrarse el canal");
        }

        // (2) Una cancelación entre la comprobación del aborto y la copia de un bloque: quien llamó suelta la salida mientras el
        // lector va a escribir en ella. El gancho para al lector con el bloque ya dado por bueno hasta que la prueba la suelta.
        [Fact]
        public async Task CancelarEntreLaComprobacionYLaCopia_NadaSeEscribeTrasSoltar()
        {
            // Arrange: más de lo que retiene el lector (1024 bytes), para que copie.
            TaskCompletionSource soltada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CanalExecSshNet.EnCopiaPrueba.Value = (etapa, _) =>
            {
                if (etapa == CanalExecSshNet.EtapaCopiaEnum.AntesDeCopiar)
                    Esperar(soltada.Task);
            };

            // Act y Assert
            _ = (await CancelarYSoltarAsync("printf '%02048d' 0", soltada)).Should().Be(0, "nadie lee ya esa salida: el bloque que iba a copiarse no se escribe en ella");
        }

        // Lo que hace el gancho: esperar a que la prueba suelte la salida (con un tope, por si no llega).
        private static void Esperar(Task soltada) => _ = soltada.Wait(TimeSpan.FromSeconds(60));

        // Lanza 'imprimir' por un canal con flujo que después espera a la prueba, cancela en cuanto lo ha escrito, suelta la
        // salida (y avisa a 'soltada'), deja terminar al script y devuelve lo que se escribió en la salida tras soltarla.
        private async Task<long> CancelarYSoltarAsync(string imprimir, TaskCompletionSource? soltada = null)
        {
            string empezado = Path.Combine(_directorio, "empezado");
            string listo = Path.Combine(_directorio, "listo");
            SesionShell sesion = _sshd.Sshd.Sesion();
            await using (sesion.ConfigureAwait(false))
            {
                SalidaVigilada salida = new();
                using CancellationTokenSource corte = new();
                Task<ResultadoCanalExec> canal = sesion.EjecutarExecConFlujoAsync($"{imprimir}; : > '{empezado}'; timeout 30 sh -c 'until [ -e \"$1\" ]; do sleep 0.05; done' sh '{listo}'", null, salida, static _ => { }, TimeSpan.FromSeconds(60), null, corte.Token);
                await EsperasPrueba.EsperarHastaAsync(() => File.Exists(empezado) || canal.IsCompleted, TimeSpan.FromSeconds(30));
                _ = canal.IsCompleted.Should().BeFalse("el script espera a la prueba");

                corte.Cancel();
                Exception? error = await Record.ExceptionAsync(() => canal);
                salida.Soltar();
                _ = soltada?.TrySetResult();
                await File.WriteAllTextAsync(listo, string.Empty);
                await EsperasPrueba.EsperarHastaAsync(() => sesion.CanalesExecActivos == 0, TimeSpan.FromSeconds(60));

                _ = error.Should().BeAssignableTo<OperationCanceledException>("la operación sale al cancelarse, sin esperar al canal");
                return salida.EscritosTrasSoltar;
            }
        }

        // Salida que cuenta lo que se le escribe después de que su dueño la suelte.
        private sealed class SalidaVigilada : Stream
        {
            private volatile bool _isSoltada;
            private long _escritosTrasSoltar;

            public long EscritosTrasSoltar => Interlocked.Read(ref _escritosTrasSoltar);

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => 0;

            public override long Position
            {
                get => 0;
                set => throw new NotSupportedException();
            }

            public void Soltar() => _isSoltada = true;

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (_isSoltada)
                    _ = Interlocked.Add(ref _escritosTrasSoltar, buffer.Length);
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}

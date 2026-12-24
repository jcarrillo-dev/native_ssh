using System.Diagnostics;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Lo que tarda el cierre de native_ssh (el gestor de sesiones se dispone) en el peor caso: N sesiones, cada una con un
    // secreto de ssh_input y una subida que el cierre corta y que no publica su final (la prueba lo retiene) mientras su
    // llamada espera la respuesta. Las sesiones se cierran a la vez con un tope único (el decidido, 2,5 s): lo que tarda no
    // crece con N y no pasa del tope más el sellado y la vuelta (medio segundo).
    // Cada sesión, en su propio sshd (otro destino); todas con la misma fábrica de conexiones (sus known_hosts y sus claves).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "Tiempos")]
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class CierreDelProcesoTiemposTests(ITestOutputHelper salida)
    {
        // El tope decidido para el cierre de native_ssh: 2,5 s como mucho para todas las sesiones (los clientes mandan SIGTERM
        // 2 s después de cerrar stdin y SIGKILL 2 s más tarde; el transporte tarda hasta 1 s; medio segundo de margen).
        private static readonly TimeSpan Tope = TimeSpan.FromSeconds(2.5);

        // Lo que puede pasar del tope el sellado y la vuelta: medio segundo, el margen de los 4 s del SIGKILL (1 s del transporte
        // y 2,5 s de las sesiones). Con 1 s, un tope de 3,4 s pasaba y el cierre ya no cabía antes del SIGKILL.
        private static readonly TimeSpan Margen = TimeSpan.FromMilliseconds(500);

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        public async Task CierreDelProceso_ConUnaSubidaCortadaSinFinalEnCadaSesion_TardaSuTopeSinCrecerConLasSesiones(int sesiones)
        {
            // Arrange
            List<SshdPropio> servidores = [];
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cierretiempos_{Guid.NewGuid():N}")).FullName;
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            GestorSesiones? gestor = null;
            try
            {
                for (int i = 0; i < sesiones; i++)
                    servidores.Add(new SshdPropio(string.Empty));
                string bandeja = Path.Combine(directorio, "bandeja");
                const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                foreach (string carpeta in (string[])[bandeja, Path.Combine(bandeja, "send")])
                    File.SetUnixFileMode(Directory.CreateDirectory(carpeta).FullName, SoloDueno);
                await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "datos.bin"), new byte[200_000]);
                // La espera tras Ctrl+C de producción (5 s; la del sshd de pruebas es de 1 s): con ella, la espera de ssh_disconnect a
                // lo que corta es de 7 s por sesión, y un cierre del proceso que la usara en lugar de su tope se notaría.
                OpcionesNativeSsh opciones = servidores[0].Sshd.Opciones() with
                {
                    RutasIdentidad = [.. servidores.Select(s => s.Sshd.RutaClave)],
                    RutaBandeja = bandeja,
                    TamanoTrozoTransferencia = 65536,
                    EsperaTrasCtrlC = TimeSpan.FromSeconds(5)
                };
                FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([.. servidores.Select(s => s.Sshd.RutaKnownHosts)]), NullLogger<FabricaConexionSsh>.Instance);
                gestor = new GestorSesiones(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
                HerramientasSsh herramientas = new(gestor, opciones)
                {
                    PausaEntreTrozos = TimeSpan.FromMinutes(5),
                    AntesDeFinalizarCortePrueba = async _ => await soltar.Task.WaitAsync(TimeSpan.FromSeconds(120)).ConfigureAwait(false)
                };
                List<Task> llamadas = [];
                for (int i = 0; i < sesiones; i++)
                {
                    string destino = servidores[i].Sshd.Destino.Clave;
                    ResultadoComando lectura = await herramientas.EjecutarAsync(destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
                    await EsperasPrueba.EsperarComandoEnviadoAsync(gestor, lectura.Id);
                    _ = (await herramientas.EnviarEntradaAsync(lectura.Id, $"Tiempos-{i}-8Hq3Wz", esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
                    string ruta = Path.Combine(directorio, $"destino_{i}.bin");
                    llamadas.Add(FiltroPrueba.PorElFiltro(() => herramientas.SubirArchivoAsync(destino, "datos.bin", ruta, esperarSegundos: 60)));
                }

                await EsperasPrueba.EsperarHastaAsync(() => herramientas.Estado().Transferencias?.Count(t => t.Fase == "subiendo") == sesiones, EsperasPrueba.LimiteShell);
                SesionShell[] abiertas = gestor.ListarSesiones();

                // Act
                long inicio = Stopwatch.GetTimestamp();
                await gestor.DisposeAsync();
                TimeSpan tardo = Stopwatch.GetElapsedTime(inicio);
                salida.WriteLine($"RESULTADO sesiones={sesiones} tardo={tardo.TotalSeconds:0.000}s tope={Tope.TotalSeconds:0.0}s");

                // Assert
                using AssertionScope condiciones = new();
                _ = abiertas.Should().HaveCount(sesiones);
                _ = abiertas.Should().OnlyContain(s => s.Secretos.IsLiberado, "agotado el tope, cada sesión se sella y libera sus secretos");
                _ = tardo.Should().BeGreaterThanOrEqualTo(Tope - TimeSpan.FromMilliseconds(100), "las subidas retenidas no publican su final: el cierre agota su tope");
                _ = tardo.Should().BeLessThan(Tope + Margen, "un tope único para todas las sesiones, que se cierran a la vez");
                _ = soltar.TrySetResult();
                _ = await Record.ExceptionAsync(() => Task.WhenAll(llamadas).WaitAsync(EsperasPrueba.LimiteShell));
            }
            finally
            {
                _ = soltar.TrySetResult();
                if (gestor is not null)
                    await gestor.DisposeAsync();
                foreach (SshdPropio servidor in servidores)
                    servidor.Dispose();
                Directory.Delete(directorio, recursive: true);
            }
        }
    }
}

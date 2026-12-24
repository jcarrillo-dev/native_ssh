using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Buffers;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // ssh_download_file y ssh_cancel con la herramienta de verdad: la cancelación deja vivo el canal exec del script de
    // comprobación (el servidor lo cierra cuando termina su proceso) y su lector sigue escribiendo en la salida del script, que
    // la llamada ya soltó. Las tres consecuencias que se midieron, con el orden forzado: el lector se para dentro de una
    // escritura (FlujoBorrable.EnEscrituraPrueba) o el script se para en el servidor (un sha256sum que espera a la prueba)
    // mientras se cancela, y sigue después. Lo que la bajada hace con el pool se mira con SucesosPoolFijado.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class BajadaCanceladaBuferesTests(ITestOutputHelper traza) : IDisposable
    {
        private const int TamanoTrozo = 4096;
        // Un tamaño poco común (61 trozos de 4 KiB), para que su línea S no sea la de otra prueba.
        private const int Trozos = 61;
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(60);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_bajcanc_{Guid.NewGuid():N}")).FullName;

        public enum ConsecuenciaEnum
        {
            // (a) lo que el lector retiene lo escribe al cerrarse el canal: en un flujo ya soltado alquila un array que nadie devuelve.
            EscrituraTardia,

            // (b) el lector hace crecer el flujo a la vez que la llamada lo suelta: el array anterior vuelve dos veces al pool.
            DobleDevolucion,

            // (c) el lector copia en el array que la llamada acaba de devolver al pool.
            OtroDueno
        }

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        // Los segmentos de la salida de la petición: los guarda para ssh_output hasta que la petición caduca.
        private static HashSet<byte[]> SegmentosDe(BufferSalida? salida)
        {
            HashSet<byte[]> segmentos = new(ReferenceEqualityComparer.Instance);
            if (salida is not null && typeof(BufferSalida).GetField("_segmentos", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(salida) is List<byte[]> lista)
                foreach (byte[] segmento in lista)
                    _ = segmentos.Add(segmento);
            return segmentos;
        }

        [Theory]
        [InlineData(ConsecuenciaEnum.EscrituraTardia)]
        [InlineData(ConsecuenciaEnum.DobleDevolucion)]
        [InlineData(ConsecuenciaEnum.OtroDueno)]
        public async Task CancelarLaComprobacion_ConElLectorDelCanalVivo_ElPoolQuedaBien(ConsecuenciaEnum consecuencia)
        {
            // Arrange: el archivo remoto, de 61 trozos; con un archivo local que sustituir (overwrite) el script da el sha256 de
            // cada trozo tras el del archivo entero, más de lo que el lector retiene. El sha256sum del servidor, en su llamada 'bloquear', se para hasta que
            // la prueba lo deja seguir.
            string remoto = Path.Combine(_directorio, "remoto.bin");
            byte[] contenido = RandomNumberGenerator.GetBytes(TamanoTrozo * Trozos);
            await File.WriteAllBytesAsync(remoto, contenido);
            // Lo que da el script y solo puede venir de él: su línea S (con un tamaño poco común) y el principio (16 cifras) del
            // sha256 del archivo y de cada trozo. La primera escritura del lector lleva lo más antiguo que retenía (las líneas H,
            // S y el principio de W), a veces solo eso.
            byte[][] sumas = [.. Enumerable.Range(0, Trozos).Select(i => SHA256.HashData(contenido.AsSpan(i * TamanoTrozo, TamanoTrozo))).Prepend(SHA256.HashData(contenido)).Select(suma => Encoding.ASCII.GetBytes(Convert.ToHexStringLower(suma)[..16])).Prepend(Encoding.ASCII.GetBytes($"S {contenido.Length.ToString(CultureInfo.InvariantCulture)}\nW "))];
            // Llamadas a sha256sum del script de comprobación: la 1 es la prueba con 'abc', la 2 el archivo entero.
            int bloquear = consecuencia == ConsecuenciaEnum.EscrituraTardia ? 2 : 0;
            string bloqueado = Path.Combine(_directorio, "bloqueado");
            string liberar = Path.Combine(_directorio, "liberar");
            string granja = GranjaBinarios.Crear(Path.Combine(_directorio, "granja"), "sha256sum");
            string falso = Path.Combine(granja, "sha256sum");
            await File.WriteAllTextAsync(falso, $"""
                #!/bin/sh
                c=$(cat '{Path.Combine(_directorio, "contador")}' 2>/dev/null || echo 0)
                c=$((c + 1))
                echo "$c" > '{Path.Combine(_directorio, "contador")}'
                if [ "$c" = '{bloquear.ToString(CultureInfo.InvariantCulture)}' ]; then
                  : > '{bloqueado}'
                  /usr/bin/timeout 120 /bin/sh -c 'until [ -e "$1" ]; do /usr/bin/sleep 0.05; done' sh '{liberar}'
                fi
                exec /usr/bin/sha256sum "$@"

                """);
            ArchivoEjecutable.Reinstalar(falso, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string estado = $".estado-bajcanc-{Guid.NewGuid():N}";
            SshdLocal sshd = SshdLocal.EnPuertoLibre(puerto => new SshdLocal(puerto, estado, $"/usr/bin/env PATH={granja} /usr/bin/bash --norc --noprofile", $"SetEnv PATH={granja}"));
            try
            {
                OpcionesNativeSsh opciones = sshd.Opciones() with { RutaBandeja = Path.Combine(_directorio, "bandeja"), TamanoTrozoTransferencia = TamanoTrozo, CanalesTransferencia = 1 };
                await using GestorSesiones gestor = new(sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
                HerramientasSsh herramientas = new(gestor, opciones);
                // La bandeja y su recepción, solo del usuario (0700), como las exige BandejaLocal.
                const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                File.SetUnixFileMode(Directory.CreateDirectory(opciones.RutaBandeja!).FullName, SoloDueno);
                string recepcion = Directory.CreateDirectory(Path.Combine(opciones.RutaBandeja!, "recv")).FullName;
                File.SetUnixFileMode(recepcion, SoloDueno);
                await File.WriteAllBytesAsync(Path.Combine(recepcion, "a.bin"), new byte[TamanoTrozo]);
                // La conexión, abierta antes de anotar: sus hilos no son de la bajada.
                (await gestor.EjecutarExecAsync(sshd.Destino.Clave, "true", TimeSpan.FromSeconds(30), CancellationToken.None)).Borrar();

                using SemaphoreSlim dentro = new(0);
                using SemaphoreSlim seguir = new(0);
                int vistas = 0;
                BufferSalida? salidaPeticion = null;
                (byte[] Array, bool IsAlquiler)[] sucesos;
                List<byte[]> devueltosConSumas = [];
                HashSet<byte[]> deLaSalida;
                using (SucesosPoolFijado anotados = new())
                {
                    FlujoBorrable.EnEscrituraPrueba.Value = (flujo, etapa) =>
                    {
                        bool isLaSuya = flujo.GetType().Name == "SalidaScriptAcotada" && (consecuencia, etapa) switch
                        {
                            (ConsecuenciaEnum.DobleDevolucion, FlujoBorrable.EtapaEscrituraEnum.AlCrecer) => flujo.Bufer.Length > 0,
                            (ConsecuenciaEnum.OtroDueno, FlujoBorrable.EtapaEscrituraEnum.AntesDeCopiar) => true,
                            _ => false
                        };
                        if (!isLaSuya || Interlocked.Increment(ref vistas) != 1)
                            return;
                        _ = dentro.Release();
                        _ = seguir.Wait(Limite);
                    };
                    try
                    {
                        ResultadoComando lanzada = await herramientas.BajarArchivoAsync(sshd.Destino.Clave, remoto, "a.bin", overwrite: true, esperarSegundos: 0).ComoComando();
                        Peticion peticion = gestor.BuscarPeticion(lanzada.Id);
                        salidaPeticion = peticion.Salida;
                        if (consecuencia == ConsecuenciaEnum.EscrituraTardia)
                            await EsperasPrueba.EsperarHastaAsync(() => File.Exists(bloqueado) || peticion.IsFinalizada, Limite);
                        else
                            _ = (await dentro.WaitAsync(Limite)).Should().BeTrue("el lector del canal llega a la escritura");
                        _ = peticion.IsFinalizada.Should().BeFalse("la bajada sigue en el script de comprobación");

                        // Act: ssh_cancel con el lector dentro de su escritura (o con el script parado en el servidor); después sigue.
                        _ = await herramientas.CancelarAsync(lanzada.Id);
                        await peticion.Finalizacion.WaitAsync(Limite);
                        _ = seguir.Release();
                        await File.WriteAllTextAsync(liberar, string.Empty);
                        await EsperasPrueba.EsperarHastaAsync(() => Array.TrueForAll(gestor.ListarSesiones(), s => s.CanalesExecActivos == 0), Limite);
                        _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
                    }
                    finally
                    {
                        FlujoBorrable.EnEscrituraPrueba.Value = null;
                        sucesos = anotados.Vistos;
                        deLaSalida = SegmentosDe(salidaPeticion);
                    }

                    foreach ((byte[] array, bool isAlquiler) in sucesos)
                        if (!isAlquiler && Array.Exists(sumas, suma => array.AsSpan().IndexOf(suma) >= 0))
                            devueltosConSumas.Add(array);

                    // Para quien lea un fallo: los sucesos de los arrays pequeños (los de la salida del script), con lo que
                    // llevan ahora.
                    for (int i = 0; i < sucesos.Length; i++)
                        if (sucesos[i].Array.Length <= 4096)
                            traza.WriteLine($"{i} {(sucesos[i].IsAlquiler ? "alquiler" : "devolución")} {sucesos[i].Array.Length} #{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(sucesos[i].Array):x8} «{Encoding.ASCII.GetString(sucesos[i].Array.AsSpan(0, Math.Min(48, sucesos[i].Array.Length))).Replace('\0', '.').Replace('\n', '|')}»");
                }

                // Assert: todo lo que alquiló la bajada volvió una vez, a cero (salvo la salida de la petición, que se guarda para
                // ssh_output), y nada de lo que el script dio cayó en un array ya devuelto. Las tres a la vez, para ver cuáles fallan.
                using AssertionScope todas = new();
                _ = SucesosPoolFijado.SinDevolver(sucesos).Where(array => !deLaSalida.Contains(array)).Select(array => array.Length).Should().BeEmpty("cada array que alquila la bajada vuelve al pool (a)");
                _ = SucesosPoolFijado.DevueltosDosVeces(sucesos).Select(array => array.Length).Should().BeEmpty("ningún array vuelve dos veces al pool (b)");
                _ = devueltosConSumas.Select(array => array.Length).Should().BeEmpty("la salida del script no cae en un array que ya volvió al pool (c)");
            }
            finally
            {
                await File.WriteAllTextAsync(liberar, string.Empty);
                sshd.Dispose();
                Directory.Delete(sshd.DirectorioEstado, recursive: true);
            }
        }
    }
}

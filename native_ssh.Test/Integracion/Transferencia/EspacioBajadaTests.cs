using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Busqueda;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // El espacio de la bandeja local en ssh_download_file: antes de bajar nada se compara lo libre en el disco del temporal con
    // lo que falta por escribir en él (no con el total: un temporal a medias ya ocupa lo suyo; con overwrite, la copia del
    // archivo local que sirve de base también hay que escribirla). La bandeja va en un sistema de archivos propio de cada
    // prueba (MontajeAislado: un tmpfs con tope o un ramfs), con la vía sftp: lo local no depende de la vía.
    [Collection(ColeccionSshdSftp.Nombre)]
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed partial class EspacioBajadaTests : IAsyncLifetime
    {
        private const int Trozo = 256 * 1024;
        private const int MiB = 1024 * 1024;

        private readonly SshdLocal _sshd;
        private readonly GestorSesiones _gestor;
        private readonly List<MontajeAislado> _montajes = [];
        private readonly string _directorio = Path.Combine(Path.GetTempPath(), $"ns_espacio_{Guid.NewGuid():N}");
        private readonly OpcionesNativeSsh _opciones;

        public EspacioBajadaTests(SshdLocalSftp sshd)
        {
            _sshd = sshd.Sshd;
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "remoto"));
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            _opciones = _sshd.Opciones() with
            {
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns"),
                TamanoTrozoTransferencia = Trozo,
                CanalesTransferencia = 3
            };
            _gestor = new GestorSesiones(_sshd.Fabrica(_opciones), new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                await _gestor.DisposeAsync();
            }
            finally
            {
                foreach (MontajeAislado montaje in _montajes)
                    await montaje.DisposeAsync();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private string Remoto(string nombre) => Path.Combine(_directorio, "remoto", nombre);

        // Monta el sistema de archivos de la prueba y prepara en él la bandeja (base, send, recv y recv.parcial, solo del
        // usuario, como la deja la herramienta). Devuelve la raíz del montaje y las opciones con la bandeja ahí.
        private async Task<(string Raiz, OpcionesNativeSsh Opciones)> BandejaEnAsync(string tipo, string opciones)
        {
            MontajeAislado montaje = await MontajeAislado.MontarAsync(tipo, opciones, Path.Combine(_directorio, $"mnt{_montajes.Count}"));
            _montajes.Add(montaje);
            string bandeja = Path.Combine(montaje.Ruta, "bandeja");
            BandejaLocal.Crear(bandeja, Path.GetTempPath(), Environment.UserName).Asegurar();
            return (montaje.Ruta, _opciones with { RutaBandeja = bandeja });
        }

        private static string Recepcion(OpcionesNativeSsh opciones) => Path.Combine(opciones.RutaBandeja!, BandejaLocal.NombreRecepcion);

        private static string ParcialesRecepcion(OpcionesNativeSsh opciones) => Path.Combine(opciones.RutaBandeja!, BandejaLocal.NombreParcialesRecepcion);

        private static string Parcial(OpcionesNativeSsh opciones, string nombre) => Path.Combine(ParcialesRecepcion(opciones), $".{nombre}.ns_parcial");

        private static long Libres(string ruta) => new DriveInfo(ruta).AvailableFreeSpace;

        private static async Task RellenarAsync(string raiz, long bytes) => await File.WriteAllBytesAsync(Path.Combine(raiz, "relleno.bin"), new byte[bytes]);

        private static byte[] Aleatorio(int bytes)
        {
            byte[] datos = new byte[bytes];
            Random.Shared.NextBytes(datos);
            return datos;
        }

        private HerramientasSsh Herramientas(OpcionesNativeSsh opciones, TimeSpan? pausa = null) => new(_gestor, opciones) { PausaEntreTrozos = pausa ?? TimeSpan.Zero };

        // La bajada hasta su final (completada o no): con esperarSegundos=0 y ssh_output, que da el error sin lanzarlo.
        private static async Task<ResultadoComando> BajarAsync(HerramientasSsh h, string destino, string ruta, string nombreLocal, bool isOverwrite = false, int timeoutSegundos = 600)
        {
            ResultadoComando r = await h.BajarArchivoAsync(destino, ruta, nombreLocal, isOverwrite, timeoutSegundos: timeoutSegundos, esperarSegundos: 0).ComoComando();
            for (int i = 0; i < 20; i++)
            {
                ResultadoComando fin = await h.LeerSalidaAsync(r.Id, 0, 30).ComoComando();
                if (fin.Estado.IsFinal())
                    return fin;
            }

            throw new TimeoutException($"La bajada {r.Id} no terminó.");
        }

        private static string[] ArchivosEn(string directorio) =>
            Directory.GetFiles(directorio, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 });

        // Sin temporal: no cabe el archivo entero y se falla antes de escribir nada, diciendo cuánto falta por escribir y cuánto
        // queda libre; no queda nada en la bandeja.
        [FactUnshare]
        public async Task NoCabe_SinTemporal_FallaAntesDeBajarNadaYDiceCuantoFaltaYCuantoHayLibre()
        {
            // Arrange
            (_, OpcionesNativeSsh opciones) = await BandejaEnAsync("tmpfs", "size=4m,mode=0700");
            await File.WriteAllBytesAsync(Remoto("n.bin"), Aleatorio(6 * MiB));
            long libres = Libres(opciones.RutaBandeja!);

            // Act
            ResultadoComando r = await BajarAsync(Herramientas(opciones), _sshd.Destino.Clave, Remoto("n.bin"), "n.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Error, r.Salida);
            _ = r.Salida.Should().Contain($"'{Remoto("n.bin")}' no cabe en el disco de la bandeja local: faltan por escribir {6 * MiB} bytes (de {6 * MiB}) y en {ParcialesRecepcion(opciones)} solo quedan {libres} libres. No se ha bajado nada")
                .And.Contain("No queda nada a medias en la bandeja.");
            _ = ArchivosEn(opciones.RutaBandeja!).Should().BeEmpty("no se escribió nada");
        }

        // Con un temporal a medias, cuenta solo lo que le falta: el archivo entero (6 MiB) no cabría en lo libre (3 MiB), lo que
        // falta (2 MiB) sí. Se reanuda y se completa.
        [FactUnshare]
        public async Task TemporalAMedias_CuentaSoloLoQueFalta_YSeCompleta()
        {
            // Arrange
            (string raiz, OpcionesNativeSsh opciones) = await BandejaEnAsync("tmpfs", "size=8m,mode=0700");
            byte[] datos = Aleatorio(6 * MiB);
            await File.WriteAllBytesAsync(Remoto("p.bin"), datos);
            await File.WriteAllBytesAsync(Parcial(opciones, "p.bin"), datos.AsSpan(0, 4 * MiB).ToArray());
            await RellenarAsync(raiz, MiB);
            _ = Libres(raiz).Should().BeLessThan(6 * MiB).And.BeGreaterThanOrEqualTo(2 * MiB);

            // Act
            ResultadoComando r = await BajarAsync(Herramientas(opciones), _sshd.Destino.Clave, Remoto("p.bin"), "p.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = r.Salida.Should().Contain("Reanudada: 16 de 24 trozos");
            _ = File.ReadAllBytes(Path.Combine(Recepcion(opciones), "p.bin")).Should().Equal(datos);
        }

        // Con un temporal a medias y sin sitio para lo que le falta (4 MiB, con 2 libres): se falla antes de bajar nada y el
        // temporal se conserva tal cual para reanudar cuando haya sitio.
        [FactUnshare]
        public async Task TemporalAMedias_SiLoQueFaltaNoCabe_FallaAntesDeBajarYLoConserva()
        {
            // Arrange
            (string raiz, OpcionesNativeSsh opciones) = await BandejaEnAsync("tmpfs", "size=8m,mode=0700");
            byte[] datos = Aleatorio(6 * MiB);
            await File.WriteAllBytesAsync(Remoto("q.bin"), datos);
            byte[] previo = datos.AsSpan(0, 2 * MiB).ToArray();
            await File.WriteAllBytesAsync(Parcial(opciones, "q.bin"), previo);
            await RellenarAsync(raiz, 4 * MiB);
            long libres = Libres(raiz);

            // Act
            ResultadoComando r = await BajarAsync(Herramientas(opciones), _sshd.Destino.Clave, Remoto("q.bin"), "q.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Error, r.Salida);
            _ = r.Salida.Should().Contain($"no cabe en el disco de la bandeja local: faltan por escribir {4 * MiB} bytes (de {6 * MiB}) y en {ParcialesRecepcion(opciones)} solo quedan {libres} libres. No se ha bajado nada")
                .And.Contain($"Lo bajado se conserva en la bandeja ({Parcial(opciones, "q.bin")})");
            _ = File.ReadAllBytes(Parcial(opciones, "q.bin")).Should().Equal(previo, "el temporal no se toca");
            _ = File.Exists(Path.Combine(Recepcion(opciones), "q.bin")).Should().BeFalse();
        }

        // Con overwrite, el archivo local que se sustituye se copia primero en el temporal como base: esa copia también hay que
        // escribirla. 3 MiB por escribir con 2 libres: se falla antes de copiar nada, y el archivo local sigue intacto.
        [FactUnshare]
        public async Task Overwrite_LaCopiaDelArchivoLocalCuenta_SiNoCabeFallaAntesDeCopiar()
        {
            // Arrange
            (string raiz, OpcionesNativeSsh opciones) = await BandejaEnAsync("tmpfs", "size=8m,mode=0700");
            byte[] viejo = Aleatorio(3 * MiB);
            byte[] nuevo = (byte[])viejo.Clone();
            nuevo[(5 * Trozo) + 7] ^= 0x55;
            await File.WriteAllBytesAsync(Remoto("o.bin"), nuevo);
            string local = Path.Combine(Recepcion(opciones), "o.bin");
            await File.WriteAllBytesAsync(local, viejo);
            await RellenarAsync(raiz, 3 * MiB);
            long libres = Libres(raiz);
            _ = libres.Should().BeLessThan(3 * MiB);

            // Act
            ResultadoComando r = await BajarAsync(Herramientas(opciones), _sshd.Destino.Clave, Remoto("o.bin"), "o.bin", isOverwrite: true);

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Error, r.Salida);
            _ = r.Salida.Should().Contain($"no cabe en el disco de la bandeja local: faltan por escribir {3 * MiB} bytes (de {3 * MiB}) y en {ParcialesRecepcion(opciones)} solo quedan {libres} libres. No se ha bajado nada")
                .And.Contain("No queda nada a medias en la bandeja.");
            _ = File.ReadAllBytes(local).Should().Equal(viejo, "el archivo local no se toca");
            _ = ArchivosEn(ParcialesRecepcion(opciones)).Should().BeEmpty("no se empezó a copiar la base");
        }

        // Un sistema de archivos que no dice su tamaño (ramfs: total y libre 0) no se puede comprobar: no se bloquea la bajada.
        [FactUnshare]
        public async Task SistemaSinTamano_NoSeComprueba_YLaBajadaSeHace()
        {
            // Arrange
            (_, OpcionesNativeSsh opciones) = await BandejaEnAsync("ramfs", "mode=0700");
            _ = new DriveInfo(opciones.RutaBandeja!).TotalSize.Should().Be(0, "ramfs no dice su tamaño");
            byte[] datos = Aleatorio(MiB);
            await File.WriteAllBytesAsync(Remoto("r.bin"), datos);

            // Act
            ResultadoComando r = await BajarAsync(Herramientas(opciones), _sshd.Destino.Clave, Remoto("r.bin"), "r.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.ReadAllBytes(Path.Combine(Recepcion(opciones), "r.bin")).Should().Equal(datos);
        }
    }
}

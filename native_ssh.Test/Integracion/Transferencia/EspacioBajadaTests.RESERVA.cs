using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Test.Integracion.Busqueda;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // NATIVE_SSH_RESERVAR_BAJADAS: un temporal nuevo se crea reservando el tamaño entero del archivo (preallocationSize: en
    // Linux, fallocate con FALLOC_FL_KEEP_SIZE, que deja el tamaño en lo escrito); uno que ya existe se abre sin reservar, y
    // sin la opción no se reserva nunca. Lo reservado se ve en los bloques asignados del temporal cortado a medias.
    public sealed partial class EspacioBajadaTests
    {
        // 3 MiB en 12 trozos, de uno en uno y con una pausa de 250 ms antes de cada uno: con 1 s de plazo se corta a medias.
        private async Task<ResultadoComando> BajarCortadaAsync(OpcionesNativeSsh opciones, string nombre)
        {
            HerramientasSsh lenta = Herramientas(opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(250));
            return await BajarAsync(lenta, _sshd.Destino.Clave, Remoto(nombre), nombre, timeoutSegundos: 1);
        }

        // Los bytes asignados al archivo (stat: %b bloques de %B bytes), que cuentan lo reservado aunque el tamaño no llegue.
        private static long BytesAsignados(string ruta)
        {
            ProcessStartInfo inicio = new("stat", ["-c", "%b %B", ruta]) { RedirectStandardOutput = true };
            using Process proceso = Process.Start(inicio)!;
            string[] campos = proceso.StandardOutput.ReadToEnd().Trim().Split(' ');
            proceso.WaitForExit();
            return proceso.ExitCode == 0
                ? long.Parse(campos[0], CultureInfo.InvariantCulture) * long.Parse(campos[1], CultureInfo.InvariantCulture)
                : throw new InvalidOperationException($"stat de {ruta} salió con {proceso.ExitCode}");
        }

        private static void PrepararBandeja(OpcionesNativeSsh opciones) => BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName).Asegurar();

        [Fact]
        public async Task Reserva_TemporalNuevo_SeReservaEntero_YAlReanudarSeReutilizanLosTrozos()
        {
            // Arrange
            OpcionesNativeSsh opciones = _opciones with { RutaBandeja = Path.Combine(_directorio, "bandeja"), IsReservarBajadas = true };
            byte[] datos = Aleatorio(12 * Trozo);
            await File.WriteAllBytesAsync(Remoto("v.bin"), datos);

            // Act
            ResultadoComando cortada = await BajarCortadaAsync(opciones, "v.bin");
            long visible = new FileInfo(Parcial(opciones, "v.bin")).Length;
            long asignados = BytesAsignados(Parcial(opciones, "v.bin"));
            ResultadoComando reanudada = await BajarAsync(Herramientas(opciones), _sshd.Destino.Clave, Remoto("v.bin"), "v.bin");

            // Assert
            _ = cortada.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado, cortada.Salida);
            _ = visible.Should().BeLessThan(datos.Length, "se cortó a medias");
            _ = asignados.Should().BeGreaterThanOrEqualTo(datos.Length, "el temporal nuevo se reservó entero (el tamaño sigue en lo escrito)");
            _ = reanudada.Estado.Should().Be(EstadoPeticionEnum.Completado, reanudada.Salida);
            _ = reanudada.Salida.Should().Contain("Reanudada:");
            _ = File.ReadAllBytes(Path.Combine(Recepcion(opciones), "v.bin")).Should().Equal(datos);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SinReserva_TemporalExistenteOSinLaOpcion_NoSeReserva(bool isReservar)
        {
            // Arrange: con la opción, un temporal de una bajada anterior (el primer trozo, sin reservar); sin ella, ninguno.
            OpcionesNativeSsh opciones = _opciones with { RutaBandeja = Path.Combine(_directorio, "bandeja"), IsReservarBajadas = isReservar };
            byte[] datos = Aleatorio(12 * Trozo);
            await File.WriteAllBytesAsync(Remoto("s.bin"), datos);
            if (isReservar)
            {
                PrepararBandeja(opciones);
                await File.WriteAllBytesAsync(Parcial(opciones, "s.bin"), datos.AsSpan(0, Trozo).ToArray());
            }

            // Act
            ResultadoComando cortada = await BajarCortadaAsync(opciones, "s.bin");
            long asignados = BytesAsignados(Parcial(opciones, "s.bin"));
            ResultadoComando reanudada = await BajarAsync(Herramientas(opciones), _sshd.Destino.Clave, Remoto("s.bin"), "s.bin");

            // Assert
            _ = cortada.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado, cortada.Salida);
            _ = asignados.Should().BeLessThan(datos.Length, "sin reserva solo está asignado lo escrito");
            _ = reanudada.Estado.Should().Be(EstadoPeticionEnum.Completado, reanudada.Salida);
            _ = reanudada.Salida.Should().Contain("Reanudada:");
            _ = File.ReadAllBytes(Path.Combine(Recepcion(opciones), "s.bin")).Should().Equal(datos);
        }

        // Con la opción y sin sitio para reservar el archivo entero: se falla al crear el temporal, antes de bajar nada, con el
        // motivo y lo libre; no queda nada en la bandeja.
        [FactUnshare]
        public async Task Reserva_SinSitio_FallaAlCrearElTemporalYLoDice()
        {
            // Arrange
            (_, OpcionesNativeSsh opciones) = await BandejaEnAsync("tmpfs", "size=4m,mode=0700");
            opciones = opciones with { IsReservarBajadas = true };
            await File.WriteAllBytesAsync(Remoto("l.bin"), Aleatorio(6 * MiB));
            long libres = Libres(opciones.RutaBandeja!);

            // Act
            ResultadoComando r = await BajarAsync(Herramientas(opciones), _sshd.Destino.Clave, Remoto("l.bin"), "l.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Error, r.Salida);
            _ = r.Salida.Should().Contain($"No se pudo reservar en el disco de la bandeja local el temporal de '{Remoto("l.bin")}' ({6 * MiB} bytes; lo pide NATIVE_SSH_RESERVAR_BAJADAS):")
                .And.Contain($"En {ParcialesRecepcion(opciones)} quedan {libres} bytes libres. No se ha bajado nada")
                .And.Contain("No queda nada a medias en la bandeja.");
            _ = ArchivosEn(opciones.RutaBandeja!).Should().BeEmpty();
        }

        // Con la opción en un sistema de archivos que no reserva (ramfs: .NET no da ningún error, el archivo queda sin bloques):
        // se dice y no se baja; el temporal vacío se borra (si quedara, la siguiente llamada lo abriría como existente y bajaría
        // sin reserva y sin decirlo).
        [FactUnshare]
        public async Task Reserva_SistemaQueNoReserva_LoDiceYNoBaja()
        {
            // Arrange
            (_, OpcionesNativeSsh opciones) = await BandejaEnAsync("ramfs", "mode=0700");
            opciones = opciones with { IsReservarBajadas = true };
            await File.WriteAllBytesAsync(Remoto("f.bin"), Aleatorio(MiB));

            // Act
            ResultadoComando r = await BajarAsync(Herramientas(opciones), _sshd.Destino.Clave, Remoto("f.bin"), "f.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Error, r.Salida);
            _ = r.Salida.Should().Contain($"El sistema de archivos de la bandeja local no reservó el temporal de '{Remoto("f.bin")}' (0 de {MiB} bytes asignados en {ParcialesRecepcion(opciones)}): no admite reservar, y NATIVE_SSH_RESERVAR_BAJADAS lo pide. No se ha bajado nada")
                .And.Contain("No queda nada a medias en la bandeja.");
            _ = ArchivosEn(opciones.RutaBandeja!).Should().BeEmpty();
        }

        // Un temporal reservado y cortado ya tiene su sitio: aunque después se llene el disco, la comprobación no lo niega (lo
        // reservado ya no está libre, así que contar solo su tamaño visible diría que no cabe) y la reanudación lo completa.
        [FactUnshare]
        public async Task Reserva_ReanudarConElDiscoLleno_LoYaReservadoBasta()
        {
            // Arrange
            (string raiz, OpcionesNativeSsh opciones) = await BandejaEnAsync("tmpfs", "size=8m,mode=0700");
            opciones = opciones with { IsReservarBajadas = true };
            byte[] datos = Aleatorio(12 * Trozo);
            await File.WriteAllBytesAsync(Remoto("c.bin"), datos);
            ResultadoComando cortada = await BajarCortadaAsync(opciones, "c.bin");
            _ = cortada.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado, cortada.Salida);
            long visible = new FileInfo(Parcial(opciones, "c.bin")).Length;
            await RellenarAsync(raiz, Libres(raiz) - (256 * 1024));
            _ = Libres(raiz).Should().BeLessThan(datos.Length - visible, "lo que le falta al temporal no cabría en lo libre");

            // Act
            ResultadoComando reanudada = await BajarAsync(Herramientas(opciones), _sshd.Destino.Clave, Remoto("c.bin"), "c.bin");

            // Assert
            _ = reanudada.Estado.Should().Be(EstadoPeticionEnum.Completado, reanudada.Salida);
            _ = reanudada.Salida.Should().Contain("Reanudada:");
            _ = File.ReadAllBytes(Path.Combine(Recepcion(opciones), "c.bin")).Should().Equal(datos);
        }
    }
}

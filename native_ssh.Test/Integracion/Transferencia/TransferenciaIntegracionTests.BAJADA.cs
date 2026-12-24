using System.Linq;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    public abstract partial class TransferenciaIntegracionTests
    {
        [Fact]
        public async Task Bajar_CopiaElArchivoExactoALaBandejaDeRecepcion()
        {
            // Arrange
            byte[] datos = Aleatorio((4 * Trozo) + 99);
            await File.WriteAllBytesAsync(Remoto("b.bin"), datos);

            // Act
            ResultadoComando r = await BajarAsync(Remoto("b.bin"), "sub/b.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "sub", "b.bin")).Should().Equal(datos);
            _ = r.Salida.Should().Contain("sha256 del archivo completo, igual al del servidor").And.Contain($"Vía {Via}");
            _ = File.GetUnixFileMode(Path.Combine(Recepcion, "sub")).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _ = Directory.GetFiles(Path.Combine(ParcialesRecepcion, "sub"), "*.ns_parcial", new EnumerationOptions { AttributesToSkip = 0 }).Should().BeEmpty();
        }

        [Fact]
        public async Task Bajar_SinOverwrite_NoSustituyeElArchivoLocal()
        {
            // Arrange
            await File.WriteAllBytesAsync(Remoto("b.bin"), Aleatorio(100));
            ResultadoComando primera = await BajarAsync(Remoto("b.bin"), "b.bin");
            _ = primera.Estado.Should().Be(EstadoPeticionEnum.Completado, primera.Salida);

            // Act
            Func<Task> otra = () => BajarAsync(Remoto("b.bin"), "b.bin");

            // Assert
            _ = (await otra.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("Ya existe");
        }

        [Fact]
        public async Task Bajar_ConOverwrite_UsaElArchivoLocalComoBaseYBajaSoloLoDistinto()
        {
            // Arrange
            byte[] datos = Aleatorio(5 * Trozo);
            await File.WriteAllBytesAsync(Remoto("b.bin"), datos);
            ResultadoComando primera = await BajarAsync(Remoto("b.bin"), "b.bin");
            _ = primera.Estado.Should().Be(EstadoPeticionEnum.Completado, primera.Salida);
            datos[(3 * Trozo) + 1] ^= 0x55;
            await File.WriteAllBytesAsync(Remoto("b.bin"), datos);

            // Act
            ResultadoComando r = await BajarAsync(Remoto("b.bin"), "b.bin", isOverwrite: true);

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "b.bin")).Should().Equal(datos);
            _ = r.Salida.Should().Contain("Reanudada: 4 de 5 trozos");
        }

        [Fact]
        public async Task Bajar_NoAdmiteNombresQueSalenDeLaBandeja()
        {
            // Arrange
            await File.WriteAllBytesAsync(Remoto("b.bin"), Aleatorio(10));

            // Act
            Func<Task> fuera = () => BajarAsync(Remoto("b.bin"), "../../fuera.bin");
            Func<Task> absoluta = () => BajarAsync(Remoto("b.bin"), Path.Combine(Directorio, "fuera.bin"));

            // Assert
            _ = (await fuera.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("sale de la bandeja");
            _ = (await absoluta.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("ruta absoluta");
            _ = File.Exists(Path.Combine(Directorio, "fuera.bin")).Should().BeFalse();
        }

        [Fact]
        public async Task Bajar_ConPlazoAgotado_ConservaElTemporalLocalYRepetirLaLlamadaReanuda()
        {
            // Arrange
            byte[] datos = Aleatorio(12 * Trozo);
            await File.WriteAllBytesAsync(Remoto("b.bin"), datos);
            HerramientasSsh lenta = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(250));

            // Act
            ResultadoComando r = await lenta.BajarArchivoAsync(Destino, Remoto("b.bin"), "b.bin", timeoutSegundos: 1, esperarSegundos: 0).ComoComando();
            ResultadoComando cortada = await EsperarFinAsync(lenta, r.Id);
            bool hasParcial = File.Exists(Path.Combine(ParcialesRecepcion, ".b.bin.ns_parcial"));
            bool isColocado = File.Exists(Path.Combine(Recepcion, "b.bin"));
            ResultadoComando reanudada = await BajarAsync(Remoto("b.bin"), "b.bin");

            // Assert
            _ = cortada.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado, cortada.Salida);
            _ = hasParcial.Should().BeTrue();
            _ = isColocado.Should().BeFalse("la primera no llegó a colocarlo");
            _ = reanudada.Estado.Should().Be(EstadoPeticionEnum.Completado, reanudada.Salida);
            _ = reanudada.Salida.Should().Contain("Reanudada:");
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "b.bin")).Should().Equal(datos);
            _ = File.Exists(Path.Combine(ParcialesRecepcion, ".b.bin.ns_parcial")).Should().BeFalse();
        }

        [Fact]
        public async Task Bajar_BarreLosTemporalesLocalesViejos()
        {
            // Arrange
            _ = EnEnvio("x", [1]);
            string viejo = Path.Combine(ParcialesRecepcion, ".otro.bin.ns_parcial");
            await File.WriteAllBytesAsync(viejo, new byte[10]);
            File.SetLastWriteTimeUtc(viejo, DateTime.UtcNow.AddDays(-2));
            await File.WriteAllBytesAsync(Remoto("b.bin"), Aleatorio(10));

            // Act
            ResultadoComando r = await BajarAsync(Remoto("b.bin"), "b.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.Exists(viejo).Should().BeFalse();
        }

        // Un temporal con más de 24 h sin tocarse que otra bajada tiene abierto (la de otro proceso que lo reanuda y aún no ha
        // escrito en él: aquí lo tiene la prueba, con el mismo bloqueo) no lo borra el barrido: borrar su nombre (en Linux y macOS
        // el bloqueo no lo impide) dejaba a esa bajada sin nada que colocar.
        [Fact]
        public async Task Bajar_NoBarreUnTemporalViejoQueOtraBajadaTieneAbierto()
        {
            // Arrange
            _ = EnEnvio("x", [1]);
            string viejo = Path.Combine(ParcialesRecepcion, ".otro.bin.ns_parcial");
            await File.WriteAllBytesAsync(viejo, new byte[10]);
            File.SetLastWriteTimeUtc(viejo, DateTime.UtcNow.AddDays(-2));
            using SafeFileHandle deOtra = File.OpenHandle(viejo, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            await File.WriteAllBytesAsync(Remoto("b.bin"), Aleatorio(10));

            // Act
            ResultadoComando r = await BajarAsync(Remoto("b.bin"), "b.bin");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.Exists(viejo).Should().BeTrue("lo tiene abierto otra bajada");
        }

        // Un trozo que llega corto (lecturas cortas) no se da por bueno: se repite y el archivo
        // colocado es el exacto.
        [Fact]
        public async Task Bajar_UnTrozoQueLlegaCorto_SeRepiteYElArchivoQuedaExacto()
        {
            // Arrange
            byte[] datos = Aleatorio((6 * Trozo) + 17);
            await File.WriteAllBytesAsync(Remoto("c.bin"), datos);
            int cortados = 0;
            HerramientasSsh h = new(_gestor, Opciones) { EnvolverDestinoPrueba = destino => Interlocked.Increment(ref cortados) <= 2 ? new FlujoCortado(destino, Trozo / 3) : destino };

            // Act
            ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("c.bin"), "c.bin", esperarSegundos: 120).ComoComando();

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "c.bin")).Should().Equal(datos);
        }

        // Un archivo de origen que deja de poder leerse a mitad de la bajada da un error
        // que lo dice, no «el archivo está cambiando».
        [Fact]
        public async Task Bajar_UnOrigenQueDejaDeLeerseAMitad_DaSuPropioError()
        {
            // Arrange
            await File.WriteAllBytesAsync(Remoto("d.bin"), Aleatorio(10 * Trozo));
            HerramientasSsh h = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(250));
            ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("d.bin"), "d.bin", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == r.Id).Bytes > 0, TimeSpan.FromSeconds(30));

            // Act
            File.SetUnixFileMode(Remoto("d.bin"), UnixFileMode.None);
            ResultadoComando fin = await EsperarFinAsync(h, r.Id);
            File.SetUnixFileMode(Remoto("d.bin"), UnixFileMode.UserRead | UnixFileMode.UserWrite);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Error, fin.Salida);
            _ = fin.Salida.Should().NotContain("cambiando");
            if (Via == "exec")
                _ = fin.Salida.Should().Contain("no se pudo leer el archivo de origen");
            _ = File.Exists(Path.Combine(Recepcion, "d.bin")).Should().BeFalse();
        }

        // El archivo remoto cambia (mismo tamaño) mientras se baja: no se coloca nada, el error lo dice y dice una sola vez que
        // lo bajado se conserva (con la ruta del temporal), sin repetirlo; repetir la llamada baja el contenido nuevo.
        [Fact]
        public async Task Bajar_ElRemotoCambiaAMitad_ElErrorDiceUnaVezQueLoBajadoSeConserva()
        {
            // Arrange
            byte[] datos = Aleatorio(6 * Trozo);
            await File.WriteAllBytesAsync(Remoto("t2.bin"), datos);
            HerramientasSsh lenta = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(400));
            ResultadoComando r = await lenta.BajarArchivoAsync(Destino, Remoto("t2.bin"), "t2.bin", timeoutSegundos: 120, esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => lenta.Estado().Transferencias!.Single(t => t.Id == r.Id).Bytes > 0, TimeSpan.FromSeconds(30));

            // Act
            byte[] nuevos = (byte[])datos.Clone();
            for (int i = 5 * Trozo; i < nuevos.Length; i += 1024)
                nuevos[i] ^= 0x5A;
            await File.WriteAllBytesAsync(Remoto("t2.bin"), nuevos);
            ResultadoComando fin = await EsperarFinAsync(lenta, r.Id);
            bool isColocado = File.Exists(Path.Combine(Recepcion, "t2.bin"));
            HerramientasSsh h = Herramientas();
            ResultadoComando segunda = await h.BajarArchivoAsync(Destino, Remoto("t2.bin"), "t2.bin", timeoutSegundos: 600, esperarSegundos: 120).ComoComando();
            if (!segunda.Estado.IsFinal())
                segunda = await EsperarFinAsync(h, segunda.Id);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Error, fin.Salida);
            _ = fin.Salida.Should().Contain("cambió en el servidor mientras se bajaba").And.Contain("Lo bajado se conserva en la bandeja (");
            _ = fin.Salida.Split("se conserva").Length.Should().Be(2, $"dice una sola vez que lo bajado se conserva: {fin.Salida}");
            _ = isColocado.Should().BeFalse("lo que no cuadra con el sha256 del servidor no se coloca");
            _ = segunda.Estado.Should().Be(EstadoPeticionEnum.Completado, segunda.Salida);
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "t2.bin")).Should().Equal(nuevos);
        }

        [Fact]
        public async Task BajadaRelativa_UnSetCwdDuranteLaBajadaNoCambiaDeDondeSeLee()
        {
            // Arrange
            string uno = Remoto("uno");
            string dos = Remoto("dos");
            _ = Directory.CreateDirectory(uno);
            _ = Directory.CreateDirectory(dos);
            byte[] datos = Aleatorio(12 * Trozo);
            await File.WriteAllBytesAsync(Path.Combine(uno, "b.bin"), datos);
            await File.WriteAllBytesAsync(Path.Combine(dos, "b.bin"), Aleatorio(12 * Trozo));
            HerramientasSsh lenta = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(200));
            _ = await lenta.FijarDirectorioAsync(Destino, uno);
            ResultadoComando r = await lenta.BajarArchivoAsync(Destino, "b.bin", "b.bin", esperarSegundos: 0).ComoComando();

            // Act
            _ = await lenta.FijarDirectorioAsync(Destino, dos);
            ResultadoComando fin = await EsperarFinAsync(lenta, r.Id);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "b.bin")).Should().Equal(datos);
        }

        // '~' y '~/…' son el directorio de la cuenta en passwd también en las transferencias. Solo se lee: un
        // archivo que no existe en el directorio personal, cuyo error lleva la ruta expandida.
        [Fact]
        public async Task BajadaConTilde_ElErrorLlevaLaRutaExpandida()
        {
            // Arrange
            string nombre = $".ns_tilde_no_existe_{Guid.NewGuid():N}";
            string home = _sshd.HomePruebas;

            // Act
            Func<Task> bajar = () => BajarAsync("~/" + nombre, "t.bin");

            // Assert
            _ = (await bajar.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain($"{home}/{nombre}").And.NotContain("~/");
        }
    }
}

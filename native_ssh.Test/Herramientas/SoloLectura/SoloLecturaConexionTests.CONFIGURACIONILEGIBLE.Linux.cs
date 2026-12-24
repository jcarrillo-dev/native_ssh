using System.Net;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Una configuración que ssh se salta sin avisar: con '-F', un directorio (el ssh de Windows sí da un error).
    public sealed partial class SoloLecturaConexionTests
    {
        [Fact]
        public async Task EntradaConElAlias_SshSeSaltaSuConfiguracion_SeRechazaYDicePorQue()
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            File.Delete(ConfiguracionPrueba);
            _ = Directory.CreateDirectory(ConfiguracionPrueba);
            HerramientasSsh herramientas = Crear("prod", isEnSesionConDnsFalso: true);

            // Act
            string? alHostName = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");
            string alMarcar = (await FluentActions.Awaiting(() => herramientas.ActivarSoloLectura("prod")).Should().ThrowAsync<NativeSshException>()).Which.Message;
            string leido = await herramientas.LeerArchivoAsync("ana@10.0.0.5", "/etc/hostname");
            string info = await herramientas.InformarHerramientaAsync("ana@10.0.0.5", detalle: true);

            // Assert
            string motivo = $"'{ConfiguracionPrueba}' es un directorio, y ssh se lo salta sin avisar";
            _ = alHostName.Should().Be(DestinosSoloLectura.MensajeNoComprobado("ana@10.0.0.5:22", "ssh_exec", "prod", isErrorConfiguracion: true, incidencia: motivo))
                .And.Contain($"(no se pudo leer la entrada prod con la configuración de ssh: {motivo})").And.Contain("NATIVE_SSH_CONFIG_SSH=none");
            _ = alMarcar.Should().StartWith($"'{ConfiguracionPrueba}' es un directorio").And.EndWith("No se ha marcado nada.");
            _ = leido.Should().Contain("hola");
            _ = info.Should().Contain($"no se pudo comprobar (no se pudo leer la entrada prod con la configuración de ssh: {motivo}; ", "el DNS no tiene la culpa");
        }

        // Al arrancar, alguien guardaba el archivo mientras ssh lo leía (el Match exec le añade una línea, solo la primera vez), y
        // esa lectura no vale. Se repite sola, sin esperar a que nadie escriba nada.
        [Fact]
        public async Task EntradaConElAlias_ElArchivoCambiabaAlArrancar_SeProtegeSinEsperarAUnaEscritura()
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            File.WriteAllText(ConfiguracionPrueba, $"Match exec \"mkdir {_directorio}/visto && echo >> {ConfiguracionPrueba}\"\nHost prod\n  HostName 10.0.0.5\n");
            RelojManual reloj = new();
            HerramientasSsh herramientas = Crear("prod", reloj: reloj);
            await EsperasPrueba.EsperarHastaAsync(() => reloj.Plazos.Length == 1, Limite);
            reloj.Avanzar(TimeSpan.FromSeconds(1));
            await _soloLectura!.RepeticionAlArrancar!.WaitAsync(Limite);
            File.WriteAllText(ConfiguracionPrueba, "");

            // Act
            string? alHostName = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");

            // Assert
            _ = alHostName.Should().Be(HerramientasSsh.MensajeSoloLectura("ana@10.0.0.5:22", "ssh_exec"));
        }
    }
}

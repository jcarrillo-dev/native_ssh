using System.Net;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // La entrada 'prod' es un alias que lleva a 10.0.0.5, y ese nombre existe también en el DNS, con otra dirección. Si ssh no lee su
    // configuración, o la lee a medias, no lo dice: 'prod' sale como 'prod', y las escrituras a 10.0.0.5 pasaban.
    public sealed partial class SoloLecturaConexionTests
    {
        private string ConfiguracionPrueba => Path.Combine(_directorio, "config");

        // El archivo a medio guardar, o con el alias en un Include que falta: la entrada sigue valiendo por el servidor al que llevaba,
        // además de por su nombre. También si le da otro HostName: valen los dos.
        [Theory]
        [InlineData("")]
        [InlineData("Host prod\n")]
        [InlineData("Include /no-existe-ns/*\n")]
        public async Task EntradaConElAlias_LaConfiguracionDejaDeDarSuHostName_SigueProtegido(string sinHostName)
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            HerramientasSsh herramientas = Crear("prod");
            static bool[] isRechazado(params string?[] rechazos) => Array.ConvertAll(rechazos, r => r is not null);

            // Act
            string? antes = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");
            File.WriteAllText(ConfiguracionPrueba, sinHostName);
            string? alHostName = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");
            string? alDelDns = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.99");
            string? aOtro = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.7");
            File.WriteAllText(ConfiguracionPrueba, "Host prod\n  HostName 10.0.0.6\n");
            string? conOtroHostName = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.6");
            string? alAnterior = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");
            File.WriteAllText(ConfiguracionPrueba, sinHostName);
            string? alUltimo = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.6");
            string? aOtroAlFinal = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.7");

            // Assert
            _ = isRechazado(antes, alHostName, alDelDns, aOtro).Should().Equal(true, true, true, false);
            _ = alHostName.Should().Be(HerramientasSsh.MensajeSoloLectura("ana@10.0.0.5:22", "ssh_exec"));
            _ = isRechazado(conOtroHostName, alAnterior, alUltimo, aOtroAlFinal).Should().Equal(true, true, true, false);
        }

        // En un encargo de solo lectura puede no haber ninguna escritura antes de que el archivo se quede a medias: basta con haber arrancado.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EntradaConElAlias_SinNingunaEscrituraAntes_SigueProtegido(bool isConLectura)
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            HerramientasSsh herramientas = Crear("prod");
            await (_soloLectura!.LecturaAlArrancar ?? Task.CompletedTask).WaitAsync(Limite);
            string leido = isConLectura ? await herramientas.LeerArchivoAsync("ana@10.0.0.5", "/etc/hostname") : "hola";
            File.WriteAllText(ConfiguracionPrueba, "");

            // Act
            string? alHostName = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");
            string? aOtro = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.7");

            // Assert
            _ = leido.Should().Contain("hola");
            _ = alHostName.Should().Be(HerramientasSsh.MensajeSoloLectura("ana@10.0.0.5:22", "ssh_exec"));
            _ = aOtro.Should().BeNull();
        }

        // La respuesta a ssh_logs con systemd, para la cabecera y para el cuerpo.
        private static RespuestaFalsa? LogsDeSystemd(string comando)
        {
            const string Aguja = "__NS_LOGS_";
            int inicio = comando.IndexOf(Aguja, StringComparison.Ordinal);
            return inicio < 0 ? null
                : new($"{comando[inicio..(inicio + Aguja.Length + 32)]}__\nsystemd={B64("si")}\njournalctl={B64("/usr/bin/journalctl")}\nsystemctl={B64("/usr/bin/systemctl")}\njournal={B64("systemd-journal")}\nfin={B64("si")}\n");
        }

        // Con native_ssh en marcha, el alias pasa a otro servidor. Lo ven también las que no escriben, vayan al servidor que vayan:
        // si el archivo se queda a medias después, el nuevo sigue protegido sin que nadie haya intentado escribir en él.
        [Theory]
        [InlineData("ssh_set_cwd")]
        [InlineData("ssh_info")]
        [InlineData("ssh_logs")]
        [InlineData("ssh_status")]
        public async Task EntradaConElAlias_SuServidorNuevoVistoSinEscribir_SigueProtegido(string herramienta)
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            _guionExtra = LogsDeSystemd;
            HerramientasSsh herramientas = Crear("prod");
            await _soloLectura!.LecturaAlArrancar!.WaitAsync(Limite);
            _ = await herramientas.LeerArchivoAsync("prod", "/etc/hostname");
            File.WriteAllText(ConfiguracionPrueba, "Host prod\n  HostName 10.0.0.6\nHost web\n  HostName 10.0.0.7\n");

            // Act
            if (herramienta == "ssh_status")
                _ = herramientas.Estado();
            else
                await LlamarHerramienta(herramientas, herramienta);
            File.WriteAllText(ConfiguracionPrueba, "");
            string? alNuevo = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.6");

            // Assert
            _ = alNuevo.Should().Be(HerramientasSsh.MensajeSoloLectura("ana@10.0.0.6:22", "ssh_exec"));
        }

        // Marcado con el archivo a medias, 'prod' es el del DNS, y se nota en que la respuesta no nombra su servidor. Con el archivo
        // ya entero, la misma llamada lo nombra y lo protege.
        [Fact]
        public async Task SetReadonly_RepetidoConElArchivoYaEntero_NombraSuServidorYLoProtege()
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            string entero = File.ReadAllText(ConfiguracionPrueba);
            File.WriteAllText(ConfiguracionPrueba, "");
            HerramientasSsh herramientas = Crear("", isEnSesionConDnsFalso: true);

            // Act
            string? aMedias = (await herramientas.ActivarSoloLectura("prod")).Mensaje;
            File.WriteAllText(ConfiguracionPrueba, entero);
            string? repetida = (await herramientas.ActivarSoloLectura("prod")).Mensaje;
            string? alServidor = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");

            // Assert
            _ = aMedias.Should().Contain("para prod (cualquier usuario y puerto)");
            _ = repetida.Should().Contain("para prod, 10.0.0.5 (cualquier usuario y puerto)");
            _ = alServidor.Should().Be(DestinosSoloLectura.MensajeSoloLectura("ana@10.0.0.5:22", "ssh_exec", isActivado: true));
        }
    }
}

using System.Linq;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Sin el programa ssh no se sabe a qué servidor lleva una entrada que es un alias. 'prod' lleva a 10.0.0.5 y existe también en el
    // DNS, con otra dirección: comparada tal cual, la entrada protegía a 10.0.0.99, y las escrituras a 10.0.0.5 pasaban. Faltaba con
    // que ssh no estuviera un momento (una actualización de OpenSSH), y así seguía hasta reiniciar.
    public sealed partial class SoloLecturaConexionTests
    {
        private string ProgramaSshPrueba => Path.Combine(_directorio, "ssh");

        private void PonerSsh() =>
            File.CreateSymbolicLink(ProgramaSshPrueba, (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin").Split(':').Select(d => Path.Combine(d, "ssh")).First(File.Exists));

        [Fact]
        public async Task EntradaConElAlias_SshFaltaUnMomento_SuHostNameSigueProtegido()
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            PonerSsh();
            HerramientasSsh herramientas = Crear("prod", binarioSsh: ProgramaSshPrueba);

            // Act
            string? antes = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");
            File.Delete(ProgramaSshPrueba);
            string? mientras = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");
            PonerSsh();
            string? despues = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");
            int conexiones = _fabrica.Conexiones;
            string? otro = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.7");

            // Assert
            string rechazo = HerramientasSsh.MensajeSoloLectura("ana@10.0.0.5:22", "ssh_exec");
            _ = antes.Should().Be(rechazo);
            _ = mientras.Should().Contain("ya no está");
            _ = despues.Should().Be(rechazo);
            _ = conexiones.Should().Be(0);
            _ = otro.Should().BeNull("a los demás destinos se escribe como siempre");
        }

        // Sin ssh desde el arranque tampoco se da por buena, y se dice cómo salir de ahí. En ssh_status, sin saberse (null), no como
        // un destino en el que se puede escribir. Instalado después, vale sin reiniciar.
        [Fact]
        public async Task EntradaConElAlias_SinSshDesdeElArranque_SeRechazaHastaQueSeInstala()
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            HerramientasSsh herramientas = Crear("prod", binarioSsh: ProgramaSshPrueba);
            _ = await herramientas.LeerArchivoAsync("ana@10.0.0.5", "/etc/hostname");

            // Act
            string? sinInstalar = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");
            string? otroSinInstalar = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.7");
            bool? enEstado = herramientas.Estado().Sesiones.Should().ContainSingle().Which.IsSoloLectura;
            string info = await herramientas.InformarHerramientaAsync("ana@10.0.0.5", detalle: true);
            PonerSsh();
            string? instalado = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");
            string? otroInstalado = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.7");

            // Assert
            _ = sinInstalar.Should().Be(DestinosSoloLectura.MensajeNoComprobado("ana@10.0.0.5:22", "ssh_exec", "prod", isErrorConfiguracion: true))
                .And.Contain("si falta el programa ssh, instalar el cliente de OpenSSH").And.Contain("NATIVE_SSH_CONFIG_SSH=none");
            _ = otroSinInstalar.Should().Be(DestinosSoloLectura.MensajeNoComprobado("ana@10.0.0.7:22", "ssh_exec", "prod", isErrorConfiguracion: true));
            _ = enEstado.Should().BeNull();
            _ = info.Should().Contain("no se pudo comprobar (no se pudo leer la entrada prod con la configuración de ssh (ssh -G); ");
            _ = instalado.Should().Be(HerramientasSsh.MensajeSoloLectura("ana@10.0.0.5:22", "ssh_exec"));
            _ = otroInstalado.Should().BeNull();
        }

        // La lectura del arranque falló porque faltaba ssh. Se repite sola: el archivo que se vacía después, sin que nadie haya escrito nada
        // entretanto, no deja a su servidor sin proteger.
        [Fact]
        public async Task EntradaConElAlias_SshAparecePocoDespuesDeArrancar_SeProtegeSinEsperarAUnaEscritura()
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            RelojManual reloj = new();
            HerramientasSsh herramientas = Crear("prod", binarioSsh: ProgramaSshPrueba, reloj: reloj);
            await EsperasPrueba.EsperarHastaAsync(() => reloj.Plazos.Length == 1, Limite);
            PonerSsh();
            reloj.Avanzar(TimeSpan.FromSeconds(1));
            await _soloLectura!.RepeticionAlArrancar!.WaitAsync(Limite);
            File.WriteAllText(ConfiguracionPrueba, "");

            // Act
            string? alHostName = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.5");
            string? aOtro = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.7");

            // Assert
            _ = alHostName.Should().Be(HerramientasSsh.MensajeSoloLectura("ana@10.0.0.5:22", "ssh_exec"));
            _ = aOtro.Should().BeNull();
        }

        // native_ssh se cierra mientras espera para repetirla: acaba sin que pase ese tiempo.
        [Fact]
        public async Task EntradaQueNoSePudoLeerAlArrancar_AlCerrarseNativeSsh_DejaDeRepetirse()
        {
            // Arrange
            RelojManual reloj = new();
            _ = Crear("prod", binarioSsh: ProgramaSshPrueba, reloj: reloj);
            await EsperasPrueba.EsperarHastaAsync(() => reloj.Plazos.Length == 1, Limite);
            Task repeticion = _soloLectura!.RepeticionAlArrancar!;
            bool isAcabadaAntes = repeticion.IsCompleted;

            // Act
            await _gestor!.DisposeAsync();
            Exception? sinAcabar = await Record.ExceptionAsync(() => repeticion.WaitAsync(Limite));

            // Assert
            _ = isAcabadaAntes.Should().BeFalse();
            _ = sinAcabar.Should().BeNull();
        }

        // Ni arrancar ni cerrarse esperan a la lectura, que con un Match exec lento tarda hasta 5 s.
        [Fact]
        public async Task EntradaQueTardaEnLeerseAlArrancar_NiElArranqueNiElCierreLaEsperan()
        {
            // Arrange
            _ = DestinosSoloLectura.TryParsear("prod", out DestinosSoloLectura destinos, out string? error, ResolverFalso).Should().BeTrue(error);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = destinos };
            using ManualResetEventSlim sigue = new();
            try
            {
                // Act
                _gestor = await Task.Run(() => new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorQueEspera(sigue))).WaitAsync(Limite);
                await _gestor.DisposeAsync().AsTask().WaitAsync(Limite);

                // Assert
                _ = destinos.LecturaAlArrancar!.IsCompleted.Should().BeFalse();
            }
            finally
            {
                sigue.Set();
                await (destinos.LecturaAlArrancar ?? Task.CompletedTask).WaitAsync(Limite);
            }
        }

        private sealed class ResolutorQueEspera(ManualResetEventSlim sigue) : IResolutorDestino
        {
            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) => destino;

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto)
            {
                sigue.Wait();
                return null;
            }
        }

        // ssh_set_readonly fija el HostName al activarlo: sin poder leerlo, no marca otra máquina en su lugar. '*' no lo necesita.
        [Fact]
        public async Task SetReadonly_SinSsh_NoMarcaNadaYLoDice()
        {
            // Arrange
            _dns["prod"] = IPAddress.Parse("10.0.0.99");
            HerramientasSsh herramientas = Crear("", isEnSesionConDnsFalso: true, binarioSsh: ProgramaSshPrueba);

            // Act
            string error = (await FluentActions.Awaiting(() => herramientas.ActivarSoloLectura("prod")).Should().ThrowAsync<NativeSshException>()).Which.Message;
            string? sinMarcar = await PorQueNoSeEjecuta(herramientas, "ana@10.0.0.7");
            bool isTodos = (await herramientas.ActivarSoloLectura("*")).IsHecho;

            // Assert
            _ = error.Should().StartWith("No está el programa").And.EndWith("ssh_set_readonly con '*' marca todos los destinos sin necesitarlo. No se ha marcado nada.");
            _ = sinMarcar.Should().BeNull();
            _ = isTodos.Should().BeTrue();
        }
    }
}

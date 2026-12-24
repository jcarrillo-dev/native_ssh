using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Lo que una llamada comprueba antes de esperar a los ssh_set_cwd en curso no vale después de la espera: el estado de solo
    // lectura con que ssh_info sondea, y el directorio del que parte ssh_set_cwd para decir qué quedó.
    public sealed partial class SoloLecturaConexionTests
    {
        // ssh_info que sondea (refresh): al entrar el destino resolvía a una dirección de solo lectura y, mientras esperaba a un
        // ssh_set_cwd, volvió a resolver a la de su conexión, escribible. El sondeo usa el de después de la espera: no dice
        // «solo lectura: sí» de un destino escribible (antes recibía el de antes de la espera). Mientras 'isUnaVezDeSoloLectura'
        // está armado (hasta que la llamada ya espera), el nombre resuelve a la de solo lectura; después, a la de verdad.
        [Fact]
        public async Task Info_ConSondeo_DestinoQueDejaDeSerDeSoloLecturaMientrasEspera_NoDiceSoloLectura()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            bool isUnaVezDeSoloLectura = false;
            Task<IPAddress[]> Resolver(string nombre, CancellationToken token) =>
                nombre == "ventana.ejemplo" && Volatile.Read(ref isUnaVezDeSoloLectura)
                    ? Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") })
                    : ResolverFalso(nombre, token);

            _ = DestinosSoloLectura.TryParsear("10.0.0.5", out DestinosSoloLectura destinos, out string? errorLista, Resolver).Should().BeTrue(errorLista);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = destinos };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            Task<string> tarea;

            // Act
            // Antes de la espera el nombre resolvía a la dirección protegida; mientras espera deja de hacerlo: lo que cuenta es lo
            // de después (la única comprobación de la llamada).
            using (CambioDirectorio cambio = _gestor.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("ventana.ejemplo").ClaveSesion))
            {
                Volatile.Write(ref isUnaVezDeSoloLectura, true);
                tarea = herramientas.InformarHerramientaAsync("ventana.ejemplo", refresh: true, detalle: true);
                await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando > 0, Limite);
                Volatile.Write(ref isUnaVezDeSoloLectura, false);
                // El ssh_set_cwd simulado se fija: sin la marca, lo que lo esperaba no se enviaría.
                cambio.MarcarFijado();
            }

            string info = await tarea.WaitAsync(Limite);

            // Assert
            _ = info.Should().Contain("solo lectura: no").And.NotContain("solo lectura: sí");
        }

        // Dos ssh_set_cwd seguidos: el segundo parte del directorio que dejó el primero (al que esperó), no del que había cuando
        // entró. Si falla en la validación, el directorio sigue siendo ese, sin decir que otra llamada lo cambió.
        [Fact]
        public async Task SetCwd_QueFallaTrasEsperarAOtro_NoDiceQueOtraLlamadaLoCambio()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            _guionExtra = comando => comando.Contains("ruta='/srv/no_existe'", StringComparison.Ordinal) ? new RespuestaFalsa("Error: la ruta no existe: /srv/no_existe\n", 1) : null;
            Task<Exception?> segundo;

            // Act
            using (_gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion))
            {
                segundo = Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync("web", "/srv/no_existe"));
                _gestor.ObtenerSesion("web").FijarDirectorio("/srv/primero");
            }

            Exception? error = await segundo.WaitAsync(Limite);

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().EndWith("El directorio de trabajo sigue siendo /srv/primero.").And.NotContain("Mientras tanto");
        }

        // Por el canal exec de un destino de solo lectura, el error del script (la ruta citada) tampoco se pega a la frase que
        // sigue: acaba en punto antes de lo que pasa con el directorio de trabajo.
        [Fact]
        public async Task SetCwd_RutaQueNoExiste_LaRutaCitadaAcabaEnPuntoAntesDeLoQueSigue()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("");
            _guionExtra = comando => comando.Contains("ruta='/srv/no_existe'", StringComparison.Ordinal) ? new RespuestaFalsa("Error: la ruta no existe: /srv/no_existe\n", 1) : null;

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync("web", "/srv/no_existe")).WaitAsync(Limite);

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("la ruta no existe: /srv/no_existe. El directorio de trabajo ");
        }

        // Lo mismo con la fijación que V rechaza (993): el directorio de native_ssh sigue siendo el que dejó el primero, sin
        // «mientras tanto» (antes, con el export sin confirmar, decía que el del shell no estaba confirmado; ya no hay nada que
        // confirmar en el shell).
        [Fact]
        public async Task SetCwd_FijacionRechazadaTrasEsperarAOtro_DiceQueSigueElQueDejoElOtro()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            _guionExtra = comando => comando == ConexionFalsa.ComandoFijacion && CanalFalso.DirectorioEnCurso == "/srv/rechazada" ? new RespuestaFalsa(string.Empty, 0, CodigoInicio: MarcadorFin.CodigoFueraDelDirectorio) : null;
            Task<Exception?> segundo;

            // Act
            using (_gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion))
            {
                segundo = Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync("web", "/srv/rechazada"));
                _gestor.ObtenerSesion("web").FijarDirectorio("/srv/primero");
            }

            Exception? error = await segundo.WaitAsync(Limite);

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha cambiado el directorio de trabajo: ").And.Contain("El directorio de trabajo sigue siendo /srv/primero. Los comandos siguientes se ejecutan en él.").And.NotContain("Mientras tanto");
        }

        // Con la fijación que V rechaza y otra llamada que de verdad cambia el directorio mientras tanto (un ssh_set_cwd sin
        // shell): dice cuál es ahora, sin «el shell puede haber pasado ya a … repite ssh_set_cwd» (antes, con el export sin
        // confirmar, que el comando siguiente volvía a fijar el nuevo).
        [Fact]
        public async Task SetCwd_FijacionRechazadaConOtroCambioEnMedio_DiceCualEsAhora()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            _guionExtra = comando =>
            {
                if (comando != ConexionFalsa.ComandoFijacion || CanalFalso.DirectorioEnCurso != "/srv/rechazada")
                    return null;

                _gestor!.ObtenerSesion("web").FijarDirectorio("/srv/otro");
                return new RespuestaFalsa(string.Empty, 0, CodigoInicio: MarcadorFin.CodigoFueraDelDirectorio);
            };

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync("web", "/srv/rechazada"));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha cambiado el directorio de trabajo: ").And.Contain("Mientras tanto otra llamada cambió el directorio de trabajo: ahora es /srv/otro.")
                .And.NotContain("puede haber pasado ya");
        }

        // ssh_set_cwd sin sesión al entrar y con el solo lectura sin comprobar, mientras otra llamada abre una sesión y
        // ssh_disconnect la cierra: el error dice que se cerró, no que el directorio sigue siendo $HOME.
        [Fact]
        public async Task SetCwd_SinSesion_SinComprobar_CerradaEnMedio_DiceQueSeCerro()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("fantasma");
            Task<Exception?> fijar;

            // Act
            using (_gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion))
            {
                fijar = Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync("web", "/srv"));
                _ = await herramientas.LeerArchivoAsync("web", "/etc/hostname");
                _ = await _gestor.DesconectarAsync("web");
            }

            Exception? error = await fijar.WaitAsync(Limite);

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("se cerró mientras tanto (ssh_disconnect)").And.NotContain("sigue siendo $HOME");
        }
    }
}

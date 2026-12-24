using System.Net;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Comun;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Cada vez que la sesión va a abrir un shell (el primero, el que sigue a ssh_reset_shell o el de una conexión rehecha)
    // comprueba antes la dirección de la conexión: en un destino de solo lectura no se abre el login.
    public sealed partial class SoloLecturaConexionTests
    {
        // Con el shell abierto y un comando esperando en la cola, el destino pasa a solo lectura (ssh_set_readonly) y
        // ssh_reset_shell corta el comando en curso. El comando que esperaba no abre el shell nuevo en el destino ya protegido:
        // se rechaza sin enviarse. El shell seguía abierto (el reset solo lo marca), así que no bastaba con mirar si lo había.
        [Fact]
        public async Task ResetConElShellAbierto_TrasSetReadonly_ElComandoEncoladoNoAbreOtroShell()
        {
            // Arrange
            const string Destino = "ana@10.0.0.9:22";
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            ResultadoComando primero = await herramientas.EjecutarAsync(Destino, "pregunta", esperarSegundos: 0).ComoComando();
            // El comando ya en el shell (no basta con contar líneas recibidas: la apertura del shell envía las suyas antes).
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, primero.Id);
            ResultadoComando segundo = await herramientas.EjecutarAsync(Destino, "touch marca", esperarSegundos: 0).ComoComando();
            _ = segundo.Estado.Should().Be(EstadoPeticionEnum.Encolado);

            // Act
            _ = (await herramientas.ActivarSoloLectura(Destino)).IsHecho.Should().BeTrue();
            _ = herramientas.ReiniciarShell(Destino).IsHecho.Should().BeTrue();
            await _gestor!.BuscarPeticion(primero.Id).Finalizacion.WaitAsync(Limite);
            await _gestor.BuscarPeticion(segundo.Id).Finalizacion.WaitAsync(Limite);
            ResultadoComando resultado = await herramientas.LeerSalidaAsync(segundo.Id).ComoComando();

            // Assert
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = resultado.Aviso.Should().Contain("modo solo lectura");
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(1, "tras el reset no se abre otro login en el destino de solo lectura");
            _ = ComandosEnviados("touch marca").Should().Be(0);
        }

        // Lo mismo con ssh_set_cwd encolado detrás del comando en curso: su validación no abre el shell nuevo; ssh_set_cwd
        // sigue sin shell (un canal exec) y fija el directorio. Sin shell abierto, nada pudo ir por él.
        [Fact]
        public async Task ResetConElShellAbierto_TrasSetReadonly_SetCwdEncoladoNoAbreOtroShell()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            ResultadoComando pregunta = await herramientas.EjecutarAsync("ventana.ejemplo", "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, pregunta.Id);
            Task<ResultadoDirectorioTrabajo> cambio = herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/b");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarSesiones()[0].ComandosEnCola >= 1, Limite);

            // Act
            _ = (await herramientas.ActivarSoloLectura("ana@10.0.0.9:22")).IsHecho.Should().BeTrue();
            _ = herramientas.ReiniciarShell("ventana.ejemplo").IsHecho.Should().BeTrue();
            ResultadoDirectorioTrabajo resultado = await cambio.WaitAsync(Limite);

            // Assert
            _ = resultado.Directorio.Should().Be("/proyecto/b");
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(1, "tras el reset no se abre otro login en el destino de solo lectura");
            _ = _fabrica.Ultima.CanalActual!.IsCerrado.Should().BeTrue("el reset cerró el shell anterior y no se abrió otro");
        }

        // Con el shell abierto, la dirección de la conexión pasa a solo lectura (ssh_set_readonly) con un comando ya en la cola:
        // la sesión lo vuelve a comprobar justo antes de enviarlo y lo rechaza, y el texto lo dice así (no «antes de abrir el
        // shell», que ya estaba abierto).
        [Fact]
        public async Task ConElShellAbierto_LaDireccionPasaASoloLectura_ElComandoEncoladoSeRechazaAntesDeEnviarse()
        {
            // Arrange
            const string Destino = "ana@10.0.0.9:22";
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            ResultadoComando ocupado = await herramientas.EjecutarAsync(Destino, "pregunta", esperarSegundos: 0).ComoComando();
            // El comando ya en el shell: con el shell aún abriéndose, cancelarlo cerraba el canal antes de que el encolado lo
            // viera abierto (la apertura envía sus líneas antes que el comando).
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, ocupado.Id);
            ResultadoComando encolado = await herramientas.EjecutarAsync(Destino, "touch marca", esperarSegundos: 0).ComoComando();

            // Act
            _ = (await herramientas.ActivarSoloLectura(Destino)).IsHecho.Should().BeTrue();
            _ = await herramientas.CancelarAsync(ocupado.Id);
            await _gestor!.BuscarPeticion(encolado.Id).Finalizacion.WaitAsync(Limite);
            ResultadoComando resultado = await herramientas.LeerSalidaAsync(encolado.Id).ComoComando();

            // Assert
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = resultado.Aviso.Should().Contain("así que el comando de ssh_exec no se ha enviado al servidor (la sesión lo volvió a comprobar justo antes de enviarlo).");
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(1);
            _ = ComandosEnviados("touch marca").Should().Be(0);
        }

        // La conexión cae con el shell abierto y la nueva va a la dirección protegida: el comando siguiente no abre el shell en
        // ella.
        [Fact]
        public async Task ConexionRehechaALaProtegida_ElSiguienteComandoNoAbreElShell()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await EjecutarHastaTerminar(herramientas, "ventana.ejemplo")).Estado.Should().Be(EstadoPeticionEnum.Completado);
            _fabrica.Ultima!.Caer();
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");

            // Act
            ResultadoComando exec = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = exec.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = exec.Aviso.Should().Contain("modo solo lectura");
            _ = _fabrica.Conexiones.Should().Be(2);
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(0, "en la conexión nueva, que va a la protegida, no se abre el shell");
        }
    }
}

using System.Linq;
using System.Net;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // ssh_set_cwd sin shell (destino de solo lectura) con el shell ya abierto y comandos en su cola: cada comando corre en el
    // directorio que había cuando se encoló, como si el ssh_set_cwd hubiera ido por el shell (detrás de lo encolado antes).
    public sealed partial class SoloLecturaConexionTests
    {
        // El directorio en que corre un comando (BashFalso.ComandosConDirectorio), va en cada envío.
        private const string ExportA = "[en /proyecto/a]";
        private const string ExportB = "[en /proyecto/b]";
        private const string ExportC = "[en /proyecto/c]";
        // El de lo que no depende del directorio (Peticion.IsDirectorioLibre: las escrituras y colocaciones, con la ruta ya
        // absoluta).
        private const string SinDirectorio = "[en -]";
        // El de la vuelta a $HOME y el de los comandos sin directorio fijado: el $HOME capturado al abrir.
        private const string EnHome = "[en /home/ana]";

        // La fijación de ssh_set_cwd en 'directorio' que el guion está respondiendo (para los ganchos _alRecibir y _guionExtra).
        private static bool IsFijacionEn(string comando, string directorio) =>
            comando == ConexionFalsa.ComandoFijacion && CanalFalso.DirectorioEnCurso == directorio;

        private string EnviadoAlShell(string fragmento) => _fabrica.Ultima!.ComandosConDirectorio.Single(c => c.Contains(fragmento, StringComparison.Ordinal));

        // Shell abierto en /proyecto/a con un comando en curso que espera entrada (lo que deja a los siguientes en la cola).
        private async Task<(HerramientasSsh Herramientas, ResultadoComando Ocupado)> AbrirConComandoEnCursoAsync()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            ResultadoComando ocupado = await herramientas.EjecutarAsync("ventana.ejemplo", "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, ocupado.Id);
            return (herramientas, ocupado);
        }

        // El nombre resuelve un momento a la protegida: ssh_set_cwd va sin shell (un canal exec) y no espera a la cola.
        private async Task FijarSinShellAsync(HerramientasSsh herramientas, string ruta)
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.5");
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", ruta)).Directorio.Should().Be(ruta);
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
        }

        private async Task<ResultadoComando> EncolarAsync(HerramientasSsh herramientas, string comando)
        {
            ResultadoComando encolado = await herramientas.EjecutarAsync("ventana.ejemplo", comando, esperarSegundos: 0).ComoComando();
            _ = encolado.Estado.Should().Be(EstadoPeticionEnum.Encolado);
            return encolado;
        }

        // Un comando que esperaba en la cola cuando ssh_set_cwd fue sin shell corre en el directorio anterior (por el shell,
        // ssh_set_cwd se habría encolado detrás de él); el que se encola después corre en el nuevo.
        [Fact]
        public async Task SetCwdSinShell_LoEncoladoAntesCorreEnElAnteriorYLoDeDespuesEnElNuevo()
        {
            // Arrange
            (HerramientasSsh herramientas, ResultadoComando ocupado) = await AbrirConComandoEnCursoAsync();
            ResultadoComando antes = await EncolarAsync(herramientas, "touch antes");

            // Act
            await FijarSinShellAsync(herramientas, "/proyecto/b");
            ResultadoComando despues = await EncolarAsync(herramientas, "touch despues");
            _ = await herramientas.EnviarEntradaAsync(ocupado.Id, "si");
            await _gestor!.BuscarPeticion(despues.Id).Finalizacion.WaitAsync(Limite);

            // Assert
            _ = _gestor.BuscarPeticion(antes.Id).Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = EnviadoAlShell("touch antes").Should().Be($"{ExportA}\ntouch antes", "se encoló antes del cambio: corre en /proyecto/a");
            _ = EnviadoAlShell("touch despues").Should().Be($"{ExportB}\ntouch despues", "se encoló después del cambio");
        }

        // Dos ssh_set_cwd sin shell con comandos encolados antes, entre ellos y después: cada uno corre en el directorio de
        // cuando se encoló.
        [Fact]
        public async Task SetCwdSinShell_DosCambiosConComandosEncoladosEntreMedias_CadaUnoEnElSuyo()
        {
            // Arrange
            (HerramientasSsh herramientas, ResultadoComando ocupado) = await AbrirConComandoEnCursoAsync();
            ResultadoComando x = await EncolarAsync(herramientas, "touch x");

            // Act
            await FijarSinShellAsync(herramientas, "/proyecto/b");
            ResultadoComando y = await EncolarAsync(herramientas, "touch y");
            await FijarSinShellAsync(herramientas, "/proyecto/c");
            ResultadoComando z = await EncolarAsync(herramientas, "touch z");
            ResultadoComando w = await EncolarAsync(herramientas, "touch w");
            _ = await herramientas.EnviarEntradaAsync(ocupado.Id, "si");
            await _gestor!.BuscarPeticion(w.Id).Finalizacion.WaitAsync(Limite);

            // Assert
            _ = new[] { x, y, z, w }.Select(p => _gestor.BuscarPeticion(p.Id).Estado).Should().AllBeEquivalentTo(EstadoPeticionEnum.Completado);
            _ = EnviadoAlShell("touch x").Should().Be($"{ExportA}\ntouch x");
            _ = EnviadoAlShell("touch y").Should().Be($"{ExportB}\ntouch y");
            _ = EnviadoAlShell("touch z").Should().Be($"{ExportC}\ntouch z");
            _ = EnviadoAlShell("touch w").Should().Be($"{ExportC}\ntouch w", "también se encoló tras el segundo cambio");
        }

        // Tras ssh_set_cwd sin shell, ssh_reset_shell (con el destino ya escribible) abre un shell nuevo, que no recibe ningún
        // directorio al abrirse: lo que se encoló antes del cambio corre en el anterior, y lo de después en el nuevo.
        [Fact]
        public async Task SetCwdSinShell_ResetConLoEncoladoAntes_CorreEnElAnteriorAunqueElShellSeaNuevo()
        {
            // Arrange
            (HerramientasSsh herramientas, ResultadoComando ocupado) = await AbrirConComandoEnCursoAsync();
            _ = await EncolarAsync(herramientas, "touch antes");

            // Act
            await FijarSinShellAsync(herramientas, "/proyecto/b");
            ResultadoComando despues = await EncolarAsync(herramientas, "touch despues");
            _ = herramientas.ReiniciarShell("ventana.ejemplo").IsHecho.Should().BeTrue();
            await _gestor!.BuscarPeticion(ocupado.Id).Finalizacion.WaitAsync(Limite);
            await _gestor.BuscarPeticion(despues.Id).Finalizacion.WaitAsync(Limite);

            // Assert
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(2);
            _ = _fabrica.Ultima.CanalActual!.Capturas.Should().ContainSingle().Which.Should().NotContain("__NS_CWD", "el directorio no vive en el shell");
            _ = EnviadoAlShell("touch antes").Should().Be($"{ExportA}\ntouch antes", "se encoló antes del cambio");
            _ = EnviadoAlShell("touch despues").Should().Be($"{ExportB}\ntouch despues", "se encoló después del cambio");
        }

        // Un comando ya compuesto (y retenido al enviarse) cuando ssh_set_cwd va sin shell corre en el anterior: llegó antes. El
        // siguiente corre en el nuevo.
        [Fact]
        public async Task SetCwdSinShell_ComandoRetenidoAlEnviarse_VaAlAnteriorYElSiguienteAlNuevo()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            using ManualResetEventSlim retencion = new(false);
            _fabrica.Ultima!.CanalActual!.RetenerEscrituras(retencion);
            ResultadoComando primero = await herramientas.EjecutarAsync("ventana.ejemplo", "touch primero", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.Ultima.CanalActual.EscriturasRetenidas == 1, Limite);

            // Act
            await FijarSinShellAsync(herramientas, "/proyecto/b");
            retencion.Set();
            await _gestor!.BuscarPeticion(primero.Id).Finalizacion.WaitAsync(Limite);
            ResultadoComando siguiente = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = EnviadoAlShell("touch primero").Should().Be($"{ExportA}\ntouch primero");
            _ = EnviadoAlShell("touch marca").Should().Be($"{ExportB}\ntouch marca");
        }

        // Sin shell (la conexión va a un destino de solo lectura: la validación va por un canal exec), el error del script tampoco
        // pega la ruta citada a la frase que sigue: acaba en punto.
        [Fact]
        public async Task SetCwdSinShell_RutaQueNoExiste_LaRutaCitadaAcabaEnPuntoAntesDeLoQueSigue()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _guionExtra = comando => comando.Contains("ruta='/srv/no_existe'", StringComparison.Ordinal) ? new RespuestaFalsa("Error: la ruta no existe: /srv/no_existe\n", 1) : null;

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync("ventana.ejemplo", "/srv/no_existe")).WaitAsync(Limite);

            // Assert
            _ = ComandosEnviados("ruta='/srv/no_existe'").Should().Be(1, "precondición: la validación fue al servidor");
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("la ruta no existe: /srv/no_existe. El directorio de trabajo ");
        }

        // Y si la ruta que cita el servidor acaba en un secreto de otra sesión abierta, sale la marca en su lugar, sin un punto
        // pegado detrás. Por la frontera de las respuestas, como lo ve el modelo.
        [Fact]
        public async Task SetCwdSinShell_RutaQueAcabaEnUnSecretoDeOtraSesion_AcabaEnLaMarcaSinPunto()
        {
            // Arrange
            const string SecretoDeOtra = "Secr3toDeOtraK9x7";
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _guionExtra = comando => comando.Contains("ruta='/srv/enlace_ajeno'", StringComparison.Ordinal) ? new RespuestaFalsa($"Error: la ruta no existe: /srv/datos/{SecretoDeOtra}\n", 1) : null;
            _ = _gestor!.ObtenerSesion("ana@otro").Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoDeOtra)).Should().NotBeNull();

            // Act
            Exception? error = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(async () =>
            {
                _ = await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/srv/enlace_ajeno");
                return new CallToolResult();
            })).WaitAsync(Limite);

            // Assert
            _ = ComandosEnviados("ruta='/srv/enlace_ajeno'").Should().Be(1, "precondición: la validación fue al servidor");
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain($"la ruta no existe: /srv/datos/{FiltroPrueba.Marca} El directorio de trabajo ")
                .And.EndWith(FiltroPrueba.AvisoMarca)
                .And.NotContain(SecretoDeOtra);
        }

        // La sesión no sabe a qué dirección está conectada: ssh_set_cwd se rechaza sin cambiar nada, con el texto propio de
        // ssh_set_cwd (no ha enviado nada al shell persistente) y diciendo que la sesión lo comprobó antes de abrir el shell, sin
        // decir que comprobó una dirección que no conoce.
        [Fact]
        public async Task SetCwd_ConexionSinDireccionConocida_SeRechazaConSuTexto()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => null;
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync("ventana.ejemplo", "/srv")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("no se sabe a qué dirección está conectada su sesión")
                .And.Contain("así que ssh_set_cwd no ha enviado nada al shell persistente (la sesión lo comprobó antes de abrir el shell).")
                .And.NotContain("comprobó la dirección");
            _ = _gestor!.ObtenerSesion("ventana.ejemplo").DirectorioTrabajo.Should().BeNull();
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(0);
        }

        // Volver a $HOME con la conexión en la protegida (el nombre resolvía a otra al comprobarlo): la sesión rechaza la vuelta
        // por el shell y ssh_set_cwd sigue sin shell, sin enviar nada.
        [Fact]
        public async Task SetCwd_VueltaAHomeConLaConexionEnLaProtegida_SigueSinShell()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _gestor!.ObtenerSesion("ventana.ejemplo").FijarDirectorio("/proyecto/a");

            // Act
            ResultadoDirectorioTrabajo resultado = await herramientas.FijarDirectorioAsync("ventana.ejemplo", "");

            // Assert
            _ = resultado.Directorio.Should().BeNull();
            _ = _gestor.ObtenerSesion("ventana.ejemplo").DirectorioTrabajo.Should().BeNull();
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(0);
            _ = _fabrica.Ultima.ComandosConDirectorio.Should().BeEmpty("la vuelta a $HOME no se envió");
        }

        // La validación va por el shell (la conexión, a una no protegida) y, antes del export, su dirección pasa a solo lectura
        // (ssh_set_readonly): la sesión rechaza el export y ssh_set_cwd sigue sin shell (lo valida otra vez por un canal exec),
        // en lugar de fallar.
        [Fact]
        public async Task SetCwd_LaDireccionPasaASoloLecturaEntreLaValidacionYElExport_SigueSinShell()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _alRecibir = comando =>
            {
                if (comando.Contains("ruta='/srv'", StringComparison.Ordinal))
                    _ = _opciones!.SoloLecturaEnSesion.TryAnadir("10.0.0.9", out _, "10.0.0.9");
            };

            // Act
            ResultadoDirectorioTrabajo resultado = await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/srv");

            // Assert
            _ = resultado.Directorio.Should().Be("/srv");
            _ = _gestor!.ObtenerSesion("ventana.ejemplo").DirectorioTrabajo.Should().Be("/srv");
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(1, "la validación fue por el shell");
            _ = _fabrica.Ultima.Fijaciones("/srv").Should().Be(0, "la fijación no se envió al shell");
        }

        // El envío del primer comando tras ssh_set_cwd sin shell falla (el servidor cerró el canal): la sesión cierra ese shell
        // y el siguiente comando abre uno nuevo, que no recibe nada al abrirse y corre en el directorio de native_ssh porque lo
        // lleva su envío.
        [Fact]
        public async Task SetCwdSinShell_EnvioFallido_ElShellNuevoCorreEnElDirectorio()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            await FijarSinShellAsync(herramientas, "/proyecto/b");
            _fabrica.Ultima!.CanalActual!.RechazarEscrituras();

            // Act
            ResultadoComando fallido = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");
            ResultadoComando siguiente = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = fallido.Estado.Should().Be(EstadoPeticionEnum.ShellPerdido);
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = _fabrica.Ultima.AperturasShell.Should().Be(2);
            _ = _fabrica.Ultima.CanalActual!.Capturas.Should().ContainSingle().Which.Should().NotContain("__NS_CWD");
            _ = _fabrica.Ultima.ComandosConDirectorio.Should().ContainSingle(c => c.EndsWith("\ntouch marca", StringComparison.Ordinal), "el fallido no llegó al shell")
                .Which.Should().Be($"{ExportB}\ntouch marca");
            _ = _gestor!.ObtenerSesion("ventana.ejemplo").DirectorioTrabajo.Should().Be("/proyecto/b");
        }

        // La validación va por el shell y, antes del export, deja de poder comprobarse si el destino es de solo lectura (una
        // entrada activada que no se resuelve): ssh_set_cwd se rechaza sin cambiar nada y dice que no cambió nada en el shell,
        // no que no le envió nada (la validación ya pasó por él).
        [Fact]
        public async Task SetCwd_SinComprobarJustoAntesDelExport_DiceQueNoCambioNadaEnElShell()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false, isEnSesionConDnsFalso: true);
            _alRecibir = comando =>
            {
                if (comando.Contains("ruta='/srv'", StringComparison.Ordinal))
                    _ = _opciones!.SoloLecturaEnSesion.TryAnadir("fantasma.ejemplo", out _, "fantasma.ejemplo");
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync("ventana.ejemplo", "/srv")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("no se pudo comprobar si es de solo lectura")
                .And.Contain("así que ssh_set_cwd no ha cambiado nada en el shell persistente (la sesión lo volvió a comprobar justo antes de enviarlo).")
                .And.NotContain("no ha enviado nada");
            _ = _gestor!.ObtenerSesion("ventana.ejemplo").DirectorioTrabajo.Should().BeNull();
            _ = _fabrica.Ultima!.Fijaciones("/srv").Should().Be(0, "la fijación no se envió al shell");
        }

        // El primer comando tras ssh_set_cwd sin shell llega roto al shell (otro lector del terminal se comió parte del envío:
        // 997) y no se ejecuta: el siguiente vuelve a llevar el directorio, en el mismo shell.
        [Fact]
        public async Task SetCwdSinShell_EnvioIncompletoDelPrimerComando_ElSiguienteVuelveALlevarElDirectorio()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            await FijarSinShellAsync(herramientas, "/proyecto/b");
            _fabrica.Ultima!.CanalActual!.ComerSiguienteLineaDelBase64();

            // Act
            ResultadoComando roto = await herramientas.EjecutarAsync("ventana.ejemplo", "touch uno", esperarSegundos: 10).ComoComando();
            ResultadoComando siguiente = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = roto.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = roto.Aviso.Should().Contain("El comando NO se ejecutó");
            _ = ComandosEnviados("touch uno").Should().Be(0, "el shell no ejecutó nada del envío roto");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = EnviadoAlShell("touch marca").Should().Be($"{ExportB}\ntouch marca");
            _ = _fabrica.Ultima.AperturasShell.Should().Be(1, "es el mismo shell");
        }

        // El primer comando tras ssh_set_cwd sin shell se cancela y su marcador no llega: el siguiente comando vuelve a llevar
        // el directorio, en el mismo shell (cada envío lleva el suyo).
        [Fact]
        public async Task SetCwdSinShell_PrimerComandoCanceladoSinSuMarcador_ElSiguienteVuelveALlevarElDirectorio()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            await FijarSinShellAsync(herramientas, "/proyecto/b");
            ResultadoComando colgado = await herramientas.EjecutarAsync("ventana.ejemplo", "sin_responder", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => ComandosEnviados("sin_responder") == 1, Limite);

            // Act
            _ = await herramientas.CancelarAsync(colgado.Id);
            await _gestor!.BuscarPeticion(colgado.Id).Finalizacion.WaitAsync(Limite);
            ResultadoComando siguiente = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = _gestor.BuscarPeticion(colgado.Id).Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = EnviadoAlShell("sin_responder").Should().Be($"{ExportB}\nsin_responder");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = EnviadoAlShell("touch marca").Should().Be($"{ExportB}\ntouch marca");
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(1, "es el mismo shell");
        }

        // ssh_set_cwd por el shell: la fijación entra en el directorio nuevo y el comando siguiente también lleva el suyo (el
        // directorio no vive en el shell; antes no lo repetía porque el shell ya lo tenía exportado).
        [Fact]
        public async Task SetCwdPorElShell_LaFijacionYElComandoSiguienteLlevanElNuevo()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            // Act
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/b")).Directorio.Should().Be("/proyecto/b");
            ResultadoComando siguiente = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = _fabrica.Ultima!.Fijaciones("/proyecto/b").Should().Be(1);
            _ = EnviosAlShell(ExportB).Should().Be(2, "la fijación y el comando");
            _ = EnviadoAlShell("touch marca").Should().Be($"{ExportB}\ntouch marca");
        }

        // ssh_set_cwd por el shell a /proyecto/b; mientras se fija, entra una escritura con ruta absoluta (no espera al cambio
        // y no depende del directorio); la fijación termina y la conexión cae; ssh_exec se encola ya con /proyecto/b; otra
        // llamada cambia a /proyecto/c antes de que se abra el shell nuevo. La escritura corre sin directorio y el comando en
        // /proyecto/b: cada cambio de directorio, también por el shell, abre una versión propia.
        [Fact]
        public async Task SetCwdPorElShell_ElComandoEncoladoDespuesLlevaSuDirectorioAunqueUnoAnteriorLleveOtro()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            using ManualResetEventSlim liberarExport = new(false);
            _alRecibir = comando =>
            {
                if (IsFijacionEn(comando, "/proyecto/b"))
                {
                    _ = liberarExport.Wait(Limite);
                    _fabrica.Ultima!.CaerSinCerrarCanal();
                }
            };
            Task<ResultadoDirectorioTrabajo> haciaB = herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/b");
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.Ultima?.Fijaciones("/proyecto/b") == 1, Limite);
            Task<ResultadoEscritura> escrituraAbsoluta = herramientas.EscribirArchivoAsync("ventana.ejemplo", "/tmp/abs.txt", "x");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarSesiones()[0].ComandosEnCola == 1, Limite);
            using SemaphoreSlim reconexion = new(0, 1);
            _fabrica.BloqueoConexion = reconexion;

            // Act
            liberarExport.Set();
            _ = (await haciaB.WaitAsync(Limite)).Directorio.Should().Be("/proyecto/b");
            ResultadoComando enB = await EncolarAsync(herramientas, "pwd_en_b");
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.ConexionesRetenidas == 1, Limite);
            _gestor!.ObtenerSesion("ventana.ejemplo").FijarDirectorio("/proyecto/c");
            _ = reconexion.Release();
            await _gestor.BuscarPeticion(enB.Id).Finalizacion.WaitAsync(Limite);
            _ = await FluentActions.Awaiting(() => escrituraAbsoluta.WaitAsync(Limite)).Should().NotThrowAsync();

            // Assert
            _ = _fabrica.Ultima!.CanalActual!.Capturas.Should().ContainSingle().Which.Should().NotContain("__NS_CWD", "el shell nuevo no recibe ningún directorio");
            _ = EnviadoAlShell("pwd_en_b").Should().Be($"{ExportB}\npwd_en_b", "se encoló después de que ssh_set_cwd fijara /proyecto/b");
            _ = EnviadoAlShell("abs.txt").Should().StartWith(SinDirectorio + "\n", "la ruta es absoluta");
        }
        // El primer ssh_set_cwd de la sesión, por el shell A desde $HOME; mientras se fija, entra una escritura con ruta
        // absoluta; la conexión cae tras la fijación y se abre el shell B. La escritura corre sin directorio y el comando
        // siguiente, de /proyecto/b, corre en /proyecto/b en el shell nuevo: lo lleva su envío, sin depender de lo que hiciera
        // el shell anterior. Antes solo el centinela del shell evitaba que se diera por alineado con la fijación de A.
        [Fact]
        public async Task SetCwdPorElShell_ConexionCaidaTrasLaFijacion_ElShellNuevoCorreCadaComandoEnElSuyo()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            using ManualResetEventSlim liberarExport = new(false);
            _alRecibir = comando =>
            {
                if (IsFijacionEn(comando, "/proyecto/b"))
                {
                    _ = liberarExport.Wait(Limite);
                    _fabrica.Ultima!.CaerSinCerrarCanal();
                }
            };
            Task<ResultadoDirectorioTrabajo> haciaB = herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/b");
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.Ultima?.Fijaciones("/proyecto/b") == 1, Limite);
            ConexionFalsa primera = _fabrica.Ultima!;
            Task<ResultadoEscritura> escrituraAbsoluta = herramientas.EscribirArchivoAsync("ventana.ejemplo", "/tmp/abs.txt", "x");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarSesiones()[0].ComandosEnCola == 1, Limite);

            // Act
            liberarExport.Set();
            _ = (await haciaB.WaitAsync(Limite)).Directorio.Should().Be("/proyecto/b");
            ResultadoComando enB = await herramientas.EjecutarAsync("ventana.ejemplo", "pwd_en_b", esperarSegundos: 0).ComoComando();
            await _gestor!.BuscarPeticion(enB.Id).Finalizacion.WaitAsync(Limite);
            _ = await FluentActions.Awaiting(() => escrituraAbsoluta.WaitAsync(Limite)).Should().NotThrowAsync();

            // Assert
            _ = _fabrica.Ultima.Should().NotBeSameAs(primera, "la conexión cayó tras el export y se abrió otra");
            _ = _fabrica.Ultima!.CanalActual!.Capturas.Should().ContainSingle().Which.Should().NotContain("__NS_CWD", "el shell nuevo no recibe ningún directorio");
            _ = EnviadoAlShell("abs.txt").Should().StartWith(SinDirectorio + "\n", "la ruta es absoluta");
            _ = _gestor.BuscarPeticion(enB.Id).Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = EnviadoAlShell("pwd_en_b").Should().Be($"{ExportB}\npwd_en_b", "se encoló tras fijar /proyecto/b");
        }

        // ssh_set_cwd por el shell X a /proyecto/b con una instantánea anterior (/proyecto/a, la de una llamada en curso);
        // ssh_reset_shell abre el shell Y, y la petición de esa llamada corre en /proyecto/a (su instantánea). El comando
        // siguiente, de /proyecto/b, corre en /proyecto/b: cada envío lleva el suyo.
        [Fact]
        public async Task SetCwdPorElShell_TrasResetYUnaPeticionConInstantaneaAnterior_ElSiguienteLlevaElNuevo()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            // Una lectura conecta a 10.0.0.9 sin abrir el shell; el cambio sin shell no cambia la dirección de esa conexión.
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "/etc/hostname");
            await FijarSinShellAsync(herramientas, "/proyecto/a");
            InstantaneaDirectorio enA = _gestor!.ObtenerSesion("ventana.ejemplo").TomarInstantaneaDirectorio();
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/b")).Directorio.Should().Be("/proyecto/b");
            _ = herramientas.ReiniciarShell("ventana.ejemplo").IsHecho.Should().BeTrue();

            // Act
            Peticion deLaLlamada = _gestor.Ejecutar(_gestor.Atar("ventana.ejemplo"), "touch viejo", TimeSpan.FromSeconds(30), instantanea: enA);
            await deLaLlamada.Finalizacion.WaitAsync(Limite);
            ResultadoComando siguiente = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = deLaLlamada.Estado.Should().Be(EstadoPeticionEnum.Completado, deLaLlamada.Aviso);
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(2, "ssh_reset_shell abre otro shell");
            _ = EnviadoAlShell("touch viejo").Should().Be($"{ExportA}\ntouch viejo", "es de la instantánea de /proyecto/a");
            _ = EnviadoAlShell("touch marca").Should().Be($"{ExportB}\ntouch marca", "se encoló con /proyecto/b");
        }

        // ssh_set_cwd por el shell a /proyecto/b; mientras la fijación está en el shell, entran una escritura con ruta absoluta
        // (no espera al cambio y no depende del directorio) y un comando que no espera al cambio (por HTTP no hay barrera de
        // llegadas: se encola con /proyecto/a). El comando corre en /proyecto/a (lo encolado antes del cambio corre en
        // el anterior), la escritura sin directorio y el comando siguiente, ya de /proyecto/b, en /proyecto/b. Todo en el mismo
        // shell.
        [Fact]
        public async Task SetCwdPorElShell_LoEncoladoDuranteElExportCorreEnElAnteriorYElSiguienteEnElNuevo()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            using ManualResetEventSlim liberarExport = new(false);
            _alRecibir = comando =>
            {
                if (IsFijacionEn(comando, "/proyecto/b"))
                    _ = liberarExport.Wait(Limite);
            };
            Task<ResultadoDirectorioTrabajo> haciaB = herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/b");
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.Ultima?.Fijaciones("/proyecto/b") == 1, Limite);
            Task<ResultadoEscritura> escrituraAbsoluta = herramientas.EscribirArchivoAsync("ventana.ejemplo", "/tmp/abs.txt", "x");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarSesiones()[0].ComandosEnCola == 1, Limite);
            Peticion durante = _gestor!.Ejecutar("ventana.ejemplo", "touch durante", TimeSpan.FromSeconds(30));
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarSesiones()[0].ComandosEnCola == 2, Limite);

            // Act
            liberarExport.Set();
            _ = (await haciaB.WaitAsync(Limite)).Directorio.Should().Be("/proyecto/b");
            _ = await escrituraAbsoluta.WaitAsync(Limite);
            await durante.Finalizacion.WaitAsync(Limite);
            ResultadoComando siguiente = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = durante.Estado.Should().Be(EstadoPeticionEnum.Completado, durante.Aviso);
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(1, "es el mismo shell");
            _ = EnviadoAlShell("abs.txt").Should().StartWith(SinDirectorio + "\n", "la ruta es absoluta");
            _ = EnviadoAlShell("touch durante").Should().Be($"{ExportA}\ntouch durante", "se encoló con /proyecto/a, antes de que terminara la fijación");
            _ = EnviadoAlShell("touch marca").Should().Be($"{ExportB}\ntouch marca");
        }

        // Lo mismo con ssh_set_cwd("") por el shell: el comando encolado durante el restablecimiento corre en /proyecto/a, la
        // escritura absoluta sin directorio y el comando siguiente en el $HOME capturado.
        [Fact]
        public async Task SetCwdResetPorElShell_LoEncoladoDuranteElResetCorreEnElAnteriorYElSiguienteEnHome()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            using ManualResetEventSlim liberarReset = new(false);
            _alRecibir = comando =>
            {
                if (IsFijacionEn(comando, "/home/ana"))
                    _ = liberarReset.Wait(Limite);
            };
            Task<ResultadoDirectorioTrabajo> haciaHome = herramientas.FijarDirectorioAsync("ventana.ejemplo", "");
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.Ultima?.Fijaciones("/home/ana") == 1, Limite);
            Task<ResultadoEscritura> escrituraAbsoluta = herramientas.EscribirArchivoAsync("ventana.ejemplo", "/tmp/abs.txt", "x");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarSesiones()[0].ComandosEnCola == 1, Limite);
            Peticion durante = _gestor!.Ejecutar("ventana.ejemplo", "touch durante", TimeSpan.FromSeconds(30));
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarSesiones()[0].ComandosEnCola == 2, Limite);

            // Act
            liberarReset.Set();
            _ = (await haciaHome.WaitAsync(Limite)).Directorio.Should().BeNull();
            _ = await escrituraAbsoluta.WaitAsync(Limite);
            await durante.Finalizacion.WaitAsync(Limite);
            ResultadoComando siguiente = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = durante.Estado.Should().Be(EstadoPeticionEnum.Completado, durante.Aviso);
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(1, "es el mismo shell");
            _ = EnviadoAlShell("abs.txt").Should().StartWith(SinDirectorio + "\n", "la ruta es absoluta");
            _ = EnviadoAlShell("touch durante").Should().Be($"{ExportA}\ntouch durante", "se encoló con /proyecto/a, antes de que terminara la vuelta");
            _ = EnviadoAlShell("touch marca").Should().Be($"{EnHome}\ntouch marca");
        }

        // ssh_set_cwd("") por el shell: el comando siguiente corre en el $HOME capturado (lo lleva su envío; antes no
        // repetía la vuelta porque el shell ya tenía la variable vacía).
        [Fact]
        public async Task SetCwdResetPorElShell_ElComandoSiguienteCorreEnHome()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            // Act
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "")).Directorio.Should().BeNull();
            ResultadoComando siguiente = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = EnviadoAlShell("touch marca").Should().Be($"{EnHome}\ntouch marca");
        }

        // La vuelta a $HOME por el shell es una fijación sin programa ('(( 1 ))') con el $HOME capturado como esperado: E entra
        // en él y V lo comprueba. Nada en el shell que cambie o compruebe una variable (antes, el 'unset' de __NS_CWD,
        // el 'cd' y la lectura de vuelta, que podían fallar con la variable ya vacía).
        [Fact]
        public async Task SetCwdResetPorElShell_LaVueltaEsUnaFijacionEnElHomeSinOrdenes()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            // Act
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "")).Directorio.Should().BeNull();

            // Assert
            _ = _fabrica.Ultima!.ComandosConDirectorio.Last().Should().Be(ConexionFalsa.EnvioFijacion("/home/ana"));
            _ = _fabrica.Ultima.Fijaciones("/home/ana").Should().Be(1);
            _ = _fabrica.Ultima.Comandos.Should().NotContain(c => c.Contains("__NS_CWD=", StringComparison.Ordinal) || c.Contains("unset", StringComparison.Ordinal));
        }

        // La vuelta a $HOME que V rechaza (el shell no quedó en el $HOME capturado: 993): no se ejecutó, ssh_set_cwd falla con
        // la causa de V y lo que sigue, C# sigue en /proyecto/a y el comando siguiente corre ahí. Sustituye a la del 'unset' que
        // fallaba (__NS_CWD de solo lectura), que ya no existe.
        [Fact]
        public async Task SetCwdResetPorElShell_RechazadaPorV_NoCambiaNadaYElSiguienteCorreEnElDeNativeSsh()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            _guionExtra = comando => IsFijacionEn(comando, "/home/ana")
                ? new RespuestaFalsa(string.Empty, 0, CodigoInicio: MarcadorFin.CodigoFueraDelDirectorio)
                : null;

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync("ventana.ejemplo", "")).Should().ThrowAsync<NativeSshException>()).Which;
            ResultadoComando siguiente = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = error.Message.Should().StartWith("No se ha cambiado el directorio de trabajo: el shell no quedó en $HOME («/home/ana»)")
                .And.Contain("El directorio de trabajo sigue siendo /proyecto/a. Los comandos siguientes se ejecutan en él.");
            _ = _gestor!.ObtenerSesion("ventana.ejemplo").DirectorioTrabajo.Should().Be("/proyecto/a");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = EnviadoAlShell("touch marca").Should().Be($"{ExportA}\ntouch marca");
        }

        // Un comando que entra en la cola sin esperar al cambio (por HTTP no hay barrera de llegadas) mientras la fijación de
        // ssh_set_cwd está en el shell: corre en /proyecto/a y se cancela sin que llegue su marcador. El comando siguiente, de
        // /proyecto/b, corre en /proyecto/b: lo lleva su envío.
        [Fact]
        public async Task SetCwdPorElShell_ElDeLaVersionAnteriorSeCancelaSinMarcador_ElSiguienteLlevaElNuevo()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            using ManualResetEventSlim liberarExport = new(false);
            _alRecibir = comando =>
            {
                if (IsFijacionEn(comando, "/proyecto/b"))
                    _ = liberarExport.Wait(Limite);
            };
            Task<ResultadoDirectorioTrabajo> haciaB = herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/b");
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.Ultima?.Fijaciones("/proyecto/b") == 1, Limite);
            Peticion colgado = _gestor!.Ejecutar("ventana.ejemplo", "sin_responder", TimeSpan.FromSeconds(30));

            // Act
            liberarExport.Set();
            _ = (await haciaB.WaitAsync(Limite)).Directorio.Should().Be("/proyecto/b");
            await EsperasPrueba.EsperarHastaAsync(() => ComandosEnviados("sin_responder") == 1, Limite);
            _ = await herramientas.CancelarAsync(colgado.IdTexto);
            await colgado.Finalizacion.WaitAsync(Limite);
            ResultadoComando siguiente = await EjecutarHastaTerminar(herramientas, "ventana.ejemplo");

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = EnviadoAlShell("sin_responder").Should().Be($"{ExportA}\nsin_responder", "se encoló con /proyecto/a");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = EnviadoAlShell("touch marca").Should().Be($"{ExportB}\ntouch marca");
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(1, "es el mismo shell");
        }
        // ssh_replace_file_content con ruta relativa: su lectura está en el shell (en /proyecto/a) cuando otra llamada cambia el
        // directorio a /proyecto/b sin pasar por el shell. La escritura, que se encola después, corre en el mismo directorio
        // que la lectura: toda la llamada usa el directorio que había cuando empezó.
        [Fact]
        public async Task ReemplazoRelativo_CambioDeDirectorioEntreLecturaYEscritura_EscribeDondeLeyo()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            using ManualResetEventSlim lecturaRecibida = new(false);
            using ManualResetEventSlim liberarLectura = new(false);
            _alRecibir = comando =>
            {
                if (comando.Contains("cat -- \"$ruta\" | base64", StringComparison.Ordinal))
                {
                    lecturaRecibida.Set();
                    _ = liberarLectura.Wait(Limite);
                }
            };
            Task<ResultadoEscritura> reemplazo = herramientas.ReemplazarContenidoArchivoAsync("ventana.ejemplo", "rel.txt", "hola", "adios");
            await EsperasPrueba.EsperarHastaAsync(() => lecturaRecibida.IsSet, Limite);

            // Act
            await FijarSinShellAsync(herramientas, "/proyecto/b");
            liberarLectura.Set();
            _ = await FluentActions.Awaiting(() => reemplazo.WaitAsync(Limite)).Should().NotThrowAsync();

            // Assert
            string escritura = _fabrica.Ultima!.ComandosConDirectorio.Last(c => c.Contains("rel.txt", StringComparison.Ordinal));
            _ = escritura.Should().NotContain("cat -- \"$ruta\" | base64", "es la escritura, no la lectura");
            _ = escritura.Should().StartWith(ExportA + "\n", "la lectura fue en /proyecto/a");
            _ = ConexionFalsa.IsPrimerArgumento(escritura, "/proyecto/a/rel.txt").Should().BeTrue("escribe donde leyó");
            _ = _gestor!.ObtenerSesion("ventana.ejemplo").DirectorioTrabajo.Should().Be("/proyecto/b");
        }
    }
}

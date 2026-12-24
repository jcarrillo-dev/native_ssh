using System.Diagnostics.CodeAnalysis;
using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Sesiones
{
    // ssh_reset_shell toma la sesión y un ssh_disconnect lanzado después la cierra mientras se aplica: el reset no crea ni
    // reinicia ninguna después del corte (isHecho=false), y su respuesta dice lo que hizo en la que tomó (el shell que cerró, el
    // comando que corría en él y terminó Cancelado), sin decir que no se aplicó a ninguna sesión; si el ssh_disconnect la cerró
    // antes de que el reset le hiciera nada, no se atribuye lo que no hizo. El cierre en medio, con los ganchos de las opciones
    // (OpcionesNativeSsh.ReinicioPrueba y TrasAplicarReinicioPrueba), sin esperas por tiempo.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan con await using en cada prueba.")]
    public sealed class ResetCortadoTextoTests
    {
        private const string Destino = "ana@servidor";

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ElDisconnectLanzadoDespuesLaCierraEnMedio_DiceLoQueHizoEnElla(bool isTrasAplicar)
        {
            // Arrange
            FabricaFalsa fabrica = new(comando => comando.Contains("colgar", StringComparison.Ordinal) ? new RespuestaFalsa(string.Empty, Comportamiento: ComportamientoFalsoEnum.Colgado) : new RespuestaFalsa($"eco:{comando}\n", 0));
            GestorSesiones? gestorLocal = null;
            Action? cruce = null;
            // El ssh_disconnect, en un flujo propio y con un instante posterior al del reset (el gancho corre en el flujo del reset).
            void Cortar() => _ = Task.Run(() => gestorLocal!.DesconectarConLimpiezaAsync(gestorLocal.ParsearDestino(Destino))).WaitAsync(EsperasPrueba.LimiteShell).GetAwaiter().GetResult();
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300),
                ReinicioPrueba = () =>
                {
                    if (!isTrasAplicar)
                        Interlocked.Exchange(ref cruce, null)?.Invoke();
                },
                TrasAplicarReinicioPrueba = () =>
                {
                    if (isTrasAplicar)
                        Interlocked.Exchange(ref cruce, null)?.Invoke();
                }
            };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            gestorLocal = gestor;
            HerramientasSsh h = new(gestor, opciones);
            ResultadoComando colgado = await h.EjecutarAsync(Destino, "colgar", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(gestor, colgado.Id);
            Peticion peticion = gestor.BuscarPeticion(colgado.Id);
            cruce = Cortar;

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino);
            await peticion.Finalizacion.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = cruce.Should().BeNull("precondición: el cruce se disparó");
            _ = reinicio.IsHecho.Should().BeFalse(reinicio.Mensaje);
            _ = reinicio.Mensaje.Should().Contain("un ssh_disconnect de ana@servidor:22 lanzado después la cerró mientras se aplicaba");
            if (isTrasAplicar)
            {
                _ = peticion.Aviso.Should().Be(SesionShell.AvisoCerradoPorReset, "precondición: el reset cerró el shell del comando");
                _ = reinicio.Mensaje.Should().NotContain("No se ha aplicado a ninguna sesión", "se aplicó a la sesión que tomó: cerró su shell")
                    .And.Contain("cerró el shell")
                    .And.Contain(colgado.Id, "el comando que corría en él terminó Cancelado por el reset");
            }
            else
            {
                _ = peticion.Aviso.Should().NotBe(SesionShell.AvisoCerradoPorReset, "precondición: el ssh_disconnect la cerró antes de aplicar el reset");
                _ = reinicio.Mensaje.Should().NotContain("cerró el shell", "el reset no cerró ningún shell: lo cerró el ssh_disconnect")
                    .And.NotContain(colgado.Id);
            }
        }

        // Lo mismo con una petición interna de native_ssh en curso en el shell que el reset cierra (el borrado del temporal de una
        // escritura volcada: GestorSesiones.EjecutarEnSesion, Peticion.IsSinReabrir): el reset cerró el shell, pero esa orden no
        // la lanzó el modelo y la respuesta no la nombra (ni como el comando que corría ni como la orden que paró sin enviarla).
        // El control, la de arriba con isTrasAplicar: con una del modelo, su id sí sale.
        [Fact]
        public async Task ElDisconnectLanzadoDespuesLaCierraEnMedio_ConUnaPeticionInternaEnCurso_NoLaNombra()
        {
            // Arrange
            FabricaFalsa fabrica = new(comando => comando.Contains("colgar", StringComparison.Ordinal) ? new RespuestaFalsa(string.Empty, Comportamiento: ComportamientoFalsoEnum.Colgado) : new RespuestaFalsa($"eco:{comando}\n", 0));
            GestorSesiones? gestorLocal = null;
            Action? cruce = null;
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300),
                TrasAplicarReinicioPrueba = () => Interlocked.Exchange(ref cruce, null)?.Invoke()
            };
            // La orden interna es el borrado de un temporal, como lo lanza native_ssh: un script de herramienta (con su lanzador,
            // que es lo que el guardián de la gramática admite), que el servidor falso deja colgado.
            ScriptHerramienta borrado = ScriptHerramienta.Crear(HerramientasSsh.ConstruirScriptBorrar("/srv/.colgar.tmp.parcial"), isSudo: false, string.Empty);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            gestorLocal = gestor;
            HerramientasSsh h = new(gestor, opciones);
            _ = await h.EjecutarAsync(Destino, "echo abierta", esperarSegundos: 10).ComoComando();
            SesionShell sesion = gestor.ObtenerSesion(Destino);
            Peticion interna = gestor.EjecutarEnSesion(sesion, borrado.Script, TimeSpan.FromSeconds(30), herramienta: "ssh_write_file", herramientaEscritura: "ssh_write_file", descripcion: "[ssh_write_file] borrado del temporal", grupo: Guid.NewGuid(), script: borrado);
            await EsperasPrueba.EsperarComandoEnviadoAsync(gestor, interna.IdTexto);
            cruce = () => _ = Task.Run(() => gestorLocal!.DesconectarConLimpiezaAsync(gestorLocal.ParsearDestino(Destino))).WaitAsync(EsperasPrueba.LimiteShell).GetAwaiter().GetResult();

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino);
            await interna.Finalizacion.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = cruce.Should().BeNull("precondición: el cruce se disparó");
            _ = interna.IsSinReabrir.Should().BeTrue("precondición: es una petición interna");
            _ = interna.Aviso.Should().Be(SesionShell.AvisoCerradoPorReset, "precondición: el reset cerró el shell de la petición interna");
            _ = reinicio.IsHecho.Should().BeFalse(reinicio.Mensaje);
            _ = reinicio.Mensaje.Should().Contain("lanzado después la cerró mientras se aplicaba").And.Contain("cerró el shell", "el reset sí cerró el shell")
                .And.NotContain(interna.IdTexto, "la orden la lanzó native_ssh, no el modelo");
        }


        // La orden que la cola ya había tomado y aún no había enviado (su conexión no termina de hacerse) la para el reset, que
        // toma la sesión; un ssh_disconnect lanzado después la cierra con el reset ya aplicado. Sin vaciarCola, la respuesta dice
        // que la paró sin enviarla; con vaciarCola, la nombra una sola vez, entre las quitadas. No cerró ningún shell (no había).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OrdenTomadaSinEnviarYElDisconnectCierraConElResetAplicado_LaNombraUnaVez(bool isVaciarCola)
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0, 1);
            FabricaFalsa fabrica = new(comando => new RespuestaFalsa($"eco:{comando}\n", 0)) { BloqueoConexion = bloqueo };
            GestorSesiones? gestorLocal = null;
            Action? cruce = null;
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300),
                TrasAplicarReinicioPrueba = () => Interlocked.Exchange(ref cruce, null)?.Invoke()
            };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            gestorLocal = gestor;
            HerramientasSsh h = new(gestor, opciones);
            ResultadoComando tomada = await h.EjecutarAsync(Destino, "echo uno", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.ConexionesRetenidas == 1, EsperasPrueba.LimiteShell);
            Peticion peticion = gestor.BuscarPeticion(tomada.Id);
            cruce = () => _ = Task.Run(() => gestorLocal!.DesconectarConLimpiezaAsync(gestorLocal.ParsearDestino(Destino))).WaitAsync(EsperasPrueba.LimiteShell).GetAwaiter().GetResult();

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, vaciarCola: isVaciarCola);
            await peticion.Finalizacion.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = cruce.Should().BeNull("precondición: el cruce se disparó");
            _ = peticion.Aviso.Should().Be(SesionShell.AvisoNoEnviadaPorReset, "precondición: el reset la paró sin enviarla");
            _ = reinicio.IsHecho.Should().BeFalse(reinicio.Mensaje);
            _ = reinicio.Mensaje.Should().Contain("lanzado después la cerró mientras se aplicaba").And.NotContain("cerró el shell", "no había shell");
            _ = reinicio.Mensaje.Split(tomada.Id).Length.Should().Be(2, "la nombra una sola vez");
            // Sin vaciarCola, la paró sin enviarla; con vaciarCola, va entre las quitadas.
            _ = reinicio.Mensaje.Contains($" Este ssh_reset_shell paró sin enviarla al servidor la orden que la cola ya había tomado, que terminó Cancelado: {tomada.Id}.", StringComparison.Ordinal).Should().Be(!isVaciarCola, reinicio.Mensaje);
            _ = reinicio.Mensaje.Contains($" Se quitó 1 petición sin enviarla al servidor (esperaba en la cola, su turno para entrar en ella o su envío): {tomada.Id}.", StringComparison.Ordinal).Should().Be(isVaciarCola, reinicio.Mensaje);
        }

        // Lo hecho en las sesiones que tomó el reset y cerró un ssh_disconnect en medio, con una o con varias (el reset reintenta
        // con la del destino si el ssh_disconnect llegó antes): el reset es quien lo hizo, y solo lo que hizo.
        [Fact]
        public void DescribirEnCerradas_DiceLoQueHizoElResetEnCadaUna()
        {
            // Arrange
            LimpiezaGuardados sinNada = new(0, null, false);
            LimpiezaGuardados conShell = new(0, null, false) { IsShellCerrado = true };
            LimpiezaGuardados conComando = new(0, null, false) { IsShellCerrado = true, CortadaEnElShell = "c1" };
            LimpiezaGuardados conOtroComando = new(0, null, false) { IsShellCerrado = true, CortadaEnElShell = "c2" };
            LimpiezaGuardados conParada = new(0, null, false) { ParadaSinEnviar = "p1" };
            LimpiezaGuardados conOtraParada = new(0, null, false) { ParadaSinEnviar = "p2" };

            // Act y Assert
            using AssertionScope condiciones = new();
            _ = HerramientasSsh.DescribirEnCerradas([]).Should().BeEmpty();
            _ = HerramientasSsh.DescribirEnCerradas([sinNada]).Should().BeEmpty();
            _ = HerramientasSsh.DescribirEnCerradas([conShell]).Should().Be(" En esa sesión, este ssh_reset_shell cerró el shell, sin Ctrl+C, como al cerrar el terminal.");
            _ = HerramientasSsh.DescribirEnCerradas([conComando]).Should().Be(" En esa sesión, este ssh_reset_shell cerró el shell, sin Ctrl+C, como al cerrar el terminal, y el comando que corría en él terminó Cancelado: c1.");
            _ = HerramientasSsh.DescribirEnCerradas([conComando, conOtroComando]).Should().Be(" En esas sesiones, este ssh_reset_shell cerró los shells, sin Ctrl+C, como al cerrar el terminal, y los comandos que corrían en ellos terminaron Cancelado: c1, c2.");
            _ = HerramientasSsh.DescribirEnCerradas([conParada]).Should().Be(" Este ssh_reset_shell paró sin enviarla al servidor la orden que la cola ya había tomado, que terminó Cancelado: p1.");
            _ = HerramientasSsh.DescribirEnCerradas([conParada, conOtraParada]).Should().Be(" Este ssh_reset_shell paró sin enviarlas al servidor las órdenes que la cola ya había tomado, que terminaron Cancelado: p1, p2.");
        }

        // ssh_reset_shell por un alias de una sesión ya abierta (con usuario@servidor) deja el alias recordado en ella, como las
        // demás herramientas: ssh_status y ssh_disconnect la encuentran por él.
        [Fact]
        public async Task ResetPorUnAliasDeUnaSesionAbierta_RecuerdaElAlias()
        {
            // Arrange
            FabricaFalsa fabrica = new(comando => new RespuestaFalsa($"eco:{comando}\n", 0));
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorConAlias());
            HerramientasSsh h = new(gestor, opciones);
            _ = await h.EjecutarAsync(Destino, "true", esperarSegundos: 10).ComoComando();
            SesionShell sesion = gestor.ListarSesiones().Single();

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell("atajo");

            // Assert
            using AssertionScope condiciones = new();
            _ = reinicio.IsHecho.Should().BeTrue(reinicio.Mensaje);
            _ = gestor.ListarSesiones().Should().ContainSingle().Which.Should().BeSameAs(sesion, "precondición: el alias lleva a la misma sesión");
            _ = gestor.AliasDe(sesion).Should().Contain("atajo");
        }

        // 'atajo' es un alias de ana@servidor:22, con las mismas claves (la misma sesión).
        private sealed class ResolutorConAlias : IResolutorDestino
        {
            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) =>
                DestinoSsh.Resuelto("ana", "servidor", DestinoSsh.PuertoPorDefecto, identidades: null, alias: destino.Servidor == "atajo" ? "atajo" : null);

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => null;
        }
    }
}

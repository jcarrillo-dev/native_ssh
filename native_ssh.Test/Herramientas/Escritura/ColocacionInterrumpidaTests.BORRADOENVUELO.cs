using System.Linq;
using System.Net;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    public sealed partial class ColocacionInterrumpidaTests
    {
        // El borrado del temporal ya enviado que no termina con su resultado pudo ejecutarse antes del corte, o no: lo que se dice
        // es que no se pudo comprobar si se borró, no que sigue en el servidor. Antes, por el shell, decía «Sigue en ese servidor»
        // (con la sesión cerrada) o «sigue en el servidor» (con un ssh_reset_shell en medio); por un canal aparte, «sigue en el
        // servidor» si vencía su límite local con la orden ya pedida. Uno que no llegó a enviarse sigue diciendo que queda
        // (EscrituraVolcadaPorElShell_SuBorradoEnLaColaAlVaciarla_NoSeQuitaNiSeNombra).
        private const string RutaEnVueloShell = "/srv/en_vuelo_shell.conf";

        // La colocación por el shell falla (sha256 distinto) y su borrado del temporal se queda colgado en el shell.
        private void BorradoPorElShellColgado() =>
            _guionExtra = comando => ConexionFalsa.IsPrimerArgumento(comando, RutaEnVueloShell)
                ? new RespuestaFalsa($"__NS_W_{ExtraerIdMarcasEscritura(comando)}__ verificacion sha256\n", 1)
                : IsBorradoDelTemporal(comando) ? new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado)
                : null;

        private Task EsperarBorradoEnviadoAsync() =>
            EsperasPrueba.EsperarHastaAsync(() => _fabrica.Ultima?.Comandos.Any(static c => IsBorradoDelTemporal(c)) == true, Limite);

        [Fact]
        public async Task EscrituraVolcadaPorElShell_ElCierreCortaElBorradoYaEnviado_NoSePudoComprobarSiSeBorro()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear();
            BorradoPorElShellColgado();
            Task desconexion = Task.Run(async () =>
            {
                await EsperarBorradoEnviadoAsync();
                _ = await _gestor!.DesconectarConLimpiezaAsync(_gestor.ParsearDestino("ventana.ejemplo"));
            });
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", RutaEnVueloShell, volcado.Marca, overwrite: true, contexto: contexto).WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;
            await desconexion.WaitAsync(Limite);

            // Assert
            using AssertionScope condiciones = new();
            _ = _fabrica.Ultima!.Comandos.Should().Contain(static c => IsBorradoDelTemporal(c), "precondición: el borrado se envió al shell");
            _ = error.Message.Should().Contain("No se pudo comprobar si se borró lo subido (").And.Contain("la sesión con ana@ventana.ejemplo:22 se cerró con el borrado ya en marcha")
                .And.NotContain("Sigue en ese servidor");
        }

        [Fact]
        public async Task EscrituraVolcadaPorElShell_UnResetCortaElBorradoYaEnviado_NoSePudoComprobarSiSeBorro()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear();
            BorradoPorElShellColgado();
            Task reset = Task.Run(async () =>
            {
                await EsperarBorradoEnviadoAsync();
                _ = herramientas.ReiniciarShell("ventana.ejemplo");
            });
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", RutaEnVueloShell, volcado.Marca, overwrite: true, contexto: contexto).WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;
            await reset.WaitAsync(Limite);

            // Assert
            using AssertionScope condiciones = new();
            _ = _fabrica.Ultima!.Comandos.Should().Contain(static c => IsBorradoDelTemporal(c), "precondición: el borrado se envió al shell");
            _ = error.Message.Should().Contain("No se pudo comprobar si se borró lo subido (").And.Contain("el borrado se envió al shell y no terminó.")
                .And.Contain("ssh_status lo lista").And.NotContain("No se pudo borrar lo subido").And.NotContain("cayó", "la conexión de la sesión sigue viva");
        }

        // La conexión de la sesión cae con el borrado ya enviado al shell, esperando su resultado: no se pudo comprobar si se
        // borró, la sesión sigue abierta (ssh_status lo lista) y el error dice además que la conexión cayó. Sin ese inciso, el
        // modelo leía que el borrado se envió y no terminó, sin saber por qué.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_LaConexionCaeConElBorradoYaEnviado_DiceQueCayo()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear();
            BorradoPorElShellColgado();
            Task caida = Task.Run(async () =>
            {
                await EsperarBorradoEnviadoAsync();
                _fabrica.Ultima!.Caer();
            });
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", RutaEnVueloShell, volcado.Marca, overwrite: true, contexto: contexto).WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;
            await caida.WaitAsync(Limite);

            // Assert
            using AssertionScope condiciones = new();
            _ = _fabrica.Ultima!.Comandos.Should().Contain(static c => IsBorradoDelTemporal(c), "precondición: el borrado se envió al shell");
            _ = error.Message.Should().Contain("No se pudo comprobar si se borró lo subido (")
                .And.Contain("el borrado se envió al shell y no terminó, y la conexión de la sesión con ana@ventana.ejemplo:22 cayó.")
                .And.Contain("ssh_status lo lista").And.NotContain("No se pudo borrar lo subido");
        }

        // Por un canal aparte: la conexión cae con el borrado ya pedido (su canal colgado en el servidor), y su límite local
        // vence con la sesión abierta y sin conexión: lo mismo, con la caída dicha.
        [Fact]
        public async Task Subida_CanceladaYLaConexionCaeConElBorradoEnVuelo_DiceQueCayo()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh? herramientas = null;
            herramientas = Crear(antesDeColocar: () =>
            {
                _ = _gestor!.BuscarPeticion(herramientas!.Estado().Transferencias!.Single().Id).SolicitarCancelacion();
                return Task.CompletedTask;
            });
            byte[] datos = EnBandeja("origen_caido.txt", "contenido-subido\n");
            _guionExtra = comando => PrepararYComprobar(comando, datos) is { } respuesta ? respuesta
                : IsBorradoDelTemporal(comando) ? new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado)
                : null;
            HerramientasSsh.PlazoBorradoParcialPrueba.Value = TimeSpan.FromSeconds(1);
            Task caida = Task.Run(async () =>
            {
                await EsperarBorradoEnviadoAsync();
                _fabrica.Ultima!.Caer();
            });

            // Act
            ResultadoComando final;
            try
            {
                ResultadoComando subida = await herramientas.SubirArchivoAsync("ventana.ejemplo", "origen_caido.txt", "/srv/caido.conf", overwrite: true, esperarSegundos: 0).ComoComando();
                await _gestor!.BuscarPeticion(subida.Id).Finalizacion.WaitAsync(Limite);
                final = await herramientas.LeerSalidaAsync(subida.Id, desdeByte: 0).ComoComando();
            }
            finally
            {
                HerramientasSsh.PlazoBorradoParcialPrueba.Value = null;
            }

            await caida.WaitAsync(Limite);

            // Assert
            using AssertionScope condiciones = new();
            _ = _fabrica.Ultima!.Comandos.Should().Contain(static c => IsBorradoDelTemporal(c), "precondición: el borrado se pidió");
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado, final.Salida);
            _ = final.Salida.Should().Contain("No se pudo comprobar si se borró lo subido (")
                .And.Contain("el borrado se pidió por un canal aparte y no terminó, y la conexión de la sesión con ana@ventana.ejemplo:22 cayó.")
                .And.Contain("ssh_status lo lista");
        }

        // El borrado enviado al shell que sí terminó con su código (rm falló) o que la puerta del protocolo rechazó sin ejecutarlo
        // (IsNoEjecutada): no se borró, y se dice que sigue.
        [Theory]
        [InlineData("codigo")]
        [InlineData("puerta")]
        public async Task EscrituraVolcadaPorElShell_BorradoQueTerminaSinBorrar_SigueEnElServidor(string caso)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear();
            _guionExtra = comando => ConexionFalsa.IsPrimerArgumento(comando, RutaEnVueloShell)
                ? new RespuestaFalsa($"__NS_W_{ExtraerIdMarcasEscritura(comando)}__ verificacion sha256\n", 1)
                : IsBorradoDelTemporal(comando)
                    ? caso == "codigo" ? new RespuestaFalsa("rm: no se pudo\n", 1) : new RespuestaFalsa(string.Empty, 0, CodigoInicio: NativeSsh.Protocolo.Comando.MarcadorFin.CodigoFueraDelDirectorio)
                : null;
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", RutaEnVueloShell, volcado.Marca, overwrite: true, contexto: contexto).WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            using AssertionScope condiciones = new();
            _ = _fabrica.Ultima!.Comandos.Should().Contain(static c => IsBorradoDelTemporal(c), "precondición: el borrado se envió al shell");
            _ = error.Message.Should().Contain("No se pudo borrar lo subido (").And.Contain("sigue en el servidor").And.NotContain("No se pudo comprobar si se borró");
        }

        // El temporal del intento por canales («anterior»), cuando la preparación por el shell termina sin crear el suyo (código 4,
        // destino que ya existe): su borrado por el shell, ya enviado, lo corta el cierre de la sesión, y el segundo intento (por
        // un canal de control) ya no se hace. No puede decir que sigue en el servidor: el primero pudo borrarlo.
        [Fact]
        public async Task EscrituraVolcada_ElBorradoPorElShellDelTemporalAnteriorCortado_NoSePudoComprobarSiSeBorro()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear(tamanoTrozo: 65536);
            int preparaciones = 0;
            _guionExtra = comando =>
            {
                const string Aguja = "printf 'D %s %s\\n' '";
                if (comando.Contains(Aguja, StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref preparaciones) > 1)
                        return new RespuestaFalsa(string.Empty, 4);
                    int pos = comando.IndexOf(Aguja, StringComparison.Ordinal) + Aguja.Length;
                    return new RespuestaFalsa($"D {comando.Substring(pos, 32)} /tmp/ns-ana/subidas\nH sha256sum\n", 0, IsSinMarcaLectura: true);
                }

                if (IsBorradoDelTemporal(comando))
                    return new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado);
                if (!comando.Contains("command dd of=", StringComparison.Ordinal))
                    return null;
                _isFlujoSoportado = false;
                return new RespuestaFalsa(string.Empty, 0, IsSinMarcaLectura: true);
            };
            Task desconexion = Task.Run(async () =>
            {
                await EsperarBorradoEnviadoAsync();
                _ = await _gestor!.DesconectarConLimpiezaAsync(_gestor.ParsearDestino("ventana.ejemplo"));
            });
            using ContenidoVolcado volcado = Volcar(70000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "/srv/anterior.conf", volcado.Marca, overwrite: true, contexto: contexto).WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;
            await desconexion.WaitAsync(Limite);

            // Assert
            using AssertionScope condiciones = new();
            _ = preparaciones.Should().Be(2, "precondición: la preparación por canales y después la del shell");
            _ = _fabrica.Ultima!.Comandos.Should().Contain(static c => IsBorradoDelTemporal(c), "precondición: el borrado del anterior se envió al shell");
            _ = error.Message.Should().Contain("No se pudo comprobar si se borró lo subido (").And.Contain("se cerró con el borrado ya en marcha")
                .And.NotContain("Sigue en ese servidor");
        }

        // Por un canal aparte: el borrado ya pedido (su canal colgado en el servidor) cuyo límite local vence con la sesión abierta.
        // El plazo del borrado se acorta a 1 s (PlazoBorradoParcialPrueba): su límite local vence al segundo más el margen.
        [Fact]
        public async Task Subida_CanceladaYElBorradoVenceEnVuelo_NoSePudoComprobarSiSeBorro()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh? herramientas = null;
            herramientas = Crear(antesDeColocar: () =>
            {
                _ = _gestor!.BuscarPeticion(herramientas!.Estado().Transferencias!.Single().Id).SolicitarCancelacion();
                return Task.CompletedTask;
            });
            byte[] datos = EnBandeja("origen_vencido.txt", "contenido-subido\n");
            _guionExtra = comando => PrepararYComprobar(comando, datos) is { } respuesta ? respuesta
                : IsBorradoDelTemporal(comando) ? new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado)
                : null;
            HerramientasSsh.PlazoBorradoParcialPrueba.Value = TimeSpan.FromSeconds(1);

            // Act
            ResultadoComando final;
            try
            {
                ResultadoComando subida = await herramientas.SubirArchivoAsync("ventana.ejemplo", "origen_vencido.txt", "/srv/vencido.conf", overwrite: true, esperarSegundos: 0).ComoComando();
                await _gestor!.BuscarPeticion(subida.Id).Finalizacion.WaitAsync(Limite);
                final = await herramientas.LeerSalidaAsync(subida.Id, desdeByte: 0).ComoComando();
            }
            finally
            {
                HerramientasSsh.PlazoBorradoParcialPrueba.Value = null;
            }

            // Assert
            using AssertionScope condiciones = new();
            _ = _fabrica.Ultima!.Comandos.Should().Contain(static c => IsBorradoDelTemporal(c), "precondición: el borrado se pidió");
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado, final.Salida);
            _ = final.Salida.Should().Contain("No se pudo comprobar si se borró lo subido (").And.Contain("el borrado se pidió por un canal aparte y no terminó")
                .And.Contain("ssh_status lo lista").And.NotContain("No se pudo borrar lo subido");
        }

        [Fact]
        public async Task EscrituraVolcadaPorCanales_CanceladaYElBorradoVenceEnVuelo_NoSePudoComprobarSiSeBorro()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            using CancellationTokenSource cancelacion = new();
            HerramientasSsh herramientas = Crear(tamanoTrozo: 1024, antesDeColocar: () =>
            {
                cancelacion.Cancel();
                return Task.CompletedTask;
            });
            byte[] datos = Encoding.UTF8.GetBytes(new string('x', 2000));
            _guionExtra = comando => PrepararYComprobar(comando, datos) is { } respuesta ? respuesta
                : IsBorradoDelTemporal(comando) ? new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado)
                : null;
            HerramientasSsh.PlazoBorradoParcialPrueba.Value = TimeSpan.FromSeconds(1);

            // Act
            Exception? error;
            try
            {
                using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
                error = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "/tmp/vencido.txt", volcado.Marca, overwrite: true, contexto: contexto, cancellationToken: cancelacion.Token).WaitAsync(Limite));
            }
            finally
            {
                HerramientasSsh.PlazoBorradoParcialPrueba.Value = null;
            }

            // Assert
            using AssertionScope condiciones = new();
            _ = _fabrica.Ultima!.Comandos.Should().Contain(static c => IsBorradoDelTemporal(c), "precondición: el borrado se pidió");
            _ = error.Should().BeOfType<OperationCanceledException>("precondición: la cancelación llegó antes de colocar");
            _ = error?.Message.Should().Contain("No se pudo comprobar si se borró lo subido (").And.Contain("el borrado se pidió por un canal aparte y no terminó")
                .And.Contain("ssh_status lo lista").And.NotContain("No se pudo borrar lo subido");
        }
    }
}

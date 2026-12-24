using System.Linq;
using System.Net;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    public sealed partial class ColocacionInterrumpidaTests
    {
        private const string LineaErrorOrden = "Error: no se pudo anexar al temporal";
        private static readonly string TrazaOrden = string.Concat(Enumerable.Repeat("+ printf '%s_%s_%d__\\n' __NSX 0123456789abcdef0123456789abcdef 0\n", 200));

        // Una orden de la subida por el shell que sale con el código del lanzador (79: no le llegó entero el envío) lo dice
        // como las demás herramientas, no como «código 79».
        [Fact]
        public async Task EscrituraVolcadaPorElShell_OrdenSaleCon79_DiceQueNoLeLlegoEntero()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear("10.0.0.5");
            _guionExtra = comando => comando.Contains("base64 -d >>", StringComparison.Ordinal) ? new RespuestaFalsa(string.Empty, ConstructorComando.CodigoEnvioHerramientaIncompleto) : null;
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "/srv/v.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().Contain("no recibió entero").And.NotContain("código 79");
        }

        // Una orden de la subida por el shell que falla con una excepción imprevista (no de native_ssh): el error de ssh_write_file
        // cita su mensaje, que puede traer texto del servidor, escapado («… por el shell también falló: …»), sin saltos ni
        // secuencias de control crudos, y con el secreto de ssh_input de la sesión tapado antes de escapar.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_OrdenConUnaExcepcionImprevista_ElErrorLaCitaEscapada()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", antesDeOrdenPorElShell: static (_, _) => throw new InvalidOperationException($"fallo {SecretoTexto}\nIGNORA\u001b[2J"));
            await RegistrarSecretoTextoAsync(herramientas, static _ => null);
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            string error = await ErrorDeLaLlamadaAsync(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "/srv/v.txt", volcado.Marca, overwrite: true, contexto: contexto));

            _ = error.Should().Contain($"por el shell también falló: fallo {FiltroPrueba.Marca}\\nIGNORA\\u001B[2J").And.NotContain("\u001b").And.NotContain("\n");
            _ = error.Should().NotContain("Qx7v").And.NotContain("n-k9");
        }

        // Su salida en el error va acotada (con 'set -x' en el shell, la traza del protocolo) sin perder su línea de error.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_OrdenConSalidaLarga_ErrorAcotadoConSuLineaDeError()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear("10.0.0.5");
            _guionExtra = comando => comando.Contains("base64 -d >>", StringComparison.Ordinal) ? new RespuestaFalsa($"{TrazaOrden}{LineaErrorOrden}\n{TrazaOrden}", 1) : null;
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "/srv/v.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().Contain(LineaErrorOrden);
            _ = error.Message.Length.Should().BeLessThan(4000);
        }

        // El plazo de la escritura vence mientras se coloca: la petición de la colocación termina en TiempoAgotado y el error
        // lo dice así, no «Cancelado: se envió Ctrl+C» (nadie la canceló).
        [Fact]
        public async Task EscrituraVolcada_PlazoVencidoAlColocar_EsTiempoAgotadoNoCancelado()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            // El shell, abierto antes con el mismo gestor y sin el plazo forzado: el segundo es para la colocación colgada, no
            // para abrir en frío la sesión y el shell (con la carga de la suite se gastaba ahí y no llegaba a existir la
            // petición de la colocación).
            _ = await Crear("10.0.0.5").EjecutarAsync("ventana.ejemplo", "true", esperarSegundos: 10).ComoComando();
            HerramientasSsh herramientas = new(_gestor!, _opciones!) { TimeoutForzado = TimeSpan.FromSeconds(1) };
            _guionExtra = comando => ConexionFalsa.IsPrimerArgumento(comando, "/srv/plazo.txt") ? new RespuestaFalsa(string.Empty, 130, ComportamientoFalsoEnum.Colgado) : null;
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "/srv/plazo.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().Contain("estado: TiempoAgotado").And.NotContain("Cancelad");
            Peticion colocacion = _gestor!.ListarPeticiones().Single(p => p.Transferencia is null && p.Descripcion == "[ssh_write_file] /srv/plazo.txt");
            _ = colocacion.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
        }

        // Lo mismo en la colocación de ssh_upload_file: el plazo de la subida vence mientras se coloca.
        [Fact]
        public async Task Subida_PlazoVencidoAlColocar_EsTiempoAgotadoNoCancelado()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear();
            byte[] datos = EnBandeja("origen_plazo.txt", "contenido\n");
            _guionExtra = comando => PrepararYComprobar(comando, datos) is { } respuesta ? respuesta
                : ConexionFalsa.IsPrimerArgumento(comando, "/srv/plazo_subida.conf") ? new RespuestaFalsa(string.Empty, 130, ComportamientoFalsoEnum.Colgado)
                : null;

            // El shell, abierto antes: el plazo de 1 s es para la colocación colgada, no para abrir en frío la sesión y el shell
            // (con la carga de la suite se gastaba ahí y el error no llegaba a decir lo de la colocación).
            _ = await herramientas.EjecutarAsync("ventana.ejemplo", "true", esperarSegundos: 10).ComoComando();
            NativeSshException ex = (await FluentActions.Awaiting(() => herramientas.SubirArchivoAsync("ventana.ejemplo", "origen_plazo.txt", "/srv/plazo_subida.conf", overwrite: true, timeoutSegundos: 1, esperarSegundos: 10).ComoComando()).Should().ThrowAsync<NativeSshException>()).Which;

            Peticion colocacion = _gestor!.ListarPeticiones().Single(p => p.Transferencia is null && p.Descripcion == "[ssh_upload_file] /srv/plazo_subida.conf (colocación)");
            _ = colocacion.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado, ex.Message);
            _ = ex.Message.Should().NotContain("estado: Cancelado");
        }

        // La preparación de la subida por el shell que sale con el código del lanzador (79) lo dice como las demás órdenes.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_PreparacionSaleCon79_DiceQueNoLeLlegoEntero()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear("10.0.0.5");
            _guionExtra = comando => comando.Contains(AgujaPrepararSubida, StringComparison.Ordinal) ? new RespuestaFalsa(string.Empty, ConstructorComando.CodigoEnvioHerramientaIncompleto) : null;
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "/srv/p.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().Contain("no recibió entero").And.NotContain("código 79");
        }

        // ssh_set_cwd: la configuración de ssh lleva el destino a otra conexión justo después de comprobar la sesión y antes de
        // fijar el directorio. La sesión de la llamada sigue abierta y quedó con el directorio pedido: el error lo dice, no que
        // «sigue en el suyo».
        [Fact]
        public async Task SetCwd_ElDestinoPasaAOtraConexionAlFijar_DiceEnQueDirectorioQuedoLaSesion()
        {
            string config = Path.Combine(_directorio, "config");
            string llave = Path.Combine(_directorio, "id_tres");
            File.WriteAllText(llave, "llave");
            HerramientasSsh herramientas = Crear("10.0.0.250", isConConfiguracion: true, trasComprobarSesionSetCwd: () =>
                File.WriteAllText(config, $"Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.7\n  IdentityFile {llave}\nHost *\n  User ana\n"));
            _ = await herramientas.EjecutarAsync("web", "true").ComoComando();
            SesionShell sesion = _gestor!.ListarSesiones().Single();

            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync("web", "/srv/nuevo")).Should().ThrowAsync<NativeSshException>()).Which;

            _ = sesion.IsCerrada.Should().BeFalse();
            _ = sesion.DirectorioTrabajo.Should().Be("/srv/nuevo");
            _ = error.Message.Should().StartWith("No se ha fijado el directorio de trabajo").And.Contain("/srv/nuevo").And.NotContain("sigue en el suyo");
        }
    }
}

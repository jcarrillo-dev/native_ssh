using System.Linq;
using System.Net;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // El borrado del temporal que deja una escritura volcada subida por el shell (el servidor no admite otro canal, como con
    // MaxSessions 1) no lo quita ssh_reset_shell con vaciarCola=true: ni el que ya esperaba en la cola ni el que llega después
    // del reset. El de la cola tampoco sale en la respuesta del reset (el modelo no lanzó ese id). Lo que no cambia: el borrado
    // solo va al shell que ya está abierto en la conexión viva (Peticion.IsSinReabrir), y el reset acaba de cerrarlo; si nada
    // lo ha vuelto a abrir, el borrado no se envía y la respuesta de la escritura dice que el temporal sigue en el servidor.
    public sealed partial class ColocacionInterrumpidaTests
    {
        // El borrado del temporal es una orden 'command rm -f --' (ConstruirScriptBorrar); los scripts de la subida y de la
        // colocación también la llevan dentro, así que se cuentan las que hay antes y después.
        private const string OrdenBorrarTemporal = "command rm -f --";

        private int OrdenesBorrar() => _fabrica.Ultima!.Comandos.Count(c => c.Contains(OrdenBorrarTemporal, StringComparison.Ordinal));

        [Fact]
        public async Task EscrituraVolcadaPorElShell_SuBorradoEnLaColaAlVaciarla_NoSeQuitaNiSeNombra()
        {
            // Arrange: la colocación falla con la orden de otra llamada ya detrás, en la cola: el borrado entra detrás de ella.
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear();
            using ManualResetEventSlim colocacionRetenida = new(false);
            TaskCompletionSource colocacionEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (comando == "colgado_vaciado")
                    return new RespuestaFalsa("empezando\n", 0, ComportamientoFalsoEnum.Colgado);
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/borrado_cola.conf"))
                    return null;

                _ = colocacionEnCurso.TrySetResult();
                _ = colocacionRetenida.Wait(Limite);
                return new RespuestaFalsa($"__NS_W_{ExtraerIdMarcasEscritura(comando)}__ verificacion sha256\n", 1);
            };
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
            Task<ResultadoEscritura> escritura = herramientas.EscribirArchivoAsync("ventana.ejemplo", "/srv/borrado_cola.conf", volcado.Marca, overwrite: true, contexto: contexto);
            await colocacionEnCurso.Task.WaitAsync(Limite);
            ResultadoComando colgado = await herramientas.EjecutarAsync("ventana.ejemplo", "colgado_vaciado", esperarSegundos: 0).ComoComando();
            colocacionRetenida.Set();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, colgado.Id, "empezando");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarPeticiones().Any(p => p.HerramientaEscritura == "ssh_write_file" && p.Estado == EstadoPeticionEnum.Encolado), Limite);
            Peticion borrado = _gestor!.ListarPeticiones().Single(p => p.HerramientaEscritura == "ssh_write_file" && p.Estado == EstadoPeticionEnum.Encolado);
            int borradosAntes = OrdenesBorrar();

            // Act
            ResultadoAccion reset = herramientas.ReiniciarShell("ventana.ejemplo", vaciarCola: true);
            NativeSshException error = (await FluentActions.Awaiting(() => escritura).Should().ThrowAsync<NativeSshException>()).Which;
            await EsperasPrueba.EsperarHastaAsync(() => borrado.Estado.IsFinal(), Limite);

            // Assert
            _ = reset.Mensaje.Should().NotContain(borrado.IdTexto, "el modelo no lanzó ese id");
            _ = borrado.Aviso.Should().NotBe(SesionShell.AvisoQuitadaDeLaCola, "vaciarCola no quita el borrado de los temporales que deja native_ssh");
            _ = OrdenesBorrar().Should().Be(borradosAntes, "el reset cerró el shell y el borrado no abre otro");
            _ = error.Message.Should().Contain("No se pudo borrar lo subido (").And.Contain("sigue en el servidor", "el temporal no se borró (su borrado no llegó a enviarse) y la respuesta lo dice")
                .And.NotContain("No se pudo comprobar si se borró");
        }

        [Fact]
        public async Task EscrituraVolcadaPorElShell_SuBorradoTrasElResetConVaciarCola_CorreEnElShellQueAbreOtraLlamada()
        {
            // Arrange: la colocación se queda colgada; el reset la corta, y el borrado del temporal llega después del reset. La
            // llegada de prueba retiene su entrada en la cola hasta que otra llamada, posterior al reset, ha abierto el shell nuevo.
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear();
            TaskCompletionSource colocacionEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/borrado_tras_reset.conf"))
                    return null;

                _ = colocacionEnCurso.TrySetResult();
                return new RespuestaFalsa($"__NS_W_{ExtraerIdMarcasEscritura(comando)}__ verificacion sha256\n", 130, ComportamientoFalsoEnum.Colgado);
            };
            LlegadaQueRetieneTrasElUltimoPaso llegada = new();
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
            Task<ResultadoEscritura> escritura = EscribirConLlegadaAsync(llegada, herramientas, "/srv/borrado_tras_reset.conf", volcado.Marca, contexto);
            await colocacionEnCurso.Task.WaitAsync(Limite);

            // Act
            _ = herramientas.ReiniciarShell("ventana.ejemplo", vaciarCola: true);
            await llegada.Retenida.Task.WaitAsync(Limite);
            ResultadoComando abre = await herramientas.EjecutarAsync("ventana.ejemplo", "echo abre_el_shell_nuevo", esperarSegundos: 10).ComoComando();
            int borradosAntes = OrdenesBorrar();
            llegada.Turno.SetResult();
            NativeSshException error = (await FluentActions.Awaiting(() => escritura).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = abre.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = OrdenesBorrar().Should().Be(borradosAntes + 1, "el borrado llegó después del reset y nadie lo para: corre en el shell nuevo");
            _ = error.Message.Should().NotContain("sigue en el servidor").And.NotContain(SesionShell.AvisoParadaPorElReset);
        }

        // Una llegada de prueba que deja entrar en la cola, al momento, las órdenes de su llamada hasta su último paso, y retiene la
        // de después (el borrado del temporal) hasta que la prueba cumple su turno.
        private sealed class LlegadaQueRetieneTrasElUltimoPaso : ILlegadaLlamada
        {
            private volatile bool _isUltimoDejado;

            public TaskCompletionSource Turno { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource Retenida { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public long Secuencia { get; } = InstantesLlamadas.Siguiente();

            public long InstanteLectura => Secuencia;

            public void MarcarCambioRegistrado()
            {
            }

            public Task? TurnoEnLaCola()
            {
                if (!_isUltimoDejado)
                    return null;

                _ = Retenida.TrySetResult();
                return Turno.Task;
            }

            public void PasoEnLaCola(bool isUltimoPaso, bool isAplazada)
            {
                if (isUltimoPaso)
                    _isUltimoDejado = true;
            }

            public void AnotarPeticion(Peticion peticion)
            {
            }
        }
    }
}

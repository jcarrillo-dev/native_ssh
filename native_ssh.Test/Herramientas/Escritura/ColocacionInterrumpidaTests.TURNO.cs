using System.Linq;
using System.Net;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades.Falsos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // El orden de la cola del shell en una escritura volcada (por el shell, sin canal de flujo): su último paso es la colocación,
    // no la preparación ni el envío del contenido; cuando la colocación entra en la cola, lo que llegó detrás ya puede entrar.
    // Y cada petición que abre es de su llamada (ILlegadaLlamada.AnotarPeticion), también la transferencia del contenido y el
    // borrado del temporal en su sesión: mientras alguna sigue, el tope de quien espera su turno detrás de ella no corre.
    public sealed partial class ColocacionInterrumpidaTests
    {
        [Fact]
        public async Task EscrituraVolcadaEnLaCola_LaColocacionEsSuUltimoPasoYLaTransferenciaEsPeticionDeLaLlamada()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear();
            TaskCompletionSource<int> colocacionEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/turno_volcado.conf"))
                    return null;

                string id = ExtraerIdMarcasEscritura(comando);
                string anuncios = $"__NS_W_{id}__ verificacion sha256\n__NS_W_{id}__ candado tomado\n";
                _ = colocacionEnCurso.TrySetResult(Encoding.UTF8.GetByteCount(anuncios));
                return new RespuestaFalsa(anuncios, 130, ComportamientoFalsoEnum.Colgado);
            };
            LlegadaQueAnota llegada = new();
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act: la colocación se queda colgada; lo anotado se mira con ella en curso.
            Task<ResultadoEscritura> tarea = EscribirConLlegadaAsync(llegada, herramientas, "/srv/turno_volcado.conf", volcado.Marca, contexto);
            _ = await colocacionEnCurso.Task.WaitAsync(Limite);
            bool[] pasos = llegada.Pasos;
            int peticiones = llegada.Peticiones;
            _ = await herramientas.DesconectarAsync("ventana.ejemplo");
            _ = await Record.ExceptionAsync(() => tarea);

            // Assert
            _ = pasos.Should().NotBeEmpty();
            _ = pasos[^1].Should().BeTrue("la colocación es el último paso de la escritura volcada");
            _ = pasos.Count(p => p).Should().Be(1, "solo la colocación es el último paso");
            _ = peticiones.Should().Be(pasos.Length + 1, "cada orden por el shell y la transferencia del contenido son peticiones de la llamada");
        }

        // Si la colocación falla, el temporal se borra por el shell en la sesión de la llamada (GestorSesiones.EjecutarEnSesion),
        // detrás de la colocación: esa orden también es petición de la llamada.
        [Fact]
        public async Task EscrituraVolcadaEnLaCola_SiFallaLaColocacion_ElBorradoDelTemporalTambienEsPeticionDeLaLlamada()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear();
            _guionExtra = comando =>
            {
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/turno_fallo.conf"))
                    return null;

                string id = ExtraerIdMarcasEscritura(comando);
                return new RespuestaFalsa($"__NS_W_{id}__ verificacion sha256\n", 1);
            };
            LlegadaQueAnota llegada = new();
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            _ = await FluentActions.Awaiting(() => EscribirConLlegadaAsync(llegada, herramientas, "/srv/turno_fallo.conf", volcado.Marca, contexto)).Should().ThrowAsync<NativeSshException>();
            bool[] pasos = llegada.Pasos;

            // Assert
            _ = pasos.Count(p => p).Should().Be(1, "la colocación es el último paso");
            _ = pasos[^1].Should().BeFalse("el borrado del temporal va detrás de la colocación");
            _ = llegada.Peticiones.Should().Be(pasos.Length + 1, "cada orden por el shell, también el borrado del temporal, y la transferencia del contenido son peticiones de la llamada");
        }

        private static async Task<ResultadoEscritura> EscribirConLlegadaAsync(ILlegadaLlamada llegada, HerramientasSsh herramientas, string ruta, string marca, RequestContext<CallToolRequestParams> contexto)
        {
            InstantesLlamadas.FijarLlegada(llegada);
            return await herramientas.EscribirArchivoAsync("ventana.ejemplo", ruta, marca, overwrite: true, contexto: contexto);
        }
    }
}

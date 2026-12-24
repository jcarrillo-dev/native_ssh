using System.Collections.Concurrent;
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
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // La escritura volcada que sube por el shell (el servidor no admite otro canal) va entera por la sesión en que empezó:
    // la preparación, cada trozo, la colocación y el borrado del temporal. Si esa sesión se cierra (ssh_disconnect) o el destino
    // pasa a otra (otra identidad del alias), no se crea ni se conecta otra sesión y no se le envía nada; el temporal se borra
    // solo en la suya y, si ya está cerrada, el error dice que queda y dónde, sin prometer que ssh_status lo lista.
    public sealed partial class SoloLecturaConexionTests
    {
        private const string LimpiezaTemporalesTexto = "solo lo borra la limpieza de la primera subida de una sesión posterior, si lleva más de 24 h sin tocarse (en un destino de solo lectura no hay subidas: sigue ahí)";

        // Lo que dice el error del temporal que no se pudo borrar porque la sesión en que se subió ya se cerró.
        private static string TemporalEnSesionCerrada(string parcial, string clave) =>
            $"No se pudo borrar lo subido ({parcial}): la sesión con {clave} en la que se subió ya se cerró y native_ssh no abre otra para borrarlo. Sigue en ese servidor (solo de tu usuario), ssh_status no lo lista y {LimpiezaTemporalesTexto}.";

        // El error de la escritura con ruta absoluta cuando la sesión de la subida se cerró o cambió en medio.
        private static string EscrituraEnOtraSesion(string ruta, string clave) =>
            $"La escritura en '{ruta}' no se hizo y '{ruta}' no se ha modificado: la sesión con {clave} se cerró o cambió mientras se subía el contenido (ssh_disconnect, o el destino lleva ahora a otra conexión), y lo subido está en un temporal de aquella sesión, así que no se ha enviado nada a ninguna otra sesión. Repite la llamada con la ruta '{ruta}'.";

        // ssh_disconnect entre dos órdenes de la subida por el shell (antes del primer trozo, o del segundo con 600 KiB), con
        // ruta relativa o absoluta: nada más se envía, no se abre otra conexión, no queda ninguna sesión y no se coloca nada.
        [Theory]
        [InlineData("rel.txt", 0L, 2000)]
        [InlineData("rel.txt", 512L * 1024, 600 * 1024)]
        [InlineData("/tmp/abs.txt", 0L, 2000)]
        [InlineData("/tmp/abs.txt", 512L * 1024, 600 * 1024)]
        public async Task EscrituraVolcadaPorElShell_DisconnectEntreDosOrdenes_NoAbreOtraSesionNiColoca(string ruta, long antesDe, int bytes)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            ConcurrentQueue<string> trasDesconectar = new();
            int isDesconectado = 0;
            string? temporal = null;
            HerramientasSsh? herramientas = null;
            herramientas = Crear("10.0.0.5", isConConfiguracion: false, antesDeOrdenPorElShell: async (parcial, desde) =>
            {
                if (desde == antesDe)
                {
                    temporal = parcial;
                    _ = (await herramientas!.DesconectarAsync("ventana.ejemplo")).IsHecho.Should().BeTrue();
                    _ = Interlocked.Exchange(ref isDesconectado, 1);
                }
            });
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            _alRecibir = comando =>
            {
                if (Volatile.Read(ref isDesconectado) == 1)
                    trasDesconectar.Enqueue(comando);
            };
            using ContenidoVolcado volcado = Volcar(bytes, out RequestContext<CallToolRequestParams> contexto);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", ruta, volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = _fabrica.Conexiones.Should().Be(1, "tras ssh_disconnect la escritura no abre otra conexión");
            _ = _gestor!.ListarSesiones().Should().BeEmpty("ssh_disconnect cerró la única sesión y la escritura no crea otra");
            _ = trasDesconectar.Should().BeEmpty("tras ssh_disconnect no se envía nada");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => ConexionFalsa.IsPrimerArgumento(c, ruta.StartsWith('/') ? ruta : $"/proyecto/a/{ruta}"), "no se coloca nada");
            _ = temporal.Should().NotBeNull();
            string clave = "ana@ventana.ejemplo:22";
            string causa = EscrituraEnOtraSesion(ruta.StartsWith('/') ? ruta : $"/proyecto/a/{ruta}", clave);
            _ = error.Message.Should().Be($"{causa} {TemporalEnSesionCerrada(temporal!, clave)}");
            _ = herramientas.Estado().Sesiones.Should().BeEmpty();
        }

        // ssh_disconnect con todo el contenido ya en el temporal por el shell y antes de la colocación, con ruta relativa o
        // absoluta: la colocación no se envía ni abre otra sesión (por canales: TransferenciaIntegracionTests).
        [Theory]
        [InlineData("rel.txt")]
        [InlineData("/tmp/abs.txt")]
        public async Task EscrituraVolcadaPorElShell_DisconnectAntesDeColocar_NoColocaNiAbreOtraSesion(string ruta)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            _ = Crear("10.0.0.5", isConConfiguracion: false);
            HerramientasSsh? herramientas = null;
            herramientas = new HerramientasSsh(_gestor!, _opciones!) { AntesDeColocarSubidaPrueba = async () => _ = (await herramientas!.DesconectarAsync("ventana.ejemplo")).IsHecho.Should().BeTrue() };
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", ruta, volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = _fabrica.Conexiones.Should().Be(1, "tras ssh_disconnect la colocación no abre otra conexión");
            _ = _gestor!.ListarSesiones().Should().BeEmpty();
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => ConexionFalsa.IsPrimerArgumento(c, ruta.StartsWith('/') ? ruta : $"/proyecto/a/{ruta}"), "no se coloca nada");
            string clave = "ana@ventana.ejemplo:22";
            _ = error.Message.Should().StartWith(EscrituraEnOtraSesion(ruta.StartsWith('/') ? ruta : $"/proyecto/a/{ruta}", clave)).And.NotContain("ssh_status lo lista");
        }

        // ssh_disconnect mientras una orden de la subida corre en el shell: la orden termina por el cierre y el borrado del
        // temporal no abre otra conexión (la sesión ya está cerrada): el error dice que el temporal queda y dónde.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_DisconnectConUnTrozoEnCurso_NoAbreOtraSesionParaBorrar()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            string? temporal = null;
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false, antesDeOrdenPorElShell: (parcial, _) =>
            {
                temporal = parcial;
                return Task.CompletedTask;
            });
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            TaskCompletionSource trozoEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (!comando.Contains("base64 -d >>", StringComparison.Ordinal))
                    return null;
                _ = trozoEnCurso.TrySetResult();
                return new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado);
            };
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            Task<ResultadoEscritura> escritura = herramientas.EscribirArchivoAsync("ventana.ejemplo", "rel.txt", volcado.Marca, overwrite: true, contexto: contexto);
            await trozoEnCurso.Task.WaitAsync(Limite);
            _ = (await herramientas.DesconectarAsync("ventana.ejemplo")).IsHecho.Should().BeTrue();
            NativeSshException error = (await FluentActions.Awaiting(() => escritura).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = _fabrica.Conexiones.Should().Be(1, "el borrado del temporal no abre otra conexión");
            _ = _gestor!.ListarSesiones().Should().BeEmpty("el borrado del temporal no crea otra sesión");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("rm -f --", StringComparison.Ordinal) && c.Contains(temporal!, StringComparison.Ordinal));
            _ = error.Message.Should().Contain(TemporalEnSesionCerrada(temporal!, "ana@ventana.ejemplo:22")).And.NotContain("ssh_status lo lista");
        }

        // Con ruta absoluta y la sesión del destino cambiada durante la subida (otro IdentityFile del alias): nada va a la
        // sesión nueva (ni los trozos ni la colocación) y el temporal se borra en la sesión en que se creó.
        [Fact]
        public async Task EscrituraVolcadaAbsolutaPorElShell_CambioDeSesionDuranteLaSubida_NoSeColocaYSeBorraEnLaSuya()
        {
            // Arrange
            string llave = Path.Combine(_directorio, "id_dos");
            File.WriteAllText(llave, "llave");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            string? temporal = null;
            HerramientasSsh herramientas = Crear("10.0.0.5", antesDeOrdenPorElShell: (parcial, desde) =>
            {
                temporal = parcial;
                if (desde == 0)
                    File.WriteAllText(Path.Combine(_directorio, "config"), $"Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.7\n  IdentityFile {llave}\nHost *\n  User ana\n");
                return Task.CompletedTask;
            });
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            SesionShell primera = _gestor!.ListarSesiones().Single();
            ConexionFalsa conexion = _fabrica.Ultima!;
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("web", "/tmp/abs.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = _fabrica.Conexiones.Should().Be(1, "la sesión nueva no se conecta");
            _ = _gestor.ListarSesiones().Should().ContainSingle().Which.Should().BeSameAs(primera);
            _ = conexion.Comandos.Should().NotContain(c => ConexionFalsa.IsPrimerArgumento(c, "/tmp/abs.txt"));
            _ = conexion.Comandos.Should().Contain(c => c.Contains("rm -f --", StringComparison.Ordinal) && c.Contains(temporal!, StringComparison.Ordinal), "el temporal se borra en la sesión en que se creó");
            _ = primera.ParcialesRemotos.Should().BeEmpty("se borró en su sesión");
            _ = error.Message.Should().Be(EscrituraEnOtraSesion("/tmp/abs.txt", "ana@10.0.0.7:22"));
        }
    }
}

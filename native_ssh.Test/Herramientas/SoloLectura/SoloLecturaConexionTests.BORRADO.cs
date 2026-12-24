using System.Net;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // El borrado de lo que native_ssh deja en el servidor (el temporal de una subida) nunca vuelve a conectar ni abre otro
    // shell: si la conexión de su sesión cayó, no se borra y el error lo dice. La conexión nueva podría ir a otra máquina, y
    // el nombre puede resolver ya a una dirección de solo lectura: un borrado que reconectara ejecutaría 'rm' en ella.
    public sealed partial class SoloLecturaConexionTests
    {
        // Un fallo del canal que tira la conexión justo antes de llegar a quien lo lanza (y cambia el DNS, si se pide).
        private sealed class CaidaEnElFlujo(Action alFallar) : IOException
        {
            public override string Message
            {
                get
                {
                    alFallar();
                    return "Conexión cerrada durante el canal exec.";
                }
            }
        }

        // Por canales: cae la conexión al fallar el canal de la subida y el nombre pasa a resolver a una dirección de solo
        // lectura. El borrado no reconecta (ni a esa dirección ni a ninguna) y el error dice que el temporal pudo quedar.
        [Fact]
        public async Task EscrituraVolcadaPorCanales_CaeLaConexionYElNombrePasaASoloLectura_NoReconectaParaBorrar()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CaidaEnElFlujo(() =>
            {
                _fabrica.Ultima!.Caer();
                _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.5");
            });
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "rel.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            _ = _fabrica.Conexiones.Should().Be(1, "el borrado no vuelve a conectar");
            _ = _fabrica.Ultima!.DireccionRemota.Should().Be(IPAddress.Parse("10.0.0.9"));
            _ = ComandosEnviados("rm -f --").Should().Be(0);
            _ = error.Message.Should().Contain("No se pudo comprobar si el servidor llegó a crear el temporal de la subida: si quedó, está en /var/tmp/native_ssh-<tu usuario>/subidas, es solo de tu usuario");
        }

        // Por el shell (servidor sin otro canal): cae la conexión en un trozo. El borrado no reconecta ni abre otro shell, y el
        // error dice dónde queda el temporal.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_CaeLaConexionEnUnTrozo_NoReconectaNiAbreOtroShellParaBorrar()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            int caida = 0;
            System.Collections.Concurrent.ConcurrentQueue<string> despues = new();
            _alRecibir = comando =>
            {
                if (Volatile.Read(ref caida) == 1)
                    despues.Enqueue(comando);
            };
            _guionExtra = comando =>
            {
                if (!comando.Contains("base64 -d >>", StringComparison.Ordinal))
                    return null;
                _fabrica.Ultima!.CaerSinCerrarCanal();
                _ = Interlocked.Exchange(ref caida, 1);
                return new RespuestaFalsa("error de red\n", 1);
            };
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "rel.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            _ = _fabrica.Conexiones.Should().Be(1, "el borrado no vuelve a conectar");
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(1, "ni abre otro shell");
            _ = despues.Should().BeEmpty("tras la caída no se envía nada, tampoco el borrado");
            _ = error.Message.Should().Contain("/tmp/ns-ana/subidas/").And.Contain("no vuelve a conectar para borrarlo").And.Contain("ssh_status lo lista");
        }

        // El canal de control (los borrados de native_ssh) con la conexión de la sesión caída: no vuelve a conectar.
        [Fact]
        public async Task CanalDeControl_ConLaConexionCaida_NoVuelveAConectar()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "/etc/hostname");
            _fabrica.Ultima!.Caer();

            NativeSshException error = (await FluentActions.Awaiting(() => _gestor!.ObtenerSesion("ventana.ejemplo").EjecutarExecControlAsync("command rm -f -- /tmp/x", TimeSpan.FromSeconds(5), CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which;

            _ = _fabrica.Conexiones.Should().Be(1);
            _ = error.Message.Should().Contain("no vuelve a conectar");
        }
    }
}

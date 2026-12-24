using System.Linq;
using System.Net;
using FluentAssertions;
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
        // Por el shell, la preparación se rechaza porque el destino pasó a otra sesión: no se busca por su nombre un temporal que
        // no llegó a crearse; solo se borra lo que dejó el intento por canales (un 'rm', no dos).
        [Fact]
        public async Task EscrituraVolcadaPorElShell_OtraSesionAntesDeLaPreparacion_SoloBorraLoQueSeSubio()
        {
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear(isConConfiguracion: true, tamanoTrozo: 65536);
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            ConexionFalsa conexion = _fabrica.Ultima!;
            // Al rechazarse el canal, y no con el primer trozo: el otro está entonces comprobando el modo solo lectura, y si la configuración cambia
            // mientras ssh la lee, la escritura se rechaza sin llegar al shell.
            _alFallarFlujo = () => File.WriteAllText(Path.Combine(_directorio, "config"), "Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.8\nHost *\n  User ana\n");
            _guionExtra = comando =>
            {
                const string Aguja = "printf 'D %s %s\\n' '";
                if (comando.Contains(Aguja, StringComparison.Ordinal))
                {
                    int pos = comando.IndexOf(Aguja, StringComparison.Ordinal) + Aguja.Length;
                    return new RespuestaFalsa($"D {comando.Substring(pos, 32)} /tmp/ns-ana/subidas\nH sha256sum\n", 0, IsSinMarcaLectura: true);
                }

                if (!comando.Contains("command dd of=", StringComparison.Ordinal))
                    return null;
                _isFlujoSoportado = false;
                return new RespuestaFalsa(string.Empty, 0, IsSinMarcaLectura: true);
            };

            using ContenidoVolcado volcado = Volcar(70000, out RequestContext<CallToolRequestParams> contexto);
            NativeSshException ex = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("web", "/tmp/abs.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            // Los borrados que van por el shell de la sesión (con el lanzador: antes se reconocían por el 'bash --posix -c'
            // de su envoltorio).
            string[] borrados = [.. conexion.ComandosConDirectorio.Where(c => c.Contains("rm -f --", StringComparison.Ordinal))];
            _ = borrados.Should().ContainSingle("solo se borra el temporal del intento por canales");
            _ = ex.Message.Should().Contain("Se borró lo subido");
        }

        // Lo mismo sin nada subido aún (el primer canal ya se rechazó): el error no habla de un temporal y no se borra nada.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_OtraSesionAntesDeLaPreparacionSinNadaSubido_NoHablaDeTemporalNiBorra()
        {
            HerramientasSsh herramientas = Crear(isConConfiguracion: true);
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            ConexionFalsa conexion = _fabrica.Ultima!;
            _alFallarFlujo = () => File.WriteAllText(Path.Combine(_directorio, "config"), "Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.8\nHost *\n  User ana\n");

            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
            NativeSshException ex = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("web", "/tmp/abs.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            _ = ex.Message.Should().StartWith("La escritura en '/tmp/abs.txt' no se hizo y '/tmp/abs.txt' no se ha modificado")
                .And.NotContain("temporal").And.NotContain("lo subido");
            _ = conexion.Comandos.Should().NotContain(c => c.Contains("rm -f --", StringComparison.Ordinal));
        }

        // La preparación por el shell se cancela mientras espera en la cola, sin haberse enviado: no se encola un borrado detrás
        // ni se dice que el temporal pudo quedar.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_PreparacionCanceladaEnLaCola_NoEncolaUnBorrado()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear();
            TaskCompletionSource lentoEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (comando != "lento")
                    return null;
                _ = lentoEnCurso.TrySetResult();
                return new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado);
            };
            ResultadoComando lento = await herramientas.EjecutarAsync("ventana.ejemplo", "lento", esperarSegundos: 0).ComoComando();
            await lentoEnCurso.Task.WaitAsync(Limite);

            using CancellationTokenSource cts = new();
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
            Task<ResultadoEscritura> escritura = herramientas.EscribirArchivoAsync("ventana.ejemplo", "/tmp/abs.txt", volcado.Marca, overwrite: true, contexto: contexto, cancellationToken: cts.Token);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarPeticiones().Any(p => p.Descripcion?.Contains("subida por el shell", StringComparison.Ordinal) == true), Limite);
            cts.Cancel();

            OperationCanceledException ex = (await FluentActions.Awaiting(() => escritura.WaitAsync(Limite)).Should().ThrowAsync<OperationCanceledException>()).Which;
            _ = await herramientas.CancelarAsync(lento.Id);

            Peticion[] ordenes = [.. _gestor!.ListarPeticiones().Where(p => p.Descripcion?.Contains("subida por el shell", StringComparison.Ordinal) == true)];
            _ = ordenes.Should().ContainSingle("solo la preparación, que no llegó a enviarse").Which.IsComandoEnviado.Should().BeFalse();
            _ = ex.Message.Should().NotContain("No se pudo comprobar si quedó el temporal");
        }

        // La preparación por canales sale con el código del directorio de temporales inservible, antes de crear nada: no se abre
        // otro canal para buscar el temporal por su nombre y el error no lo contradice.
        [Fact]
        public async Task EscrituraVolcadaPorCanales_PreparacionSinDirectorioDeTemporales_NoBuscaElTemporalPorSuNombre()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear(tamanoTrozo: 1024);
            _guionExtra = comando =>
                comando.Contains("printf 'D %s %s\\n' '", StringComparison.Ordinal)
                    ? new RespuestaFalsa("Error: /var/tmp/native_ssh-ana pertenece a otro usuario (uid 1001) o tiene permisos distintos de 700.\n", 5, IsSinMarcaLectura: true)
                    : null;

            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
            NativeSshException ex = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "/tmp/abs.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            _ = ex.Message.Should().Contain("pertenece a otro usuario").And.NotContain("No se pudo comprobar si el servidor llegó a crear el temporal");
            _ = _fabrica.Ultima!.Comandos.Should().ContainSingle("solo la preparación: ningún canal más para buscar el temporal por su nombre");
        }
    }
}

using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Las llamadas cuyas peticiones dependen del directorio de trabajo (ssh_replace_file_content con ruta relativa, y la
    // colocación de un ssh_write_file volcado con ruta relativa) usan el que había cuando empezaron, aunque otra llamada lo
    // cambie en medio. Si la sesión del destino se cierra o cambia en medio, la nueva empieza en su propio directorio: la
    // petición se rechaza sin enviar nada ni crear otra sesión (fallo cerrado), con un error que dice por qué y que el archivo
    // no se ha tocado.
    public sealed partial class SoloLecturaConexionTests
    {
        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        // La colocación de una escritura en 'rel.txt' (su primer argumento, con la ruta ya resuelta con el directorio de la
        // llamada), no la preparación ni los trozos de la subida.
        private static bool IsColocacion(string comando, string directorio) => ConexionFalsa.IsPrimerArgumento(comando, $"{directorio}/rel.txt");

        // 'rel.txt' llega resuelta con el directorio de la llamada (/proyecto/a) y la llamada no sigue en otra sesión.
        private static string MensajeOtraSesion(string que, string clave, string cuando) =>
            $"{que} '/proyecto/a/rel.txt' no se hizo y '/proyecto/a/rel.txt' no se ha modificado: la sesión con {clave} se cerró o cambió {cuando} (ssh_disconnect, o el destino lleva ahora a otra conexión), y la llamada no sigue en otra sesión, así que no se ha enviado nada a ninguna otra. Repite la llamada con la ruta '/proyecto/a/rel.txt': la sesión nueva empezará en $HOME (el directorio fijado con ssh_set_cwd se olvidó con la anterior).";

        // ssh_disconnect entre la lectura (en /proyecto/a) y la escritura: la escritura iría a la sesión nueva, que nace en
        // $HOME, y con una copia idéntica allí editaría otro archivo. Se rechaza sin abrir otra conexión.
        [Fact]
        public async Task ReemplazoRelativo_DisconnectEntreLecturaYEscritura_FallaSinEnviarNada()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh? herramientas = null;
            herramientas = Crear("10.0.0.5", isConConfiguracion: false, antesDeEncolarReemplazo: async fase =>
            {
                if (fase == "escritura")
                    _ = await herramientas!.DesconectarAsync("ventana.ejemplo");
            });
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync("ventana.ejemplo", "rel.txt", "hola", "adios")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(MensajeOtraSesion("La escritura en", "ana@ventana.ejemplo:22", "entre la lectura y la escritura"))
                .And.Contain("se cerró o cambió entre la lectura y la escritura")
                .And.Contain("'/proyecto/a/rel.txt' no se ha modificado")
                .And.Contain("no se ha enviado nada a ninguna otra");
            _ = _fabrica.Conexiones.Should().Be(1, "la escritura no abre la sesión nueva");
            _ = _gestor!.ListarSesiones().Should().BeEmpty("ssh_disconnect cerró la única y la escritura no crea otra");
            _ = _fabrica.Ultima!.Comandos.Should().ContainSingle(c => c.Contains("rel.txt", StringComparison.Ordinal), "solo la lectura");
        }

        // Lo mismo si el destino pasa a otra sesión porque cambió su configuración de ssh (otro IdentityFile del alias).
        [Fact]
        public async Task ReemplazoRelativo_CambioDeSesionEntreLecturaYEscritura_FallaSinEnviarNada()
        {
            // Arrange
            string llave = Path.Combine(_directorio, "id_dos");
            File.WriteAllText(llave, "llave");
            HerramientasSsh herramientas = Crear("10.0.0.5", antesDeEncolarReemplazo: fase =>
            {
                if (fase == "escritura")
                    File.WriteAllText(Path.Combine(_directorio, "config"), $"Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.7\n  IdentityFile {llave}\nHost *\n  User ana\n");
                return Task.CompletedTask;
            });
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            ConcurrentQueue<string> recibidos = new();
            _alRecibir = recibidos.Enqueue;

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync("web", "rel.txt", "hola", "adios")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(MensajeOtraSesion("La escritura en", "ana@10.0.0.7:22", "entre la lectura y la escritura"));
            _ = recibidos.Should().ContainSingle(c => c.Contains("rel.txt", StringComparison.Ordinal), "solo la lectura, en la primera sesión");
        }

        // ssh_disconnect con la instantánea ya tomada y antes de encolar la lectura: tampoco se lee en la sesión nueva.
        [Fact]
        public async Task ReemplazoRelativo_DisconnectAntesDeLaLectura_FallaSinEnviarNada()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh? herramientas = null;
            herramientas = Crear("10.0.0.5", isConConfiguracion: false, antesDeEncolarReemplazo: async fase =>
            {
                if (fase == "lectura")
                    _ = await herramientas!.DesconectarAsync("ventana.ejemplo");
            });
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync("ventana.ejemplo", "rel.txt", "hola", "adios")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(MensajeOtraSesion("La lectura previa de", "ana@ventana.ejemplo:22", "al empezar la llamada"));
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("rel.txt", StringComparison.Ordinal));
        }

        // Un cambio de directorio sin shell con la instantánea ya tomada y antes de encolar la lectura: la lectura y la
        // escritura corren en /proyecto/a, no en /proyecto/b: las dos llevan /proyecto/a como directorio esperado.
        [Fact]
        public async Task ReemplazoRelativo_CambioDeDirectorioAntesDeLaLectura_LeeYEscribeEnElDeAlEmpezar()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh? herramientas = null;
            herramientas = Crear("10.0.0.5", isConConfiguracion: false, antesDeEncolarReemplazo: async fase =>
            {
                if (fase == "lectura")
                    await FijarSinShellAsync(herramientas!, "/proyecto/b");
            });
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            // Act
            _ = await herramientas.ReemplazarContenidoArchivoAsync("ventana.ejemplo", "rel.txt", "hola", "adios");

            // Assert
            string[] conRel = [.. _fabrica.Ultima!.ComandosConDirectorio.Where(c => c.Contains("rel.txt", StringComparison.Ordinal))];
            _ = conRel.Should().HaveCount(2, "la lectura y la escritura");
            _ = conRel[0].Should().Contain("cat -- \"$ruta\" | base64", "es la lectura").And.StartWith(ExportA + "\n", "la llamada empezó en /proyecto/a");
            _ = conRel[1].Should().NotContain("cat -- \"$ruta\" | base64", "es la escritura").And.StartWith(ExportA + "\n", "la llamada empezó en /proyecto/a");
            _ = _gestor!.ObtenerSesion("ventana.ejemplo").DirectorioTrabajo.Should().Be("/proyecto/b");
        }

        // Con una ruta absoluta no se toma instantánea: tras un ssh_set_cwd por el shell entre la lectura y la escritura, la
        // escritura no lleva /proyecto/a: no depende de ningún directorio.
        [Fact]
        public async Task ReemplazoAbsoluto_SetCwdPorElShellEntreLecturaYEscritura_NoLlevaElDirectorioAnterior()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh? herramientas = null;
            herramientas = Crear("10.0.0.5", isConConfiguracion: false, antesDeEncolarReemplazo: async fase =>
            {
                if (fase == "escritura")
                    _ = (await herramientas!.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/b")).Directorio.Should().Be("/proyecto/b");
            });
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            // Act
            _ = await herramientas.ReemplazarContenidoArchivoAsync("ventana.ejemplo", "/tmp/abs.txt", "hola", "adios");

            // Assert
            string escritura = _fabrica.Ultima!.ComandosConDirectorio.Last(c => c.Contains("/tmp/abs.txt", StringComparison.Ordinal));
            _ = escritura.Should().NotContain("cat -- \"$ruta\" | base64", "es la escritura, no la lectura");
            _ = escritura.Should().StartWith(SinDirectorio + "\n", "la ruta es absoluta: no depende del directorio");
        }

        // ssh_write_file con un contenido volcado y ruta relativa, por el shell (el servidor no admite otro canal): un
        // ssh_set_cwd durante la subida (sin shell o por el shell) no cambia dónde se coloca: en /proyecto/a, donde empezó,
        // como una ssh_write_file pequeña y ssh_replace_file_content.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EscrituraVolcadaRelativa_SetCwdDuranteLaSubida_ColocaDondeEmpezo(bool isPorElShell)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh? herramientas = null;
            herramientas = Crear("10.0.0.5", isConConfiguracion: false, antesDeOrdenPorElShell: async (temporal, desde) =>
            {
                if (desde != 0)
                    return;
                if (isPorElShell)
                    _ = (await herramientas!.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/b")).Directorio.Should().Be("/proyecto/b");
                else
                    await FijarSinShellAsync(herramientas!, "/proyecto/b");
            });
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            _ = await herramientas.EscribirArchivoAsync("ventana.ejemplo", "rel.txt", volcado.Marca, overwrite: true, contexto: contexto);

            // Assert
            _ = _fabrica.Ultima!.ComandosConDirectorio.Single(c => IsColocacion(c, "/proyecto/a")).Should().StartWith(ExportA + "\n", "la escritura empezó en /proyecto/a");
            _ = _gestor!.ObtenerSesion("ventana.ejemplo").DirectorioTrabajo.Should().Be("/proyecto/b");
        }

        // Con una ruta absoluta no se toma instantánea: tras un ssh_set_cwd por el shell durante la subida, la colocación no
        // lleva /proyecto/a: no depende de ningún directorio.
        [Fact]
        public async Task EscrituraVolcadaAbsoluta_SetCwdPorElShellDuranteLaSubida_NoLlevaElDirectorioAnterior()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh? herramientas = null;
            herramientas = Crear("10.0.0.5", isConConfiguracion: false, antesDeOrdenPorElShell: async (temporal, desde) =>
            {
                if (desde == 0)
                    _ = (await herramientas!.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/b")).Directorio.Should().Be("/proyecto/b");
            });
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            _ = await herramientas.EscribirArchivoAsync("ventana.ejemplo", "/tmp/abs.txt", volcado.Marca, overwrite: true, contexto: contexto);

            // Assert
            _ = _fabrica.Ultima!.ComandosConDirectorio.Single(c => ConexionFalsa.IsPrimerArgumento(c, "/tmp/abs.txt")).Should().StartWith(SinDirectorio + "\n", "la ruta es absoluta: no depende del directorio");
        }

        // La sesión del destino cambia durante la subida (otro IdentityFile del alias): ni los trozos ni la colocación van a la
        // sesión nueva, que no se crea ni se conecta, y el temporal se borra en la sesión en que se creó.
        [Fact]
        public async Task EscrituraVolcadaRelativa_CambioDeSesionDuranteLaSubida_NoSeColoca()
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
            ConcurrentQueue<string> recibidos = new();
            _alRecibir = recibidos.Enqueue;
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("web", "rel.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(EscrituraEnOtraSesion("/proyecto/a/rel.txt", "ana@10.0.0.7:22"));
            _ = recibidos.Should().NotContain(c => IsColocacion(c, "/proyecto/a"));
            _ = _fabrica.Conexiones.Should().Be(1, "la sesión nueva no se conecta");
            _ = _gestor.ListarSesiones().Should().ContainSingle("la sesión nueva no se crea").Which.Should().BeSameAs(primera);
            _ = conexion.Comandos.Should().Contain(c => c.Contains("rm -f --", StringComparison.Ordinal) && c.Contains(temporal!, StringComparison.Ordinal), "el temporal se borra en la sesión en que se creó");
            _ = primera.ParcialesRemotos.Should().BeEmpty("se borró en su sesión");
        }

        // Con un ssh_set_cwd en curso cuando llega la escritura volcada con ruta relativa, la escritura lo espera y la colocación
        // va en el directorio que fijó (/proyecto/b), no en el de antes: la instantánea se toma después de esperarlo. Si no
        // esperara, llegaría a su primera orden con el cambio aún en curso: el gancho la retiene hasta que el cambio fija
        // /proyecto/b, y la colocación volvería a /proyecto/a.
        [Fact]
        public async Task EscrituraVolcadaRelativa_ConUnSetCwdEnCursoAlLlegar_ColocaEnElQueFija()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            TaskCompletionSource enLaPrimeraOrden = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource seguir = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false, antesDeOrdenPorElShell: async (temporal, desde) =>
            {
                if (desde != 0)
                    return;
                _ = enLaPrimeraOrden.TrySetResult();
                await seguir.Task.WaitAsync(Limite).ConfigureAwait(false);
            });
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
            CambioDirectorio enCurso = _gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("ventana.ejemplo").ClaveSesion);

            // Act
            Task<ResultadoEscritura> escritura;
            using (enCurso)
            {
                escritura = herramientas.EscribirArchivoAsync("ventana.ejemplo", "rel.txt", volcado.Marca, overwrite: true, contexto: contexto);
                try
                {
                    try
                    {
                        await enLaPrimeraOrden.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    }
                    catch (TimeoutException ex)
                    {
                        // Flujo normal: la escritura espera al cambio en curso y aún no ha enviado nada.
                        DepuracionInterna.Escribir($"la escritura espera al cambio de directorio: {ex.Message}");
                    }

                    _gestor.ObtenerSesion("ventana.ejemplo").FijarDirectorio("/proyecto/b");
                    // El ssh_set_cwd simulado se fija: sin la marca, lo que lo esperaba no se enviaría.
                    enCurso.MarcarFijado();
                }
                finally
                {
                    // También si algo de arriba falla: si no, el gancho dejaba la escritura esperando.
                    _ = seguir.TrySetResult();
                }
            }

            _ = await escritura.WaitAsync(Limite);

            // Assert: la primera orden de la subida ya lleva /proyecto/b (el directorio vigente) y la colocación, con la
            // instantánea de después de esperar, no vuelve a /proyecto/a.
            string[] comandos = [.. _fabrica.Ultima!.ComandosConDirectorio];
            int colocacion = Array.FindIndex(comandos, c => IsColocacion(c, "/proyecto/b"));
            _ = colocacion.Should().BePositive();
            _ = comandos[colocacion].Should().StartWith(ExportB + "\n", "la escritura esperó al ssh_set_cwd en curso");
            _ = comandos[..colocacion].Should().Contain(c => c.StartsWith(ExportB, StringComparison.Ordinal));
        }

        // SesionShell.Encolar rechaza sin encolar una petición atada a otra sesión (por su instantánea o por su sesión esperada),
        // aunque GestorSesiones ya lo haga antes: defensa por si algo la llama directamente.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Encolar_ConLaInstantaneaOLaSesionDeOtra_SeRechazaSinEncolar(bool isInstantanea)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _dns["otra.ejemplo"] = IPAddress.Parse("10.0.0.8");
            _ = Crear("10.0.0.5", isConConfiguracion: false);
            SesionShell una = _gestor!.ObtenerSesion("ventana.ejemplo");
            SesionShell otra = _gestor.ObtenerSesion("otra.ejemplo");
            Peticion peticion = isInstantanea
                ? new(una.Destino, "touch x", TimeSpan.FromSeconds(10), 1024, TimeProvider.System) { Instantanea = otra.TomarInstantaneaDirectorio() }
                : new(una.Destino, "touch x", TimeSpan.FromSeconds(10), 1024, TimeProvider.System) { SesionEsperada = otra };

            // Act
            una.Encolar(peticion);
            await peticion.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = peticion.IsRechazadaOtraSesion.Should().BeTrue();
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = _fabrica.Conexiones.Should().Be(0, "no se envió nada");
        }

        // La carrera entre GestorSesiones.Ejecutar (que ya eligió la sesión) y SesionShell.Encolar con un ssh_disconnect en medio:
        // la sesión ya está cerrada cuando la petición llega a Encolar. No se envía nada ni se conecta, y el aviso dice la causa
        // real: la sesión no llegó a conectarse y la descartó el ssh_disconnect (el texto de la sesión descartada, como en
        // ssh_set_cwd), que el error de las herramientas repite tras «la sesión ya estaba cerrada».
        [Fact]
        public async Task Encolar_EnUnaSesionYaCerrada_NoEnviaNadaYDiceQueEstaCerrada()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _ = Crear("10.0.0.5", isConConfiguracion: false);
            SesionShell sesion = _gestor!.ObtenerSesion("ventana.ejemplo");
            Peticion peticion = new(sesion.Destino, "touch x", TimeSpan.FromSeconds(10), 1024, TimeProvider.System) { SesionEsperada = sesion };
            _ = await _gestor.DesconectarAsync("ventana.ejemplo");

            // Act
            sesion.Encolar(peticion);
            await peticion.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = peticion.IsComandoEnviado.Should().BeFalse();
            _ = peticion.Aviso.Should().Be(SesionShell.MensajeDescartadaSinConectar("ana@ventana.ejemplo:22"));
            _ = _fabrica.Conexiones.Should().Be(0);
        }

        // Un contenido de 'bytes' volcado a la bandeja como lo haría el transporte, y el contexto de la llamada que lo lleva.
        private ContenidoVolcado Volcar(int bytes, out RequestContext<CallToolRequestParams> contexto)
        {
            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(Path.Combine(_directorio, "bandeja"), _directorio, "ana"), 1024);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"x\",\"ruta\":\"rel.txt\",\"contenido\":{JsonSerializer.Serialize(new string('x', bytes))}}}}}}}");
            int longitud = mensaje.Length;
            ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
            contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(9), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(9));
            return volcado;
        }
    }
}

using FluentAssertions;
using System.Linq;
using System.Text;
using System.Text.Json;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas
{
    public sealed partial class HerramientasSshTests
    {
        [Fact]
        public async Task Status_FiltraPorDestino()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("uno", "a").ComoComando();
            _ = await _herramientas.EjecutarAsync("dos", "b").ComoComando();

            // Act
            ResultadoEstado todo = _herramientas.Estado();
            ResultadoEstado filtrado = _herramientas.Estado("dos");

            // Assert
            _ = todo.Sesiones.Length.Should().Be(2);
            _ = todo.Peticiones.Length.Should().Be(2);
            _ = filtrado.Sesiones.Should().ContainSingle().Subject.Destino.Should().Be("ana@dos:22");
            _ = filtrado.Peticiones.Should().ContainSingle().Subject.Comando.Should().Be("b");
        }

        [Fact]
        public async Task Status_DevuelveComoMaximoVeintePeticionesLasMasRecientes()
        {
            // Arrange
            for (int i = 0; i < 25; i++)
                _ = await _herramientas.EjecutarAsync("uno", $"cmd{i}").ComoComando();
            _ = await _herramientas.EjecutarAsync("dos", "otro").ComoComando();

            // Act
            ResultadoEstado todo = _herramientas.Estado();
            ResultadoEstado filtrado = _herramientas.Estado("uno");

            // Assert
            _ = todo.Peticiones.Length.Should().Be(20);
            _ = todo.Peticiones[0].Comando.Should().Be("otro");
            _ = filtrado.Peticiones.Length.Should().Be(20);
            _ = filtrado.Peticiones[0].Comando.Should().Be("cmd24");
            _ = filtrado.Peticiones[^1].Comando.Should().Be("cmd5");
        }

        // ST1: ssh_status muestra qué herramienta y qué ruta, nunca el script interno ni el contenido (en base64 o tal cual) de
        // un archivo escrito o reemplazado.
        [Fact]
        public async Task Status_TrasEscribirYReemplazar_MuestraHerramientaYRutaSinContenidoNiBase64()
        {
            // Arrange
            const string Contenido = "CONTENIDO_ST_UNICO=clave-que-no-debe-salir\nsegunda linea del archivo\n";
            _ = await _herramientas.EscribirArchivoAsync("servidor", "nuevo.txt", Contenido, overwrite: true);
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "app.env", "linea 2", "REEMPLAZO_ST_UNICO");
            _ = await _herramientas.EjecutarAsync("servidor", "echo hola").ComoComando();

            // Act
            ResultadoEstado estado = _herramientas.Estado();
            string json = JsonSerializer.Serialize(estado, ContextoJsonNativeSsh.OpcionesHerramientas);

            // Assert
            _ = estado.Peticiones.Select(p => p.Comando).Should().Equal("echo hola", "[ssh_replace_file_content] /home/ana/app.env (escritura)", "[ssh_write_file] /home/ana/nuevo.txt");
            string[] fugas = [Contenido[..20], Convert.ToBase64String(Encoding.UTF8.GetBytes(Contenido))[..16], "linea 1", Convert.ToBase64String(Encoding.UTF8.GetBytes("linea 1\nREEMPLAZO_ST_UNICO"))[..16], "REEMPLAZO_ST_UNICO", "base64", "printf"];
            foreach (string fuga in fugas)
                _ = json.Should().NotContain(fuga);
        }

        // ST2: la lectura y la escritura de ssh_replace_file_content, y la validación y el export de ssh_set_cwd, son una sola
        // entrada de ssh_status (la de la petición más reciente de la llamada).
        [Fact]
        public async Task Status_ReemplazoYSetCwd_UnaEntradaPorLlamada()
        {
            // Arrange
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "app.env", "linea 2", "dos");
            _ = await _herramientas.FijarDirectorioAsync("servidor", "/var/www/proyecto");

            // Act
            ResultadoEstado estado = _herramientas.Estado();

            // Assert
            _ = estado.Peticiones.Select(p => p.Comando).Should().Equal("[ssh_set_cwd] /var/www/proyecto (fijación)", "[ssh_replace_file_content] /home/ana/app.env (escritura)");
        }

        // ST2/ST3: 20 peticiones internas (10 llamadas a ssh_replace_file_content, lectura y escritura) no se comen las ranuras:
        // los ssh_exec anteriores siguen en la lista, como antes de esas llamadas.
        [Fact]
        public async Task Status_VeintePeticionesInternas_SiguenMostrandoLosExecRecientes()
        {
            // Arrange
            for (int i = 0; i < 5; i++)
                _ = await _herramientas.EjecutarAsync("servidor", $"cmd{i}").ComoComando();
            for (int i = 0; i < 10; i++)
                _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", $"a{i}.txt", "linea 2", "dos");

            // Act
            ResultadoEstado estado = _herramientas.Estado();

            // Assert
            _ = estado.Peticiones.Length.Should().Be(15);
            _ = estado.Peticiones.Select(p => p.Comando).TakeLast(5).Should().Equal("cmd4", "cmd3", "cmd2", "cmd1", "cmd0");
        }

        // RC1: ssh_reset_shell con sinPerfil=true abre los shells siguientes con la petición 'exec' sin perfil (también sin
        // sesión previa: la crea), ssh_status lo muestra y el primer comando lo avisa; un reset sin la opción vuelve al login.
        [Fact]
        public async Task ResetSinPerfil_AbreLosShellsSinPerfilHastaUnResetNormal()
        {
            // Arrange
            ResultadoAccion sinPerfil = _herramientas.ReiniciarShell("servidor", sinPerfil: true);

            // Act
            ResultadoComando primero = await _herramientas.EjecutarAsync("servidor", "a").ComoComando();
            ResultadoEstado durante = _herramientas.Estado();
            _ = await _herramientas.EscribirArchivoAsync("servidor", "f.txt", "x", overwrite: true);
            ResultadoAccion normal = _herramientas.ReiniciarShell("servidor");
            ResultadoComando despues = await _herramientas.EjecutarAsync("servidor", "b").ComoComando();
            ResultadoEstado tras = _herramientas.Estado();

            // Assert
            _ = (sinPerfil.IsHecho, normal.IsHecho).Should().Be((true, true));
            _ = sinPerfil.Mensaje.Should().StartWith("No había sesión con ese destino").And.Contain("shell SIN PERFIL")
                .And.Contain("Lo usan ssh_exec, ssh_write_file, ssh_replace_file_content, ssh_set_cwd y la colocación de ssh_upload_file");
            _ = primero.Aviso.Should().Contain("Shell SIN PERFIL");
            _ = durante.Sesiones.Single().IsSinPerfil.Should().BeTrue();
            _ = despues.Aviso.Should().BeNull();
            _ = tras.Sesiones.Single().IsSinPerfil.Should().BeNull();
            _ = (_fabrica.Ultima!.AperturasShell, _fabrica.Ultima.AperturasSinPerfil).Should().Be((2, 1));
        }

        [Fact]
        public async Task Disconnect_YReset()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "a").ComoComando();

            // Act & Assert
            _ = _herramientas.ReiniciarShell("servidor").IsHecho.Should().BeTrue();
            _ = (await _herramientas.DesconectarAsync("servidor")).IsHecho.Should().BeTrue();
            _ = (await _herramientas.DesconectarAsync("servidor")).IsHecho.Should().BeFalse();
            _ = _herramientas.ReiniciarShell("servidor").IsHecho.Should().BeFalse();
        }

        // ssh_reset_shell con sinPerfil sobre un destino sin sesión: no descarta nada y la prepara sin conectar, y lo dice;
        // ssh_status la muestra sin conectar y ssh_disconnect la descarta sin decir que cerró una conexión. Con la sesión ya
        // conectada, el mensaje de siempre.
        [Fact]
        public async Task ResetSinPerfil_SinSesion_LoDiceYDisconnectNoCierraNingunaConexion()
        {
            // Act
            ResultadoAccion reset = _herramientas.ReiniciarShell("servidor", sinPerfil: true);
            EstadoSesion sesion = _herramientas.Estado().Sesiones.Single();
            ResultadoAccion desconexion = await _herramientas.DesconectarAsync("servidor");
            _ = await _herramientas.EjecutarAsync("servidor", "echo hola").ComoComando();
            ResultadoAccion resetConectada = _herramientas.ReiniciarShell("servidor", sinPerfil: true);
            ResultadoAccion desconexionConectada = await _herramientas.DesconectarAsync("servidor");

            // Assert
            _ = reset.IsHecho.Should().BeTrue();
            _ = reset.Mensaje.Should().StartWith("No había sesión con ese destino: no se ha descartado ningún shell.").And.Contain("se conectará con el próximo comando").And.Contain("SIN PERFIL");
            _ = (sesion.IsConectada, sesion.IsShellActivo, sesion.IsSinPerfil).Should().Be((false, false, true));
            _ = desconexion.Mensaje.Should().StartWith("Sesión sin conectar descartada: ana@servidor:22").And.NotContain("Conexión cerrada");
            _ = resetConectada.Mensaje.Should().StartWith("El próximo comando usará un shell nuevo SIN PERFIL");
            _ = desconexionConectada.Mensaje.Should().StartWith("Conexión cerrada: ana@servidor:22");
        }

        // ssh_disconnect dice cuántos canales aparte en curso corta el cierre (ssh_status los cuenta en canalesExecActivos);
        // sin ninguno, no lo menciona. Antes no lo decía nunca.
        [Fact]
        public async Task Disconnect_ConCanalesExecEnCurso_DiceCuantosCorta()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "a").ComoComando();
            ResultadoAccion sinCanales = await _herramientas.DesconectarAsync("servidor");
            using SemaphoreSlim bloqueo = new(0);
            _fabrica.BloqueoExec = bloqueo;
            Task<string>[] lecturas = [_herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3), _herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3)];
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.Ultima?.ExecActivos == 2);

            // Act
            ResultadoAccion desconexion = await _herramientas.DesconectarAsync("servidor");
            _ = bloqueo.Release(2);
            Exception?[] errores = [await Record.ExceptionAsync(() => lecturas[0].WaitAsync(TimeSpan.FromSeconds(5))), await Record.ExceptionAsync(() => lecturas[1].WaitAsync(TimeSpan.FromSeconds(5)))];

            // Assert
            _ = errores.Should().AllSatisfy(e => e.Should().BeOfType<NativeSshException>());
            _ = sinCanales.Mensaje.Should().NotContain("canal");
            _ = desconexion.Mensaje.Should().StartWith("Conexión cerrada: ana@servidor:22").And.Contain("El cierre cortó 2 canales aparte en curso");
        }

        // ssh_status muestra en su sesión la escritura al shell que lleva más que el umbral del aviso sin que el servidor la
        // acepte (escrituraBloqueada, con el aviso de SesionShell.AvisoEscrituraBloqueada), y deja de mostrarla cuando ya no la
        // hay; las demás sesiones no la llevan. Se mira el JSON que recibe el modelo.
        [Fact]
        public async Task Status_EscrituraAlShellBloqueada_SaleEnSuSesionHastaQueTermina()
        {
            // Arrange: la escritura del comando se queda dentro del canal (el servidor no la acepta) hasta soltarla.
            _ = await _herramientas.EjecutarAsync("otro", "a").ComoComando();
            _ = await _herramientas.EjecutarAsync("servidor", "b").ComoComando();
            SesionShell sesion = _gestor.ListarSesiones().Single(s => s.Destino.Clave == "ana@servidor:22");
            CanalFalso canal = _fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            canal.RetenerEscrituras(retencion);
            ResultadoComando retenido = await _herramientas.EjecutarAsync("servidor", "c", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => sesion.SegundosEnEscritura >= SesionShell.UmbralAvisoEscrituraBloqueada.TotalSeconds, TimeSpan.FromSeconds(10));

            // Act
            Dictionary<string, JsonElement> durante = SesionesDeEstado();
            retencion.Set();
            await EsperasPrueba.EsperarFinAsync(_gestor, retenido.Id);
            Dictionary<string, JsonElement> despues = SesionesDeEstado();

            // Assert
            _ = durante["ana@servidor:22"].TryGetProperty("escrituraBloqueada", out JsonElement aviso).Should().BeTrue();
            _ = aviso.GetString().Should().StartWith("El shell de ana@servidor:22 lleva ").And.Contain("intentando enviar datos que el servidor no acepta").And.Contain("ssh_disconnect");
            _ = durante["ana@otro:22"].TryGetProperty("escrituraBloqueada", out _).Should().BeFalse();
            _ = despues["ana@servidor:22"].TryGetProperty("escrituraBloqueada", out _).Should().BeFalse();
        }

        // El umbral es de 2 s (docs/herramientas.md: «2 s o más»): con 1 s de escritura atascada aún no hay aviso; con 2 s, sí.
        [Fact]
        public async Task EscrituraBloqueada_SaleALosDosSegundosYNoAntes()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "b").ComoComando();
            SesionShell sesion = _gestor.ListarSesiones().Single();
            CanalFalso canal = _fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            canal.RetenerEscrituras(retencion);
            ResultadoComando retenido = await _herramientas.EjecutarAsync("servidor", "c", esperarSegundos: 0).ComoComando();
            double? segundosAntes;
            string? avisoAntes;
            double? segundosTrasLeer;
            string? avisoDespues;
            try
            {
                // Act: el aviso con 1 s (entre dos lecturas de la duración) y con 2 s.
                await EsperasPrueba.EsperarHastaAsync(() => sesion.SegundosEnEscritura >= 1.0, TimeSpan.FromSeconds(10));
                segundosAntes = sesion.SegundosEnEscritura;
                avisoAntes = sesion.AvisoEscrituraBloqueada;
                segundosTrasLeer = sesion.SegundosEnEscritura;
                await EsperasPrueba.EsperarHastaAsync(() => sesion.SegundosEnEscritura >= 2.0, TimeSpan.FromSeconds(10));
                avisoDespues = sesion.AvisoEscrituraBloqueada;
            }
            finally
            {
                retencion.Set();
            }

            await EsperasPrueba.EsperarFinAsync(_gestor, retenido.Id);

            // Assert
            _ = segundosTrasLeer.Should().BeLessThan(2.0, "el aviso de antes se leyó con menos de 2 s ({0} s al empezar a leerlo)", segundosAntes);
            _ = avisoAntes.Should().BeNull("con menos de 2 s todavía no es una escritura bloqueada");
            _ = avisoDespues.Should().NotBeNull().And.StartWith("El shell de ana@servidor:22 lleva ");
        }

        // La escritura atascada en un shell anterior no siempre es de ssh_input: la del propio comando queda así si el servidor
        // cierra el canal sin haber leído. ssh_status no la atribuye a una entrada.
        [Fact]
        public async Task Status_ComandoAtascadoEnUnShellAnterior_NoSeAtribuyeAUnaEntrada()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "a").ComoComando();
            SesionShell sesion = _gestor.ListarSesiones().Single();
            CanalFalso canal = _fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            canal.RetenerEscrituras(retencion);
            ResultadoComando retenido = await _herramientas.EjecutarAsync("servidor", "c", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => sesion.SegundosEnEscritura >= SesionShell.UmbralAvisoEscrituraBloqueada.TotalSeconds, TimeSpan.FromSeconds(10));
            string? aviso;
            try
            {
                // Act: el servidor cierra el canal con la escritura del comando aún dentro.
                canal.Cerrar();
                await EsperasPrueba.EsperarHastaAsync(() => sesion.AvisoEscrituraBloqueada is { } a && !a.StartsWith("El shell de ", StringComparison.Ordinal), TimeSpan.FromSeconds(10));
                aviso = sesion.AvisoEscrituraBloqueada;
            }
            finally
            {
                retencion.Set();
            }

            await EsperasPrueba.EsperarFinAsync(_gestor, retenido.Id);

            // Assert
            _ = aviso.Should().NotBeNull().And.NotStartWith("Una entrada de ssh_input").And.Contain("shell anterior");
        }

        // También la de una entrada que sigue dentro de un shell anterior: ssh_cancel abandonó ese shell sin poder enviar Ctrl+C
        // y el comando siguiente ya va por otro, así que ningún comando en curso la avisa; solo ssh_status.
        [Fact]
        public async Task Status_EntradaAtascadaEnUnShellAnterior_SaleEnSuSesionHastaQueTermina()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            SesionShell sesion = _gestor.ListarSesiones().Single();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            CanalFalso viejo = _fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            viejo.RetenerEscrituras(retencion);
            Task<ResultadoComando> entrada = Task.Run(() => _herramientas.EnviarEntradaAsync(colgado.Id, "datos", esperarSegundos: 0).ComoComando());
            await EsperasPrueba.EsperarHastaAsync(() => viejo.EscriturasRetenidas == 1);
            _ = await _herramientas.CancelarAsync(colgado.Id);
            ResultadoComando siguiente = await _herramientas.EjecutarAsync("servidor", "siguiente").ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => sesion.AvisoEscrituraBloqueada is not null, TimeSpan.FromSeconds(10));

            // Act
            Dictionary<string, JsonElement> durante = SesionesDeEstado();
            retencion.Set();
            _ = await entrada.WaitAsync(TimeSpan.FromSeconds(10));
            Dictionary<string, JsonElement> despues = SesionesDeEstado();

            // Assert
            _ = siguiente.Salida.Should().Be("eco:siguiente\n");
            _ = durante["ana@servidor:22"].TryGetProperty("escrituraBloqueada", out JsonElement aviso).Should().BeTrue();
            _ = aviso.GetString().Should().StartWith("Una entrada de ssh_input enviada a un shell anterior de ana@servidor:22").And.Contain("ssh_disconnect");
            _ = despues["ana@servidor:22"].TryGetProperty("escrituraBloqueada", out _).Should().BeFalse();
        }

        // ssh_reset_shell con vaciarCola=true dice en su respuesta lo que quitó de la cola, con sus ids en el orden de la
        // cola: con una, en singular; con varias, en plural; sin ninguna, nada. Y siempre, detrás, que lo que estaba en marcha en
        // el destino y aún no había llegado a la cola tampoco llegará al shell.
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task ResetConVaciarCola_LaRespuestaDiceLoQueQuitoDeLaCola(int encoladas)
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            string[] ids = new string[encoladas];
            for (int i = 0; i < encoladas; i++)
                ids[i] = (await _herramientas.EjecutarAsync("servidor", $"hola{i}", esperarSegundos: 0).ComoComando()).Id;

            // Act
            ResultadoAccion reset = _herramientas.ReiniciarShell("servidor", vaciarCola: true);

            // Assert
            const string EnVuelo = " Lo que ya estaba en marcha en este destino y aún no había llegado a la cola (lo que esperaba a un ssh_set_cwd, el segundo paso de una herramienta, la colocación de una subida o de una escritura grande, la apertura del shell para medir el $HOME) tampoco llegará al shell (salvo el borrado de los temporales que deja native_ssh): falla sin enviar nada. Las bajadas, y una subida mientras manda su contenido a un temporal por canales aparte, siguen; esa subida no se coloca y su respuesta dice qué queda en el servidor.";
            string esperada = encoladas switch
            {
                0 => "El próximo comando usará un shell nuevo." + EnVuelo,
                1 => $"El próximo comando usará un shell nuevo. Se quitó 1 petición sin enviarla al servidor (esperaba en la cola, su turno para entrar en ella o su envío): {ids[0]}.{EnVuelo}",
                _ => $"El próximo comando usará un shell nuevo. Se quitaron 2 peticiones sin enviarlas al servidor (esperaban en la cola, su turno para entrar en ella o su envío): {ids[0]}, {ids[1]}.{EnVuelo}"
            };
            _ = reset.Mensaje.Should().Be(esperada);
        }

        // vaciarCola es false por defecto: ssh_reset_shell sin el parámetro no toca la cola. Lo que espera se ejecuta en el
        // shell nuevo y la respuesta no dice que quitara nada.
        [Fact]
        public async Task ResetSinVaciarCola_LoEncoladoSeEjecutaEnElShellNuevo()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            CanalFalso viejo = _fabrica.Ultima!.CanalActual!;
            ResultadoComando encolada = await _herramientas.EjecutarAsync("servidor", "hola", esperarSegundos: 0).ComoComando();

            // Act
            ResultadoAccion reset = _herramientas.ReiniciarShell("servidor");
            ResultadoComando final = await _herramientas.LeerSalidaAsync(encolada.Id, esperarSegundos: 15).ComoComando();

            // Assert
            _ = reset.Mensaje.Should().Be("El próximo comando usará un shell nuevo.");
            _ = (final.Estado, final.Salida).Should().Be((EstadoPeticionEnum.Completado, "eco:hola\n"));
            _ = _fabrica.Ultima.CanalActual.Should().NotBeSameAs(viejo, "lo encolado fue al shell nuevo");
        }

        // Las sesiones de ssh_status tal como las recibe el modelo (el JSON de la respuesta), por destino.
        private Dictionary<string, JsonElement> SesionesDeEstado()
        {
            string json = JsonSerializer.Serialize(_herramientas.Estado(), ContextoJsonNativeSsh.OpcionesHerramientas);
            using JsonDocument documento = JsonDocument.Parse(json);
            return documento.RootElement.GetProperty("sesiones").EnumerateArray().ToDictionary(e => e.GetProperty("destino").GetString()!, e => e.Clone());
        }
    }
}

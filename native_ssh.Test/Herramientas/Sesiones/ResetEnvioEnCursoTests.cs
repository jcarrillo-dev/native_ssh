using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Sesiones
{
    // ssh_reset_shell mientras el bucle de la cola envía un comando al shell (con el candado de escritura del canal tomado):
    // el servidor recibe la orden pedida entera o ninguna, la respuesta dice la verdad de cuál («no se ha modificado» solo si
    // no llegó nada), no se escribe nada en un canal que ya no es el vigente y quien espera la respuesta no despierta antes.
    // Cada ventana se fuerza con un gancho del bucle (OpcionesNativeSsh.*Prueba) que lanza el reset desde otro hilo y sigue en
    // cuanto el reset termina o se pone a esperar a que acabe la escritura en curso (ResetEsperandoEscrituraPrueba).
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan con await using en cada prueba.")]
    public sealed class ResetEnvioEnCursoTests
    {
        private const string Destino = "ana@servidor";
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(10);

        private static RespuestaFalsa Guion(string comando) =>
            comando.Contains("base64 -d", StringComparison.Ordinal) ? SimularEscritura(comando) : new($"eco:{comando}\n", 0);

        private static RespuestaFalsa SimularEscritura(string comando)
        {
            const string Asignacion = "\nmarca=";
            int posicion = comando.IndexOf(Asignacion, StringComparison.Ordinal) + Asignacion.Length;
            string marca = $"__NS_W_{comando[posicion..(posicion + 32)]}__ ";
            return new($"{marca}fase colocando\n{marca}fase colocado\n{marca}limpio colocado - - - - 23\n", 0);
        }

        // Lanza ssh_reset_shell desde otro hilo y vuelve en cuanto termina o se pone a esperar la escritura en curso (sin esperas
        // fijas: lo que pase antes). Nunca lanza: el gancho corre dentro del bucle de la sesión.
        private sealed class ResetDesdeLaVentana(Func<HerramientasSsh> herramientas)
        {
            private int _isDisparado;

            public TaskCompletionSource Esperando { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<string>? Reset { get; private set; }

            public void Disparar()
            {
                if (Interlocked.Exchange(ref _isDisparado, 1) != 0)
                    return;

                Reset = Task.Run(() => herramientas().ReiniciarShell(Destino).Mensaje);
                _ = Task.WaitAny([Reset, Esperando.Task], Limite);
            }
        }

        private static GestorSesiones Crear(FabricaFalsa fabrica, OpcionesNativeSsh opciones) =>
            new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);

        // Un comando de más de 64 KiB (Peticion.MaxCaracteresRetenidos), con el reset justo antes de leerlo para enviarlo: al
        // servidor le llega entero o nada, nunca cortado (antes, terminar la petición recortaba Comando y se enviaba lo
        // recortado: con «… /srv/tmp» + «/subcarpeta_segura», el «rm» de detrás iría a /srv/tmp).
        [Fact]
        public async Task ResetAntesDeLeerElComando_AlServidorLeLlegaEnteroONada()
        {
            // Arrange
            string prefijo = "# " + new string('x', 65520) + "\necho /srv/tmp";
            _ = prefijo.Length.Should().Be(Peticion.MaxCaracteresRetenidos);
            string completo = prefijo + "/subcarpeta_segura";
            // La orden larga no termina: con la respuesta inmediata del guion, su marcador podía llegar antes de que el reset
            // decidiera, y entonces termina con su código (la regla del marcador ya recibido, que tiene su propia prueba).
            FabricaFalsa fabrica = new(comando => comando.Contains("echo /srv/tmp", StringComparison.Ordinal) ? new RespuestaFalsa(string.Empty, Comportamiento: ComportamientoFalsoEnum.Colgado) : Guion(comando));
            HerramientasSsh? h = null;
            ResetDesdeLaVentana ventana = new(() => h!);
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                TrasDecidirEnvioPrueba = p =>
                {
                    if (p.Herramienta is null && p.Comando.Length > Peticion.MaxCaracteresRetenidos)
                        ventana.Disparar();
                },
                ResetEsperandoEscrituraPrueba = () => ventana.Esperando.TrySetResult()
            };
            await using GestorSesiones gestor = Crear(fabrica, opciones);
            h = new HerramientasSsh(gestor, opciones);
            _ = await h.EjecutarAsync(Destino, "hola", esperarSegundos: 5).ComoComando();
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim cierre = new(false);
            viejo.RetenerCierre(cierre);

            // Act: la petición siguiente termina antes de soltar el cierre del canal viejo; para entonces el bucle ya acabó con
            // la primera, también con lo que fuera a escribir en ese canal.
            Peticion p;
            Peticion siguiente;
            try
            {
                p = gestor.Ejecutar(Destino, completo, Limite);
                await p.Finalizacion.WaitAsync(Limite);
                _ = await ventana.Reset!.WaitAsync(Limite);
                siguiente = gestor.Ejecutar(Destino, "despues", Limite);
                await siguiente.Finalizacion.WaitAsync(Limite);
            }
            finally
            {
                cierre.Set();
            }

            await EsperasPrueba.EsperarHastaAsync(() => viejo.IsCerrado);

            // Assert
            string[] recibidos = [.. fabrica.Ultima.Comandos.Where(c => c.Contains("echo /srv/tmp", StringComparison.Ordinal))];
            string visto = $"estado={p.Estado} envioIniciado={p.IsEnvioIniciado} recibidos=[{string.Join(" | ", recibidos.Select(c => c[^40..]))}]";
            _ = recibidos.Should().NotContain(c => !c.EndsWith("echo /srv/tmp/subcarpeta_segura", StringComparison.Ordinal) || c.Length != completo.Length, "al servidor le llega la orden pedida o ninguna: " + visto);
            _ = recibidos.Length.Should().BeLessThanOrEqualTo(1, visto);
            _ = p.IsEnvioIniciado.Should().Be(recibidos.Length == 1, "la petición dice si su comando llegó al shell: " + visto);
            _ = p.Estado.Should().Be(EstadoPeticionEnum.Cancelado, visto);
            _ = viejo.IsCerrado.Should().BeTrue(visto);
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, visto);
        }

        // Una escritura con el envío ya compuesto y el reset justo antes de mandarlo: «no se ha modificado» solo si no llegó
        // nada al servidor; si llegó, el error dice que pudo escribirse (antes decía «No se llegó a ejecutar: … no se ha
        // modificado» y después se escribía en el canal viejo).
        [Fact]
        public async Task ResetConLaEscrituraCompuesta_SoloDiceNoSeHaModificadoSiNoLlegoNada()
        {
            // Arrange: la escritura no termina (como en la prueba del envío de la orden larga: si su marcador llegara antes de que
            // el reset decidiera, terminaría bien, que es otro caso).
            FabricaFalsa fabrica = new(comando => comando.Contains("base64 -d", StringComparison.Ordinal) ? new RespuestaFalsa(string.Empty, Comportamiento: ComportamientoFalsoEnum.Colgado) : Guion(comando));
            HerramientasSsh? h = null;
            ResetDesdeLaVentana ventana = new(() => h!);
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                AntesDeEnviarComandoPrueba = p =>
                {
                    if (p.Herramienta == "ssh_write_file")
                        ventana.Disparar();
                },
                ResetEsperandoEscrituraPrueba = () => ventana.Esperando.TrySetResult()
            };
            await using GestorSesiones gestor = Crear(fabrica, opciones);
            h = new HerramientasSsh(gestor, opciones);
            _ = await h.EjecutarAsync(Destino, "hola", esperarSegundos: 5).ComoComando();
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim cierre = new(false);
            viejo.RetenerCierre(cierre);

            // Act: la llamada siguiente termina antes de soltar el cierre del canal viejo; para entonces el bucle ya acabó con
            // la escritura, también con lo que fuera a escribir en ese canal.
            Exception? error;
            try
            {
                error = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, "/srv/critico.conf", "DATOS_ESCRITOS_EN_SERVIDOR", overwrite: true));
                _ = await ventana.Reset!.WaitAsync(Limite);
                _ = await h.EjecutarAsync(Destino, "despues", esperarSegundos: 5).ComoComando();
            }
            finally
            {
                cierre.Set();
            }

            await EsperasPrueba.EsperarHastaAsync(() => viejo.IsCerrado);

            // Assert
            bool isLlego = viejo.DatosRecibidos.Any(d => Encoding.UTF8.GetString(d).Contains("DATOS_ESCRITOS_EN_SERVIDOR", StringComparison.Ordinal));
            string visto = $"llegó={isLlego} error={error?.GetType().Name} '{error?.Message}'";
            _ = error.Should().NotBeNull(visto);
            _ = error!.Message.Contains("no se ha modificado", StringComparison.Ordinal).Should().Be(!isLlego, "«no se ha modificado» solo cuando no llegó nada al servidor: " + visto);
            _ = viejo.IsCerrado.Should().BeTrue(visto);
        }

        // El reset llega justo antes de que el comando se escriba en el terminal: espera a que termine esa escritura y solo
        // entonces cierra el canal y da la respuesta; hasta entonces el canal sigue siendo el vigente y la petición no ha
        // terminado. La respuesta dice que el comando pudo ejecutarse (llegó entero al shell viejo).
        [Fact]
        public async Task ResetDuranteLaEscrituraDelComando_EsperaAQueTermineYNoDespiertaAntes()
        {
            // Arrange: el comando no termina (sin su marcador final, el reset se queda con su final). Con la respuesta inmediata del
            // guion, su marcador podía llegar antes de que el reset decidiera, y entonces termina con su código, que es otro caso.
            FabricaFalsa fabrica = new(comando => comando == "orden_fantasma" ? new RespuestaFalsa(string.Empty, Comportamiento: ComportamientoFalsoEnum.Colgado) : Guion(comando));
            HerramientasSsh? h = null;
            GestorSesiones? g = null;
            ResetDesdeLaVentana ventana = new(() => h!);
            bool? isTerminadaAlEscribir = null;
            bool? isVigenteAlEscribir = null;
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                AntesDeEscribirEnElShellPrueba = (origen, p) =>
                {
                    if (origen != SesionShell.EscrituraEnum.Comando || p is not { Comando: "orden_fantasma" })
                        return;

                    ventana.Disparar();
                    isTerminadaAlEscribir = p.IsFinalizada;
                    isVigenteAlEscribir = g!.ListarSesiones().Single().IsShellActivo;
                },
                ResetEsperandoEscrituraPrueba = () => ventana.Esperando.TrySetResult()
            };
            await using GestorSesiones gestor = Crear(fabrica, opciones);
            (h, g) = (new HerramientasSsh(gestor, opciones), gestor);
            _ = await h.EjecutarAsync(Destino, "hola", esperarSegundos: 5).ComoComando();
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim cierre = new(false);
            viejo.RetenerCierre(cierre);

            // Act
            Peticion p;
            try
            {
                p = gestor.Ejecutar(Destino, "orden_fantasma", Limite);
                await p.Finalizacion.WaitAsync(Limite);
                _ = await ventana.Reset!.WaitAsync(Limite);
            }
            finally
            {
                cierre.Set();
            }

            await EsperasPrueba.EsperarHastaAsync(() => viejo.IsCerrado);

            // Assert
            string visto = $"terminadaAlEscribir={isTerminadaAlEscribir} vigenteAlEscribir={isVigenteAlEscribir} estado={p.Estado} '{p.Aviso}' envioIniciado={p.IsEnvioIniciado}";
            _ = isTerminadaAlEscribir.Should().BeFalse("quien espera la respuesta no despierta antes de que termine la escritura y se cierre el canal: " + visto);
            _ = isVigenteAlEscribir.Should().BeTrue("no se escribe en un canal que ya no es el vigente: " + visto);
            _ = (p.Estado, p.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, (string?)SesionShell.AvisoCerradoPorReset), visto);
            _ = p.IsEnvioIniciado.Should().BeTrue("llegó al shell viejo: la respuesta dice que pudo ejecutarse; " + visto);
            _ = fabrica.Ultima.Comandos.Count(c => c == "orden_fantasma").Should().Be(1, visto);
            _ = viejo.IsCerrado.Should().BeTrue(visto);
        }
    }
}

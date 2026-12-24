using FluentAssertions;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas
{
    public sealed partial class HerramientasSshTests
    {
        [Fact]
        public async Task Exec_EsperaYDevuelveResultado()
        {
            // Arrange
            ResultadoComando resultado = await _herramientas.EjecutarAsync("servidor", "hola").ComoComando();

            // Act & Assert
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = resultado.CodigoSalida.Should().Be(2);
            _ = resultado.Salida.Should().Be("eco:hola\n");
            _ = resultado.Destino.Should().Be("ana@servidor:22");
            _ = resultado.HasMasSalida.Should().BeFalse();
            _ = resultado.SegundosSinSalida.Should().BeNull();
        }

        // El aviso de espera fija es solo un mensaje: con 'sleep 60' y con 'sleep 06' (mismo largo, por debajo del umbral) el
        // bloque de control es el mismo JSON salvo el id, los tiempos medidos (redondeados a 0,1 s, pueden caer a cada lado) y
        // el aviso, y la salida es la misma.
        [Fact]
        public async Task Exec_EsperaFijaEncadenada_SoloAnadeElAviso()
        {
            // Act
            CallToolResult largo = await _herramientas.EjecutarAsync("servidor", "sleep 60; echo fin");
            CallToolResult corto = await _herramientas.EjecutarAsync("servidor", "sleep 06; echo fin");

            // Assert
            string controlLargo = ((TextContentBlock)largo.Content[0]).Text;
            string controlCorto = ((TextContentBlock)corto.Content[0]).Text;
            using JsonDocument documentoLargo = JsonDocument.Parse(controlLargo);
            using JsonDocument documentoCorto = JsonDocument.Parse(controlCorto);
            _ = documentoLargo.RootElement.GetProperty("aviso").GetString().Should().StartWith("Sugerencia de rendimiento: Has esperado un tiempo fijo con 'sleep'");
            _ = documentoCorto.RootElement.TryGetProperty("aviso", out _).Should().BeFalse();
            string[] camposLargo = [.. documentoLargo.RootElement.EnumerateObject().Where(p => p.Name is not ("id" or "aviso" or "segundosEjecucion" or "segundosSinSalida")).Select(p => p.ToString())];
            string[] camposCorto = [.. documentoCorto.RootElement.EnumerateObject().Where(p => p.Name is not ("id" or "segundosEjecucion" or "segundosSinSalida")).Select(p => p.ToString())];
            _ = camposLargo.Should().Equal(camposCorto);
            _ = ((TextContentBlock)largo.Content[1]).Text.Replace("60", "06", StringComparison.Ordinal).Should().Be(((TextContentBlock)corto.Content[1]).Text);
        }

        [Fact]
        public async Task Exec_SinEsperar_DevuelveEjecutando_YLuegoSePuedeCancelar()
        {
            // Arrange
            ResultadoComando parcial = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            // La salida entera desde 0: la respuesta de ssh_exec pudo dar ya parte de ella, y el bash falso la da en trozos
            // de 7 bytes, así que se espera al texto entero y no al primer byte.
            await EsperasPrueba.EsperarSalidaAsync(_gestor, parcial.Id, "empezando\n");
            ResultadoComando enCurso = await _herramientas.LeerSalidaAsync(parcial.Id, desdeByte: 0).ComoComando();

            // Act
            ResultadoComando cancelado = await _herramientas.CancelarAsync(parcial.Id).ComoComando();

            // Assert
            _ = enCurso.CodigoSalida.Should().BeNull();
            _ = enCurso.Estado.Should().Be(EstadoPeticionEnum.Ejecutando);
            _ = enCurso.SegundosSinSalida.Should().NotBeNull();
            _ = enCurso.Salida.Should().Be("empezando\n");
            _ = cancelado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = cancelado.CodigoSalida.Should().Be(130);
        }

        // ssh_cancel espera lo que tarda, como mucho, una cancelación: EsperaTrasCtrlC, 1,75 s para el SIGHUP y 1 s al cierre que el servidor no
        // confirma. Con menos, contesta sin el estado final.
        [Fact]
        public async Task Cancel_EsperaLoQueTardaLaCancelacionMasLarga()
        {
            // Arrange: la herramienta cuenta con 1 s; la sesión sigue esperando al shell mucho después, y la espera se agota.
            OpcionesNativeSsh opciones = _opciones with { EsperaTrasCtrlC = TimeSpan.FromSeconds(30) };
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) });
            string id = (await herramientas.EjecutarAsync("servidor", "ignora_ctrlc", esperarSegundos: 0).ComoComando()).Id;
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(id).IsInicioVisto);

            // Act
            long desde = Stopwatch.GetTimestamp();
            ResultadoComando r = await herramientas.CancelarAsync(id).ComoComando();
            TimeSpan duracion = Stopwatch.GetElapsedTime(desde);

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Ejecutando);
            _ = duracion.Should().BeGreaterThan(TimeSpan.FromSeconds(3.9));
        }

        // ssh_cancel de un comando antes de que el shell haya dado nada de su envío: el recuento de la cola del comando anterior
        // (__NSN_<id anterior>_<n>__) y la marca de inicio del cancelado (__NSS_<id>__) llegan tras el Ctrl+C. Son del
        // protocolo: la salida del cancelado es solo la suya (antes llevaba esas dos líneas delante).
        [Fact]
        public async Task Exec_CanceladoAntesDeQueLleguenSusMarcas_LaSalidaNoLlevaLineasDelProtocolo()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "hola").ComoComando();
            CanalFalso canal = _fabrica.Ultima!.CanalActual!;
            canal.RetenerSalidaDesdeElSiguienteEnvioHastaCtrlC();
            ResultadoComando parcial = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            Peticion peticion = _gestor.BuscarPeticion(parcial.Id);
            await EsperasPrueba.EsperarHastaAsync(() => peticion.IsComandoEnviado, TimeSpan.FromSeconds(10));

            // Act
            ResultadoComando cancelado = await _herramientas.CancelarAsync(parcial.Id).ComoComando();

            // Assert
            _ = canal.EmisionesRetenidas.Should().BeGreaterThan(0, "el recuento y la marca de inicio tienen que llegar tras el Ctrl+C");
            _ = cancelado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = EsperasPrueba.TextoSalida(peticion).Should().Be("empezando\n");
        }

        [Fact]
        public async Task Output_PaginaConSiguienteByte()
        {
            // Arrange
            ResultadoComando primera = await _herramientas.EjecutarAsync("servidor", "largo").ComoComando();
            string texto = primera.Salida;
            ResultadoComando actual = primera;
            for (int vuelta = 0; actual.HasMasSalida; vuelta++)
            {
                long anterior = actual.SiguienteByte;
                actual = await _herramientas.LeerSalidaAsync(primera.Id, actual.SiguienteByte).ComoComando();
                _ = PaginasPrueba.Avanza(anterior, actual.SiguienteByte, vuelta);
                texto += actual.Salida;
            }

            // Act & Assert
            _ = primera.HasMasSalida.Should().BeTrue();
            _ = primera.SiguienteByte.Should().Be(16);
            _ = texto.Should().Be(string.Concat(Enumerable.Range(0, 10).Select(i => $"linea {i}\n")));
        }

        // Ciclos de «ssh_exec con esperarSegundos=0 + ssh_input con una línea de más, sin leer el final», con el comando
        // siguiente siempre encolado: cada petición trae lo que la anterior no leyó y la sesión la enlaza a la anterior, cuyo
        // aviso aún no ha dado nadie. Una vez dado, el enlace no se conserva: la cadena no crece con los ciclos (antes crecía 1
        // por ciclo, retenía todas las peticiones y cada respuesta la recorría entera, de forma recursiva, hasta desbordar la
        // pila del servidor).
        [Fact]
        public async Task CiclosConAvisoSinLeerElFinal_LaCadenaDeAvisosNoCrece()
        {
            // Arrange
            const int Ciclos = 200;
            (_, GestorSesiones gestor, HerramientasSsh herramientas) = CrearConSalidaPequena();
            await using GestorSesiones gestorLiberable = gestor;
            _ = await herramientas.EjecutarAsync("servidor", "hola", esperarSegundos: 10).ComoComando();
            ResultadoComando actual = await herramientas.EjecutarAsync("servidor", "pregunta", esperarSegundos: 0).ComoComando();
            int avisos = 0;
            Peticion? ultima = null;

            // Act
            for (int k = 0; k < Ciclos; k++)
            {
                ResultadoComando siguiente = await herramientas.EjecutarAsync("servidor", "pregunta", esperarSegundos: 0).ComoComando();
                Peticion peticion = gestor.BuscarPeticion(actual.Id);
                await EsperasPrueba.EsperarHastaAsync(() => peticion.IsComandoEnviado && peticion.Salida.Longitud > 0);
                ResultadoComando entrada = await herramientas.EnviarEntradaAsync(actual.Id, "ana\nuno", esperarSegundos: 0).ComoComando();
                avisos += entrada.Aviso?.Contains("no leyó", StringComparison.Ordinal) == true ? 1 : 0;
                await peticion.Finalizacion.WaitAsync(TimeSpan.FromSeconds(10));
                ultima = gestor.BuscarPeticion(siguiente.Id);
                actual = siguiente;
            }

            int largo = 0;
            for (Peticion? p = ultima?.AnteriorConTecleadoDescartado; p is not null; p = p.AnteriorConTecleadoDescartado)
                largo++;
            Peticion ultimaPregunta = gestor.BuscarPeticion(actual.Id);
            await EsperasPrueba.EsperarHastaAsync(() => ultimaPregunta.IsComandoEnviado && ultimaPregunta.Salida.Longitud > 0);
            _ = await herramientas.EnviarEntradaAsync(actual.Id, "ana", esperarSegundos: 5).ComoComando();
            ResultadoComando final = await herramientas.EjecutarAsync("servidor", "hola", esperarSegundos: 10).ComoComando();

            // Assert
            _ = largo.Should().BeLessThanOrEqualTo(2);
            _ = avisos.Should().BeGreaterThan(Ciclos / 2, "las respuestas de ssh_input siguen dando el aviso de la petición anterior");
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Completado);
        }

        // Una cadena de avisos sin dar mucho más larga que el tope: el recorrido es iterativo (no desborda la pila) y da como
        // mucho Peticion.MaxAvisosTecleadoEnlazados avisos, los de las más recientes.
        [Fact]
        public void AvisosTecleadoDeAnteriores_CadenaMuyLarga_NoDesbordaYSeQuedaEnElTope()
        {
            // Arrange
            _ = DestinoSsh.TryParse("ana@servidor", "ana", out DestinoSsh destino);
            Peticion? anterior = null;
            for (int k = 0; k < 100_000; k++)
            {
                Peticion peticion = new(destino, "x", TimeSpan.FromSeconds(1), 16, TimeProvider.System);
                peticion.FijarLineasTecleadoDescartadas(1, $"c{k}");
                peticion.FijarAnteriorConTecleadoDescartado(anterior);
                anterior = peticion;
            }

            // Act
            string? avisos = HerramientasSsh.AvisosTecleadoDeAnteriores(anterior);

            // Assert
            string texto = avisos ?? string.Empty;
            int apariciones = texto.Split("no leyó").Length - 1;
            _ = apariciones.Should().Be(Peticion.MaxAvisosTecleadoEnlazados);
            _ = texto.Should().Contain("el comando c99999 no leyó").And.NotContain($"el comando c{99_999 - Peticion.MaxAvisosTecleadoEnlazados} no leyó");
            _ = texto.IndexOf($"el comando c{100_000 - Peticion.MaxAvisosTecleadoEnlazados} ", StringComparison.Ordinal).Should().BeLessThan(texto.IndexOf("el comando c99999 ", StringComparison.Ordinal), "del más antiguo al más reciente");
        }

        // Los avisos que la compactación soltó por el tope los resume la respuesta: cuántos comandos y cuántas líneas, una
        // sola vez, para que la respuesta siga diciendo exactamente cuántas líneas se descartaron (antes,
        // con más de 16 pendientes no decía que hubo más).
        [Fact]
        public void DescribirAvisosOmitidos_DiceCuantosComandosYLineasUnaSolaVez()
        {
            // Arrange
            AvisosTecleadoOmitidos omitidos = new();
            omitidos.Sumar(3);
            omitidos.Sumar(1);

            // Act
            string? aviso = HerramientasSsh.DescribirAvisosOmitidos(omitidos);

            // Assert
            _ = aviso.Should().Be($"Además, otros 2 comandos anteriores no leyeron 4 líneas de entrada tecleada con ssh_input: se descartaron sin ejecutarse (ninguna se ejecutó como orden). No se detallan uno por uno: cada respuesta detalla como mucho {Peticion.MaxAvisosTecleadoEnlazados}.");
            _ = HerramientasSsh.DescribirAvisosOmitidos(omitidos).Should().BeNull();
            _ = HerramientasSsh.DescribirAvisosOmitidos(null).Should().BeNull();
        }

        [Theory]
        [InlineData("pm2 list | grep online")]
        [InlineData("systemctl status mi-app | grep Active")]
        [InlineData("npm test |& grep FAILED")]
        [InlineData("cat app.log |grep error")]
        [InlineData("pm2 list | egrep online")]
        [InlineData("cat app.log | fgrep error")]
        public async Task Exec_ConTuberiasGrep_NoGeneraAviso(string comando)
        {
            // Act
            ResultadoComando resultado = await _herramientas.EjecutarAsync("servidor", comando).ComoComando();

            // Assert
            _ = resultado.Aviso.Should().BeNull();
        }

        [Theory]
        [InlineData("grep -rn 'list_team_names' src/")]
        [InlineData("rgrep patron .")]
        [InlineData("egrep -rn patron src/")]
        [InlineData("fgrep 'texto' archivo.txt")]
        public async Task Exec_ConGrepDisco_GeneraAvisoSearch(string comando)
        {
            // Act
            ResultadoComando resultado = await _herramientas.EjecutarAsync("servidor", comando).ComoComando();

            // Assert
            _ = resultado.Aviso.Should().NotBeNull();
            _ = resultado.Aviso.Should().Contain("ssh_search");
        }

        [Theory]
        [InlineData("false || grep 'error' app.log")]
        [InlineData("false ||grep 'error' app.log")]
        [InlineData("false || egrep 'error' app.log")]
        [InlineData("false ||egrep 'error' app.log")]
        public async Task Exec_ConOrLogicoGrep_GeneraAvisoSearch(string comando)
        {
            // Act
            ResultadoComando resultado = await _herramientas.EjecutarAsync("servidor", comando).ComoComando();

            // Assert
            _ = resultado.Aviso.Should().NotBeNull();
            _ = resultado.Aviso.Should().Contain("ssh_search");
        }

        [Fact]
        public async Task Exec_ConFindDisco_GeneraAvisoFind()
        {
            // Act
            ResultadoComando resultado = await _herramientas.EjecutarAsync("servidor", "find . -name '*.py'").ComoComando();

            // Assert
            _ = resultado.Aviso.Should().NotBeNull();
            _ = resultado.Aviso.Should().Contain("ssh_find");
        }

        [Fact]
        public async Task Exec_ConCdEncadenado_GeneraAvisoSetCwd()
        {
            // Act
            ResultadoComando resultado = await _herramientas.EjecutarAsync("servidor", "cd /srv/app && npm test").ComoComando();

            // Assert
            _ = resultado.Aviso.Should().NotBeNull();
            _ = resultado.Aviso.Should().Contain("ssh_set_cwd");
        }

        [Fact]
        public async Task Exec_ConCombinacionCdYGrep_GeneraAvisoCombinado()
        {
            // Act
            ResultadoComando resultado = await _herramientas.EjecutarAsync("servidor", "cd /srv/app && grep -rn 'algo' src/").ComoComando();

            // Assert
            _ = resultado.Aviso.Should().NotBeNull();
            _ = resultado.Aviso.Should().Contain("ssh_set_cwd");
            _ = resultado.Aviso.Should().Contain("ssh_search");
        }
    }
}

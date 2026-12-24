using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas
{
    // Lo dado (Peticion.SiguienteSinDar) nunca pasa de lo que se puede dar. Solo lo mueve una página pedida desde lo dado o antes
    // (sin desdeByte, o con uno que no pasa de lo dado; ssh_exec y ssh_cancel piden desde 0): una pedida más
    // adelante (un salto con desdeByte, más allá del final o dentro de lo que se retiene por si es el principio de un secreto)
    // no lo mueve, dé lo que dé, porque lo de en medio aún no lo dio ninguna respuesta. Así la respuesta siguiente sin desdeByte
    // empieza delante del secreto a medias y lo tapa entero cuando se completa, si cabe en lo que lee (la página de 64 KiB más
    // el margen): antes, tras un salto, empezaba donde acabó el salto, y con más de 4 KiB de secuencias en medio no veía el
    // principio del secreto y daba su final. Y, con la salida terminada, lo que al final puede ser el principio de un secreto
    // sale como la marca, también con una secuencia o un BEL en medio, como en crudo; también cuando la termina una interrupción
    // de native_ssh (ssh_cancel, el plazo), aunque detrás llegue lo que escribe quien mata el programa.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class LoDadoYLoRetenidoTests : IAsyncLifetime
    {
        private const string Destino = "ana@10.0.0.5";

        private const string Secreto = "Zq7Lp2Xw9Rk4Tn6M";

        // Una salida de más de 1 MiB (el tope del búfer de una petición): se suelta lo de delante.
        private const int TamanoEnorme = (1536 * 1024) + 1;

        // Una salida de 200 001 bytes, que cabe en el búfer: más de tres páginas.
        private const int TamanoLargo = 200_001;

        private readonly FabricaFalsa _fabrica = new(Guion);
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
        }

        // Lo que imprime el programa antes de pedir entrada (el principio del secreto, con lo que lleve detrás) y, al recibirla,
        // el resto del secreto.
        private static readonly Dictionary<string, (string Antes, string Despues)> Programas = new(StringComparer.Ordinal)
        {
            ["csi6000"] = ("A:Zq7Lp2\u001b[" + new string('1', 6000) + "m", "Xw9Rk4Tn6M fin\n"),
            ["csi3000"] = ("A:Zq7Lp2\u001b[" + new string('1', 3000) + "m", "Xw9Rk4Tn6M fin\n"),
            ["color"] = ("A:Zq7Lp2\u001b[31m", "Xw9Rk4Tn6M fin\n"),
            ["crudo"] = ("A:Zq7Lp2", "Xw9Rk4Tn6M fin\n"),
            ["color_detras"] = ("A:Zq7Lp2Xw9\u001b[0m", "Rk4Tn6M fin\n"),
            // La sonda de seg: la mitad del secreto, una CSI de 6000 bytes y la otra mitad de su principio.
            ["csi_en_medio"] = ("A:Zq7\u001b[" + new StringBuilder().Insert(0, "1;", 3000).ToString() + "mLp2", "\u001b[0mXw9Rk4Tn6M:B\n"),
            // Piden el secreto, imprimen su principio con una secuencia o un BEL en medio, o sin nada, y terminan sin el resto.
            ["terminada_color"] = ("clave: ", "A:Zq7\u001b[31mLp2"),
            ["terminada_bel"] = ("clave: ", "A:Zq7Lp2Xw\u00079Rk4Tn6"),
            ["terminada_head"] = ("clave: ", "token=\u001b[1;31mZq7L\u001b[0mp2Xw9Rk4T"),
            ["terminada_crudo"] = ("clave: ", "A:Zq7Lp2"),
        };

        // Programas que imprimen el principio del secreto (registrado antes, en la sesión) y se quedan parados hasta que Ctrl+C los
        // mata; detrás llega lo que escribe quien lo mata: el salto de bash y, delante, lo que el programa ya había escrito y aún no
        // había llegado, o lo que dice al recibir la señal. El último ignora Ctrl+C.
        private static readonly Dictionary<string, (string Salida, string? TrasCtrlC, ComportamientoFalsoEnum Comportamiento)> Interrumpidos = new(StringComparer.Ordinal)
        {
            ["corte_crudo"] = ("A:Zq7Lp2", "\n", ComportamientoFalsoEnum.Colgado),
            ["corte_color"] = ("A:Zq7\u001b[31mLp2", "\n", ComportamientoFalsoEnum.Colgado),
            ["corte_en_vuelo"] = ("A:Zq7", "Lp2\n", ComportamientoFalsoEnum.Colgado),
            ["corte_aviso"] = ("A:Zq7Lp2", "interrumpido\n", ComportamientoFalsoEnum.Colgado),
            ["corte_sigue"] = ("A:Zq7", "Lp2Xw9Rk4Tn6M fin\n", ComportamientoFalsoEnum.Colgado),
            ["corte_ignorado"] = ("A:Zq7Lp2", null, ComportamientoFalsoEnum.IgnoraCtrlC),
            // Nada llegó antes del Ctrl+C: el principio y el salto llegan detrás (el byte anotado es el 0).
            ["corte_sin_nada_antes"] = ("", "Zq7Lp2\n", ComportamientoFalsoEnum.Colgado),
            // Detrás del Ctrl+C llegan 70000 'x', el principio y el salto: la página del final empieza mucho después del byte
            // anotado.
            ["corte_lejos"] = ("A:", new string('x', 70000) + "Zq7Lp2\n", ComportamientoFalsoEnum.Colgado),
            // Más de tres páginas escritas antes del Ctrl+C: las primeras acaban antes del byte anotado.
            ["corte_largo"] = (new string('a', TamanoLargo - 1) + "\n", "\n", ComportamientoFalsoEnum.Colgado),
        };

        public static TheoryData<string> Casos => ["csi6000", "csi3000", "color", "crudo"];

        private static RespuestaFalsa Guion(string comando) =>
            comando == "pregunta" ? new("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada)
            : comando == "largo" ? new(new string('a', TamanoLargo - 1) + "\n", 0)
            : comando == "enorme" ? new(new string('x', TamanoEnorme - 1) + "\n", 0)
            : Programas.TryGetValue(comando, out (string Antes, string Despues) programa) ? new(programa.Antes, 0, ComportamientoFalsoEnum.PideEntrada, TrasEntrada: programa.Despues)
            : Interrumpidos.TryGetValue(comando, out (string Salida, string? TrasCtrlC, ComportamientoFalsoEnum Comportamiento) corte) ? new(corte.Salida, 0, corte.Comportamiento, TrasCtrlC: corte.TrasCtrlC)
            : new($"eco:{comando}\n", 0);

        private HerramientasSsh Crear()
        {
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(resolver: static (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)))
            };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        private async Task RegistrarSecretoAsync(HerramientasSsh h)
        {
            ResultadoComando pregunta = await h.EjecutarAsync(Destino, "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, pregunta.Id, "¿Nombre?");
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(pregunta.Id, Secreto, esperarSegundos: 5, secreto: true));
        }

        // Lanza el programa y espera a que imprima lo de antes de pedir entrada; la primera página sin desdeByte da «A:» y se
        // para delante de lo retenido.
        private async Task<(ResultadoComando Primera, Peticion Peticion)> LanzarAsync(HerramientasSsh h, string programa)
        {
            await RegistrarSecretoAsync(h);
            ResultadoComando exec = await h.EjecutarAsync(Destino, programa, esperarSegundos: 0).ComoComando();
            Peticion peticion = _gestor!.BuscarPeticion(exec.Id);
            await EsperasPrueba.EsperarHastaAsync(() => peticion.Salida.Leer(0, []).Fin >= 2);
            ResultadoComando primera = await h.LeerSalidaAsync(exec.Id, desdeByte: 0).ComoComando();
            return (primera, peticion);
        }

        // Una página pedida más allá del final no mueve lo dado: la respuesta siguiente de ssh_input empieza delante del secreto a
        // medias y, al completarse, lo tapa entero. Con una CSI de 6000 bytes en medio (más que lo que se mira hacia atrás),
        // antes daba su final.
        [Theory]
        [MemberData(nameof(Casos))]
        public async Task DesdeByteMasAllaDelFinal_NoMueveLoDado_YLaRespuestaSiguienteTapaElSecretoEntero(string programa)
        {
            // Arrange
            HerramientasSsh h = Crear();
            (ResultadoComando primera, Peticion peticion) = await LanzarAsync(h, programa);
            long dadoAntes = peticion.SiguienteSinDar;

            // Act
            ResultadoComando lejos = await h.LeerSalidaAsync(primera.Id, desdeByte: 1_000_000).ComoComando();
            long dadoTrasLejos = peticion.SiguienteSinDar;
            ResultadoComando entrada = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(primera.Id, "x", esperarSegundos: 5)).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = primera.Salida.Should().Be("A:");
                _ = lejos.Salida.Should().BeEmpty();
                _ = dadoTrasLejos.Should().Be(dadoAntes);
                _ = entrada.DesdeByte.Should().Be(dadoAntes);
                _ = entrada.Salida.Should().Be(FiltroPrueba.Marca + " fin\n");
            }
        }

        // El control: sin la pedida más allá del final, la respuesta siguiente tapa el secreto entero.
        [Fact]
        public async Task SinDesdeByteMasAllaDelFinal_LaRespuestaSiguienteTapaElSecretoEntero()
        {
            // Arrange
            HerramientasSsh h = Crear();
            (ResultadoComando primera, Peticion peticion) = await LanzarAsync(h, "csi6000");

            // Act
            ResultadoComando entrada = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(primera.Id, "x", esperarSegundos: 5)).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = entrada.DesdeByte.Should().Be(2);
                _ = entrada.Salida.Should().Be(FiltroPrueba.Marca + " fin\n");
                _ = peticion.SiguienteSinDar.Should().BeGreaterThan(2);
            }
        }

        // Una página pedida dentro de lo retenido (un desdeByte que no es ningún siguienteByte) no da nada de ello ni mueve lo dado;
        // la respuesta siguiente lo tapa entero.
        [Fact]
        public async Task DesdeByteDentroDeLoRetenido_NoDaNadaNiMueveLoDado()
        {
            // Arrange
            HerramientasSsh h = Crear();
            (ResultadoComando primera, Peticion peticion) = await LanzarAsync(h, "color_detras");
            long dadoAntes = peticion.SiguienteSinDar;

            // Act
            ResultadoComando dentro = await h.LeerSalidaAsync(primera.Id, desdeByte: 3).ComoComando();
            long dadoTrasDentro = peticion.SiguienteSinDar;
            ResultadoComando entrada = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(primera.Id, "x", esperarSegundos: 5)).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = dentro.Salida.Should().BeEmpty();
                _ = dadoTrasDentro.Should().Be(dadoAntes);
                _ = entrada.Salida.Should().Be(FiltroPrueba.Marca + " fin\n");
            }
        }

        // Un desdeByte dentro de lo retenido: a más de lo que se mira hacia atrás de su principio (6000, dentro de la CSI), la
        // página no lo ve y da lo que hay (el límite escrito), pero no mueve lo dado; dentro de eso (3000), va vacía. En los dos,
        // la respuesta siguiente de ssh_input empieza delante del secreto y lo tapa entero. Antes, con 6000, la página llevaba lo
        // dado a su final, y ssh_input daba el final del secreto.
        [Theory]
        [InlineData(6000)]
        [InlineData(3000)]
        public async Task DesdeByteDentroDeLoRetenido_LejosDeSuPrincipio_NoMueveLoDado(int salto)
        {
            // Arrange
            HerramientasSsh h = Crear();
            (ResultadoComando primera, Peticion peticion) = await LanzarAsync(h, "csi_en_medio");
            long dadoAntes = peticion.SiguienteSinDar;

            // Act
            _ = await h.LeerSalidaAsync(primera.Id, desdeByte: primera.SiguienteByte + salto).ComoComando();
            long dadoTrasSalto = peticion.SiguienteSinDar;
            ResultadoComando entrada = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(primera.Id, "x", esperarSegundos: 5)).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = primera.Salida.Should().Be("A:");
                _ = dadoTrasSalto.Should().Be(dadoAntes);
                _ = entrada.DesdeByte.Should().Be(dadoAntes);
                _ = entrada.Salida.Should().Be(FiltroPrueba.Marca + ":B\n");
            }
        }

        // Un salto hacia delante con desdeByte, con salida que dar, no mueve lo dado: lo de en medio aún no lo dio ninguna
        // respuesta, y la siguiente sin desdeByte empieza donde estaba. Antes, la página del salto lo llevaba a su final.
        [Fact]
        public async Task SaltoHaciaDelanteConDesdeByte_NoMueveLoDado()
        {
            // Arrange
            HerramientasSsh h = Crear();
            ResultadoComando exec = await h.EjecutarAsync(Destino, "largo", esperarSegundos: 10).ComoComando();
            Peticion peticion = _gestor!.BuscarPeticion(exec.Id);
            long dadoAntes = peticion.SiguienteSinDar;

            // Act
            ResultadoComando salto = await h.LeerSalidaAsync(exec.Id, desdeByte: 150_000).ComoComando();
            long dadoTrasSalto = peticion.SiguienteSinDar;
            ResultadoComando siguiente = await h.LeerSalidaAsync(exec.Id).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = exec.Estado.Should().Be(EstadoPeticionEnum.Completado);
                _ = dadoAntes.Should().Be(exec.SiguienteByte).And.BeLessThan(150_000);
                _ = salto.Salida.Should().NotBeEmpty();
                _ = salto.SiguienteByte.Should().Be(TamanoLargo);
                _ = dadoTrasSalto.Should().Be(dadoAntes);
                _ = siguiente.DesdeByte.Should().Be(dadoAntes);
            }
        }

        // Una salida de más de 1 MiB con un secreto en la sesión: el búfer suelta lo de delante, y la primera página que se lee
        // después empieza más allá de lo pedido (y lo dice). Leída en orden con ssh_output sin desdeByte, con el comando ya
        // terminado, cada página empieza donde acabó la anterior, ninguna se repite y lo dado llega al final. Una regla que
        // mirase dónde empieza la página, y no lo pedido, no movería lo dado tras el descarte, y ssh_output repetiría la misma
        // página sin fin. Se espera a que el comando termine: con carga, el programa falso tarda en escribir 1,5 MiB, y una
        // lectura que lo alcanza antes no tiene más que dar todavía. La respuesta de ssh_exec puede llegar antes o después del
        // descarte: la que lo dice es la primera que se lee tras él, sea cual sea.
        [Fact]
        public async Task SalidaDeMasDeUnMiB_LeidaEnOrden_CadaPaginaAvanzaHastaElFinal()
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);
            ResultadoComando exec = await h.EjecutarAsync(Destino, "enorme", esperarSegundos: 0).ComoComando();
            Peticion peticion = _gestor!.BuscarPeticion(exec.Id);
            await EsperasPrueba.EsperarHastaAsync(() => peticion.IsFinalizada, TimeSpan.FromMinutes(2));

            // Act: con un tope de vueltas, por si alguna no avanza.
            List<ResultadoComando> paginas = [await h.LeerSalidaAsync(exec.Id).ComoComando()];
            for (int vuelta = 0; vuelta < 40 && paginas[^1].HasMasSalida; vuelta++)
                paginas.Add(await h.LeerSalidaAsync(exec.Id).ComoComando());

            // Assert
            using (new AssertionScope())
            {
                _ = paginas.Prepend(exec).Count(p => p.HasSalidaDescartada).Should().Be(1, "la primera que se lee tras el descarte lo dice");
                _ = paginas[^1].HasMasSalida.Should().BeFalse("llega al final");
                _ = paginas[^1].SiguienteByte.Should().Be(TamanoEnorme);
                _ = paginas.Skip(1).Select(p => p.DesdeByte).Should().Equal(paginas.SkipLast(1).Select(p => p.SiguienteByte));
                _ = peticion.SiguienteSinDar.Should().Be(TamanoEnorme);
            }
        }

        // El programa recibe el secreto (ssh_input con secreto=true), imprime su principio y termina sin el resto (como
        // «grep --color … | head -c»). La respuesta lo da como la marca, también con una secuencia o un BEL en medio: igual que
        // en crudo, donde el búfer enmascara al cerrarse lo que retuvo. Antes, con la salida terminada, lo recompuesto salía en
        // claro.
        [Theory]
        [InlineData("terminada_color", "A:")]
        [InlineData("terminada_bel", "A:")]
        [InlineData("terminada_head", "token=")]
        [InlineData("terminada_crudo", "A:")]
        public async Task SalidaQueTerminaEnElPrincipioDelSecreto_LaRespuestaLoDaComoLaMarca(string programa, string delante)
        {
            // Arrange
            HerramientasSsh h = Crear();
            ResultadoComando exec = await h.EjecutarAsync(Destino, programa, esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, exec.Id, "clave:");
            ResultadoComando pregunta = await h.LeerSalidaAsync(exec.Id, desdeByte: 0).ComoComando();

            // Act
            ResultadoComando entrada = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(exec.Id, Secreto, esperarSegundos: 5, secreto: true)).ComoComando();
            ResultadoComando desdeCero = await h.LeerSalidaAsync(exec.Id, desdeByte: 0).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = pregunta.Salida.Should().Be("clave: ");
                _ = entrada.Estado.Should().Be(EstadoPeticionEnum.Completado);
                _ = entrada.Salida.Should().Be(delante + FiltroPrueba.Marca);
                _ = desdeCero.Salida.Should().Be("clave: " + delante + FiltroPrueba.Marca);
            }
        }

        // ssh_cancel con el programa parado tras imprimir el principio del secreto: lo que escribe quien lo mata (el salto de bash,
        // o lo que el programa dice al recibir la señal) soltaba lo retenido en claro, y la salida ya no acababa en ello. Sale como
        // la marca, en crudo y con un color en medio, también con lo que el programa ya había escrito y llega tras el Ctrl+C. Si
        // lo que llega es el resto del secreto, sale entero como la marca. Si el programa ignora Ctrl+C, native_ssh cierra el
        // canal y el búfer lo tapa al cerrarse.
        [Theory]
        [InlineData("corte_crudo", "A:" + FiltroPrueba.Marca + "\n")]
        [InlineData("corte_color", "A:" + FiltroPrueba.Marca + "\n")]
        [InlineData("corte_en_vuelo", "A:" + FiltroPrueba.Marca + "\n")]
        [InlineData("corte_aviso", "A:" + FiltroPrueba.Marca + "interrumpido\n")]
        [InlineData("corte_sigue", "A:" + FiltroPrueba.Marca + " fin\n")]
        [InlineData("corte_ignorado", "A:" + FiltroPrueba.Marca)]
        public async Task SshCancelConElPrincipioDelSecretoRetenido_LaRespuestaLoDaComoLaMarca(string programa, string esperado)
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);
            ResultadoComando exec = await h.EjecutarAsync(Destino, programa, esperarSegundos: 0).ComoComando();
            Peticion peticion = _gestor!.BuscarPeticion(exec.Id);
            await EsperasPrueba.EsperarHastaAsync(() => peticion.Salida.Leer(0, []).Fin >= 2);

            // Act
            ResultadoComando cancelado = await FiltroPrueba.PorElFiltro(() => h.CancelarAsync(exec.Id)).ComoComando();
            ResultadoComando desdeCero = await h.LeerSalidaAsync(exec.Id, desdeByte: 0).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = cancelado.Estado.Should().NotBe(EstadoPeticionEnum.Ejecutando);
                _ = cancelado.Salida.Should().Be(esperado);
                _ = desdeCero.Salida.Should().Be(esperado);
            }
        }

        // Lo mismo con el Ctrl+C del plazo vencido.
        [Fact]
        public async Task PlazoVencidoConElPrincipioDelSecretoRetenido_LaSalidaLoDaComoLaMarca()
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);
            ResultadoComando exec = await h.EjecutarAsync(Destino, "corte_crudo", timeoutSegundos: 1, esperarSegundos: 0).ComoComando();
            Peticion peticion = _gestor!.BuscarPeticion(exec.Id);

            // Act
            await EsperasPrueba.EsperarHastaAsync(() => peticion.IsFinalizada, TimeSpan.FromSeconds(30));
            ResultadoComando desdeCero = await h.LeerSalidaAsync(exec.Id, desdeByte: 0).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = desdeCero.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
                _ = desdeCero.Salida.Should().Be("A:" + FiltroPrueba.Marca + "\n");
            }
        }

        // Lo que puede ser el principio de un secreto delante del salto que llega tras el Ctrl+C sale como la marca caiga donde caiga
        // el byte anotado: en el principio de lo leído (nada había llegado antes del Ctrl+C) o delante (la página del final empieza
        // mucho después). Antes, si ese byte no caía dentro de lo leído, la regla de los saltos no se aplicaba.
        [Fact]
        public async Task SshCancelSinNadaAntesDelCtrlC_ElPrincipioQueLlegaDetrasSaleComoLaMarca()
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);
            ResultadoComando exec = await h.EjecutarAsync(Destino, "corte_sin_nada_antes", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, exec.Id);

            // Act
            ResultadoComando cancelado = await FiltroPrueba.PorElFiltro(() => h.CancelarAsync(exec.Id)).ComoComando();
            ResultadoComando desdeCero = await h.LeerSalidaAsync(exec.Id, desdeByte: 0).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = cancelado.Salida.Should().Be(FiltroPrueba.Marca + "\n");
                _ = desdeCero.Salida.Should().Be(FiltroPrueba.Marca + "\n");
            }
        }

        [Fact]
        public async Task SshCancelConMuchoDetrasDelCtrlC_LaPaginaDelFinalTapaElPrincipio()
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);
            ResultadoComando exec = await h.EjecutarAsync(Destino, "corte_lejos", esperarSegundos: 0).ComoComando();
            Peticion peticion = _gestor!.BuscarPeticion(exec.Id);
            await EsperasPrueba.EsperarHastaAsync(() => peticion.Salida.Leer(0, []).Fin >= 2);

            // Act
            ResultadoComando cancelado = await FiltroPrueba.PorElFiltro(() => h.CancelarAsync(exec.Id)).ComoComando();
            ResultadoComando final = await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(exec.Id)).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = cancelado.HasMasSalida.Should().BeTrue();
                _ = final.HasMasSalida.Should().BeFalse();
                _ = final.Salida.Should().EndWith("x" + FiltroPrueba.Marca + "\n").And.NotContain("Zq7");
            }
        }

        // ssh_cancel con más de una página escrita antes del Ctrl+C, con un secreto en la sesión: las páginas que acaban antes del
        // byte anotado no miran la interrupción, y leídas en orden dan lo impreso y el salto de detrás, sin fallar. Una página que
        // buscara ese byte dentro de lo leído se saldría de ello.
        [Fact]
        public async Task SshCancelConVariasPaginasAntesDelCtrlC_LasPaginasDanLoImpreso()
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);
            ResultadoComando exec = await h.EjecutarAsync(Destino, "corte_largo", esperarSegundos: 0).ComoComando();
            Peticion peticion = _gestor!.BuscarPeticion(exec.Id);
            await EsperasPrueba.EsperarHastaAsync(() => peticion.Salida.Leer(0, []).Fin >= TamanoLargo);

            // Act: con un tope de vueltas.
            ResultadoComando pagina = await FiltroPrueba.PorElFiltro(() => h.CancelarAsync(exec.Id)).ComoComando();
            StringBuilder leido = new(pagina.Salida);
            for (int vuelta = 0; vuelta < 10 && pagina.HasMasSalida; vuelta++)
            {
                pagina = await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(exec.Id)).ComoComando();
                _ = leido.Append(pagina.Salida);
            }

            // Assert
            using (new AssertionScope())
            {
                _ = pagina.HasMasSalida.Should().BeFalse();
                _ = leido.ToString().Should().Be(new string('a', TamanoLargo - 1) + "\n\n");
            }
        }
    }
}

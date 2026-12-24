using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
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
    // La respuesta de ssh_input y la de ssh_output sin desdeByte empiezan en el primer byte de la salida que aún no dio ninguna
    // respuesta de ese comando, no en el envío ni en el principio: lo que no llegó a darse (porque la respuesta anterior acabó
    // antes, o lo retuvo por si era el principio de un secreto) va en la siguiente, y lo ya dado no se repite.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class ContinuidadSalidaTests : IAsyncLifetime
    {
        private const string Destino = "ana@10.0.0.5";

        private readonly FabricaFalsa _fabrica = new(Guion);
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
        }

        // Algo más de un segmento del búfer: con un tope de 1000 bytes se suelta el primero y quedan 1500.
        private const int BytesEnorme = BufferSalida.TamanoSegmento + 1500;

        private const string Secreto = "Zq8mK3vR7tLp";

        // Una pregunta y una salida de un comando colgado de tres páginas de 16 bytes.
        private static readonly string PreguntaLarga = new string('p', 47) + "?";
        private static readonly string SalidaColgada = new string('c', 47) + "\n";

        private static RespuestaFalsa Guion(string comando) =>
            comando == "pregunta" ? new("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada)
            : comando == "pregunta larga" ? new(PreguntaLarga, 0, ComportamientoFalsoEnum.PideEntrada)
            : comando == "colgado largo" ? new(SalidaColgada, 0, ComportamientoFalsoEnum.Colgado)
            : comando == "enorme" ? new(new string('x', BytesEnorme - 1) + "\n", 0)
            : new($"eco:{comando}\n", 0);

        private HerramientasSsh Crear(int maxBytesPorRespuesta = 64 * 1024, int maxBytesSalidaPorPeticion = 1024 * 1024)
        {
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                MaxBytesPorRespuesta = maxBytesPorRespuesta,
                MaxBytesSalidaPorPeticion = maxBytesSalidaPorPeticion,
                SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(resolver: static (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)))
            };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        // ssh_exec da la salida entera; ssh_output sin desdeByte empieza donde acabó esa respuesta (nada que repetir), y con
        // desdeByte 0, desde el principio.
        [Fact]
        public async Task SshOutputSinDesdeByte_EmpiezaDondeAcaboLaRespuestaAnterior()
        {
            // Arrange
            HerramientasSsh h = Crear();
            ResultadoComando exec = await h.EjecutarAsync(Destino, "hola", esperarSegundos: 5).ComoComando();

            // Act
            ResultadoComando sinDesde = await h.LeerSalidaAsync(exec.Id).ComoComando();
            ResultadoComando desdeCero = await h.LeerSalidaAsync(exec.Id, desdeByte: 0).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = exec.Salida.Should().Be("eco:hola\n");
                _ = sinDesde.DesdeByte.Should().Be(exec.SiguienteByte);
                _ = sinDesde.Salida.Should().BeEmpty();
                _ = desdeCero.DesdeByte.Should().Be(0);
                _ = desdeCero.Salida.Should().Be("eco:hola\n");
            }
        }

        // Releer desde el principio (desdeByte 0) no hace retroceder lo dado: la siguiente sin desdeByte sigue donde acabó la
        // más avanzada, sin repetir.
        [Fact]
        public async Task ReleerDesdeCero_NoHaceRetrocederLoDado()
        {
            // Arrange: una salida de tres páginas de 16 bytes.
            HerramientasSsh h = Crear(maxBytesPorRespuesta: 16);
            ResultadoComando exec = await h.EjecutarAsync(Destino, new string('a', 30), esperarSegundos: 5).ComoComando();
            ResultadoComando segunda = await h.LeerSalidaAsync(exec.Id).ComoComando();

            // Act
            _ = await h.LeerSalidaAsync(exec.Id, desdeByte: 0).ComoComando();
            ResultadoComando tercera = await h.LeerSalidaAsync(exec.Id).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = segunda.DesdeByte.Should().Be(exec.SiguienteByte);
                _ = tercera.DesdeByte.Should().Be(segunda.SiguienteByte);
            }
        }

        // ssh_exec respondió antes de que el comando escribiera su pregunta (no la dio); ssh_input la da, delante de lo que
        // llegue tras el envío: empieza donde acabó la respuesta de ssh_exec, no en el envío.
        [Fact]
        public async Task SshInput_EmpiezaDondeAcaboLaRespuestaAnterior_NoEnElEnvio()
        {
            // Arrange
            HerramientasSsh h = Crear();
            ResultadoComando exec = await h.EjecutarAsync(Destino, "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, exec.Id, "¿Nombre?");

            // Act
            ResultadoComando entrada = await h.EnviarEntradaAsync(exec.Id, "ana", esperarSegundos: 5).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = entrada.DesdeByte.Should().Be(exec.SiguienteByte);
                _ = entrada.Salida.Should().StartWith(exec.Salida.Length == 0 ? "¿Nombre? " : string.Empty);
                _ = (exec.Salida + entrada.Salida).Should().Contain("¿Nombre? ");
            }
        }

        // Un desdeByte más allá del final no adelanta lo dado: ssh_output da la página vacía del final, que no da nada y no mueve
        // lo dado, y la respuesta de ssh_input que viene después empieza donde estaba y da lo que llegó tras el envío (antes
        // empezaba en ese desdeByte y no daba nada).
        [Fact]
        public async Task SshOutputConDesdeByteMasAllaDelFinal_NoSeSaltaLoQueLlegaDespues()
        {
            // Arrange
            HerramientasSsh h = Crear();
            ResultadoComando exec = await h.EjecutarAsync(Destino, "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, exec.Id, "¿Nombre?");
            Peticion peticion = _gestor!.BuscarPeticion(exec.Id);
            long final = peticion.Salida.Leer(0, []).Fin;
            long dadoAntes = peticion.SiguienteSinDar;

            // Act
            ResultadoComando lejos = await h.LeerSalidaAsync(exec.Id, desdeByte: 1_000_000).ComoComando();
            long dadoTrasLejos = peticion.SiguienteSinDar;
            ResultadoComando entrada = await h.EnviarEntradaAsync(exec.Id, "ana", esperarSegundos: 5).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = lejos.Salida.Should().BeEmpty();
                _ = lejos.DesdeByte.Should().Be(final);
                _ = lejos.SiguienteByte.Should().Be(final);
                _ = dadoTrasLejos.Should().Be(dadoAntes);
                _ = entrada.DesdeByte.Should().Be(dadoAntes);
                _ = (exec.Salida + entrada.Salida).Should().Contain("¿Nombre? ").And.Contain("recibido:ana");
            }
        }

        // Con un tope del búfer por debajo de lo que se mira hacia atrás y un secreto en la sesión, la primera respuesta tras un
        // descarte no dice un desdeByte ni un siguienteByte más allá del final de la salida, y lo dado no pasa de él.
        [Fact]
        public async Task DescarteConTopePorDebajoDeLaMirada_NiElControlNiLoDadoPasanDelFinal()
        {
            // Arrange
            HerramientasSsh h = Crear(maxBytesSalidaPorPeticion: 1000);
            await RegistrarSecretoAsync(h);

            // Act
            ResultadoComando enorme = await h.EjecutarAsync(Destino, "enorme", esperarSegundos: 5).ComoComando();
            Peticion peticion = _gestor!.BuscarPeticion(enorme.Id);
            long final = peticion.Salida.Leer(0, []).Fin;

            // Assert
            using (new AssertionScope())
            {
                _ = enorme.Estado.Should().Be(EstadoPeticionEnum.Completado);
                _ = final.Should().Be(BytesEnorme);
                _ = enorme.HasSalidaDescartada.Should().BeTrue();
                _ = enorme.DesdeByte.Should().BeLessThanOrEqualTo(final);
                _ = enorme.SiguienteByte.Should().BeLessThanOrEqualTo(final);
                _ = peticion.SiguienteSinDar.Should().BeLessThanOrEqualTo(final);
            }
        }

        // Un secreto de ssh_input en la sesión: un comando que pide entrada y ssh_input con secreto=true, por el filtro.
        private async Task RegistrarSecretoAsync(HerramientasSsh h)
        {
            ResultadoComando pregunta = await h.EjecutarAsync(Destino, "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, pregunta.Id, "¿Nombre?");
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(pregunta.Id, Secreto, esperarSegundos: 5, secreto: true));
        }

        // Una relectura desde más atrás de lo dado (aquí desde un byte intermedio y desde 0) cuenta como leída en orden, pero no
        // hace retroceder lo dado: la siguiente sin desdeByte empieza donde llegó la respuesta que más lejos llegó, no donde acabó
        // la última releída. Lo que dicen las descripciones de ssh_output y de desdeByte.
        [Fact]
        public async Task ReleerFueraDeOrden_LaSiguienteSinDesdeByteEmpiezaDondeLlegoLaMasLejana()
        {
            // Arrange: una salida de cinco páginas de 16 bytes, leída en orden hasta la tercera.
            HerramientasSsh h = Crear(maxBytesPorRespuesta: 16);
            ResultadoComando exec = await h.EjecutarAsync(Destino, new string('a', 70), esperarSegundos: 5).ComoComando();
            _ = await h.LeerSalidaAsync(exec.Id).ComoComando();
            ResultadoComando masLejana = await h.LeerSalidaAsync(exec.Id).ComoComando();

            // Act
            ResultadoComando intermedia = await h.LeerSalidaAsync(exec.Id, desdeByte: 16).ComoComando();
            ResultadoComando desdeCero = await h.LeerSalidaAsync(exec.Id, desdeByte: 0).ComoComando();
            ResultadoComando siguiente = await h.LeerSalidaAsync(exec.Id).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = masLejana.SiguienteByte.Should().Be(48);
                _ = intermedia.DesdeByte.Should().Be(16);
                _ = intermedia.SiguienteByte.Should().Be(32);
                _ = desdeCero.SiguienteByte.Should().Be(16);
                _ = siguiente.DesdeByte.Should().Be(48, "sigue donde llegó la más lejana, no donde acabó la última releída");
            }
        }

        // Lo mismo para la respuesta de ssh_input: tras releer desde un byte intermedio, empieza donde llegó la más lejana.
        [Fact]
        public async Task TrasReleerDesdeUnByteIntermedio_SshInputEmpiezaDondeLlegoLaMasLejana()
        {
            // Arrange: la pregunta ocupa tres páginas de 16 bytes; se leen en orden y se relee la segunda.
            HerramientasSsh h = Crear(maxBytesPorRespuesta: 16);
            ResultadoComando exec = await h.EjecutarAsync(Destino, "pregunta larga", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, exec.Id, PreguntaLarga);
            long dado = exec.SiguienteByte;
            for (int vuelta = 0; dado < PreguntaLarga.Length; vuelta++)
                dado = PaginasPrueba.Avanza(dado, (await h.LeerSalidaAsync(exec.Id).ComoComando()).SiguienteByte, vuelta);
            ResultadoComando intermedia = await h.LeerSalidaAsync(exec.Id, desdeByte: 16).ComoComando();

            // Act
            ResultadoComando entrada = await h.EnviarEntradaAsync(exec.Id, "ana", esperarSegundos: 5).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = dado.Should().Be(PreguntaLarga.Length);
                _ = intermedia.SiguienteByte.Should().Be(32);
                _ = entrada.DesdeByte.Should().Be(dado, "empieza donde llegó la más lejana, no donde acabó la relectura");
                _ = entrada.Salida.Should().Be("recibido:ana\n");
            }
        }

        // La página de ssh_cancel empieza en 0 (cuenta como leída en orden) y acaba antes de lo dado: la siguiente ssh_output sin
        // desdeByte empieza donde llegó la más lejana, con lo que aún no se vio (lo que dice la descripción de ssh_cancel).
        [Fact]
        public async Task TrasSshCancel_SshOutputSinDesdeByteEmpiezaDondeLlegoLaMasLejana()
        {
            // Arrange: un comando colgado que ya escribió tres páginas de 16 bytes, leídas en orden.
            HerramientasSsh h = Crear(maxBytesPorRespuesta: 16);
            ResultadoComando exec = await h.EjecutarAsync(Destino, "colgado largo", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, exec.Id, SalidaColgada);
            long dado = exec.SiguienteByte;
            for (int vuelta = 0; dado < SalidaColgada.Length; vuelta++)
                dado = PaginasPrueba.Avanza(dado, (await h.LeerSalidaAsync(exec.Id).ComoComando()).SiguienteByte, vuelta);

            // Act
            ResultadoComando cancelado = await h.CancelarAsync(exec.Id).ComoComando();
            ResultadoComando siguiente = await h.LeerSalidaAsync(exec.Id).ComoComando();

            // Assert
            using (new AssertionScope())
            {
                _ = dado.Should().Be(SalidaColgada.Length);
                _ = cancelado.DesdeByte.Should().Be(0);
                _ = cancelado.SiguienteByte.Should().Be(16);
                _ = siguiente.DesdeByte.Should().Be(dado, "sigue donde llegó la más lejana, no donde acabó la página de ssh_cancel");
            }
        }
    }
}

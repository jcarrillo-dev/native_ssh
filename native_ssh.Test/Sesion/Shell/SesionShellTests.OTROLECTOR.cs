using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion.Shell
{
    // Tras interrumpir una orden, con el shell de vuelta en su prompt, un programa de esa orden puede seguir vivo y leyendo del terminal: antes
    // de escribir se mira, por un canal exec. Quién cuenta como lector, con procesos de verdad, en OtroLectorDelTerminalTests y en
    // ContenedorSudoTests; aquí, qué se hace con la respuesta.
    public partial class SesionShellTests
    {
        private const string AvisoOtroLector = "El shell volvió a su prompt tras el Ctrl+C, pero un programa de la orden, o uno en segundo plano, seguía leyendo del terminal (native_ssh no le ha escrito nada, pero al cerrarse el terminal recibe el fin de la entrada: si estaba preguntando algo, compruébalo antes de seguir): se cerró el canal del shell (la conexión TCP sigue abierta). El siguiente comando abrirá un shell nuevo sobre la misma conexión y las variables exportadas se perderán.";

        // Lo que lleva la respuesta si se escribió en el terminal sin haber podido saber quién lo leía.
        private const string NoRespondio = "el servidor no respondió a tiempo";
        private const string NoAdmitioOtroCanal = "el servidor no admitió otro canal";
        private const string NoLoDijo = "el servidor no dijo en qué espera cada proceso";
        private const string VolvioTarde = "el shell volvió a su prompt sin tiempo para mirarlo";
        private const string SigueEnMarcha = "Sigue en marcha algo lanzado con la orden que puede leer del terminal";

        private static string AvisoSinSaber(string porQue) => porQue == SigueEnMarcha
            ? $"{SigueEnMarcha}: si estaba preguntando algo, puede haber leído una línea de native_ssh. Compruébalo antes de seguir."
            : $"No se pudo comprobar si algún programa de la orden seguía leyendo del terminal ({porQue}): si la orden estaba preguntando algo, puede haber leído una línea de native_ssh. Compruébalo antes de seguir.";

        // El script que mira quién lee el terminal, entre los demás de los canales exec.
        private static bool IsMirada(string script) => script.Contains("wait_woken", StringComparison.Ordinal);

        // Una mirada tras otra sale con estos códigos, y las siguientes con el último: 0, nadie más; 10, otro proceso lee; 11, queda uno de la
        // orden que puede leer; otro, no se sabe. 'alMirar' se llama en cada una, antes de responder.
        private static FabricaFalsa ConMiradas(int[] codigos, Action? alMirar = null)
        {
            int miradas = 0;
            return new FabricaFalsa(comando =>
            {
                if (!IsMirada(comando))
                    return Guion(comando);
                alMirar?.Invoke();
                return new RespuestaFalsa("", codigos[Math.Min(Interlocked.Increment(ref miradas), codigos.Length) - 1]);
            });
        }

        private static async Task<Peticion> EnMarchaAsync(SesionShell sesion, string comando, double timeoutSegundos = 60)
        {
            Peticion peticion = Nueva(comando, timeoutSegundos);
            sesion.Encolar(peticion);
            await EsperasPrueba.EsperarHastaAsync(() => peticion.IsInicioVisto);
            return peticion;
        }

        // Sigue leyendo hasta el final del plazo: no se le escribe nada, ni la recuperación ni la orden siguiente, y el canal se cierra con el
        // SIGHUP por delante, como cuando el shell no vuelve.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Cancelar_UnProgramaDeLaOrdenSigueLeyendo_NoSeLeEscribeNadaYSeCierra(bool isPlazo)
        {
            // Arrange
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(1.5));
            FabricaFalsa fabrica = ConMiradas([10]);
            await using SesionShell sesion = Crear(fabrica, opciones);
            _ = await EjecutarAsync(sesion, "hola");
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            Peticion colgado = await EnMarchaAsync(sesion, "colgado", isPlazo ? 1 : 60);

            // Act
            if (!isPlazo)
                _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = (colgado.Estado, colgado.Aviso).Should().Be(isPlazo ? (EstadoPeticionEnum.TiempoAgotado, $"Tiempo agotado (1 s): se envió Ctrl+C al proceso. {AvisoOtroLector}") : (EstadoPeticionEnum.Cancelado, $"Cancelado: se envió Ctrl+C al proceso. {AvisoOtroLector}"));
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC);
            _ = fabrica.Ultima.Comandos.Should().Contain(c => c.Contains("kill -HUP", StringComparison.Ordinal));
            _ = viejo.IsDispuesto.Should().BeTrue();
            _ = Texto(siguiente).Should().Be("eco:siguiente\n");
            _ = siguiente.Aviso.Should().Contain("recreado");
        }

        // Y si el SIGHUP de antes de cerrar no llega, el aviso dice lo que puede pasar; salvo si el shell se cerró mientras tanto sin que el
        // guion llegara a contestar (codigo null).
        [Theory]
        [InlineData(1, false, true)]
        [InlineData(1, true, true)]
        [InlineData(null, true, false)]
        public async Task Cancelar_UnProgramaDeLaOrdenSigueLeyendo_SinPoderMandarElSighup_LoDice(int? codigo, bool isCerradoMientras, bool isAunPuedeSeguir)
        {
            // Arrange
            CanalFalso? canal = null;
            SesionShell? abierta = null;
            FabricaFalsa fabrica = new(comando =>
            {
                if (!comando.Contains("kill -HUP", StringComparison.Ordinal))
                    return IsMirada(comando) ? new RespuestaFalsa("", 10) : Guion(comando);
                if (isCerradoMientras)
                {
                    canal!.Cerrar();
                    _ = SpinWait.SpinUntil(() => !abierta!.IsShellActivo, Limite);
                }

                return codigo is int contesta ? new RespuestaFalsa("", contesta) : new RespuestaFalsa("", 0, ComportamientoFalsoEnum.Colgado);
            });
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) });
            abierta = sesion;
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");
            canal = fabrica.Ultima!.CanalActual!;

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = colgado.Aviso.Should().Be($"Cancelado: se envió Ctrl+C al proceso. {(!isAunPuedeSeguir ? AvisoOtroLector : AvisoOtroLector.Replace("El siguiente", "El programa, o parte de lo que va detrás de una orden que espera algo del terminal (un read, o un programa que lo lee), puede seguir en marcha: compruébalo con ps. El siguiente", StringComparison.Ordinal))}");
        }

        // Si acaba dentro del plazo, el shell se conserva: se escribe la recuperación entonces, y no antes.
        [Fact]
        public async Task Cancelar_UnProgramaDeLaOrdenLeeYAcaba_ConservaElShell()
        {
            // Arrange
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(4));
            int miradas = 0;
            int antesDeTiempo = 0;
            FabricaFalsa fabrica = ConMiradas([10, 0], () =>
            {
                // La segunda espera a que el programa acabe.
                if (Interlocked.Increment(ref miradas) == 2)
                    Thread.Sleep(TimeSpan.FromMilliseconds(700));
                if (escrituras.Contains(SesionShell.EscrituraEnum.Recuperacion))
                    _ = Interlocked.Increment(ref antesDeTiempo);
            });
            await using SesionShell sesion = Crear(fabrica, opciones);
            _ = await EjecutarAsync(sesion, "hola");
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = (colgado.Estado, colgado.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso."));
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC, SesionShell.EscrituraEnum.Recuperacion);
            _ = miradas.Should().Be(2);
            _ = antesDeTiempo.Should().Be(0);
            _ = (Texto(siguiente), siguiente.Aviso).Should().Be(("eco:siguiente\n", null));
            _ = fabrica.Ultima.CanalActual.Should().BeSameAs(canal);
        }

        // La última mirada decide: si quien quedaba vivo de la orden acaba leyendo, se cierra; si no llega a leer, o acaba, se escribe. Si no lo sabe o no responde,
        // vale lo que ya se vio: se cierra solo si alguna vio leer a alguien. Que quede vivo uno que podría leer no basta: en un servidor muy lento, eso es casi
        // siempre lo que se deja de fondo ('a & b &'). Se escribe, y el aviso lo dice. Quien se pone a leer en la segunda se sigue mirando en otra, para que haberlo
        // visto no se pierda si el servidor deja de contestar.
        [Theory]
        [InlineData(11, 0, false, null)]
        [InlineData(11, 11, false, SigueEnMarcha)]
        [InlineData(11, 10, true, null)]
        [InlineData(10, 11, false, SigueEnMarcha)]
        [InlineData(10, null, true, null)]
        [InlineData(10, 1, true, null)]
        [InlineData(11, null, false, NoRespondio)]
        [InlineData(11, 1, false, NoLoDijo)]
        public async Task Cancelar_QuedaVivoUnProgramaDeLaOrden_DecideLaUltimaMirada(int primera, int? segunda, bool isCierre, string? sinSaber)
        {
            // Arrange: un plazo que no llega; decide lo que contesta cada mirada, tarde lo que tarde la máquina en lanzarlas. Que la segunda no responda es un 124, el del
            // 'timeout' del servidor.
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromMinutes(1));
            int miradas = 0;
            string? laSegunda = null;
            FabricaFalsa fabrica = new(c =>
            {
                if (!IsMirada(c))
                    return Guion(c);
                if (Interlocked.Increment(ref miradas) == 1)
                    return new RespuestaFalsa("", primera);
                laSegunda ??= c;
                return new RespuestaFalsa("", segunda ?? 124);
            });
            await using SesionShell sesion = Crear(fabrica, opciones);
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = miradas.Should().Be((primera, segunda) == (11, 10) ? 3 : 2);
            _ = laSegunda.Should().Contain("u - k >= 150 ", "a lo que queda vivo sin leer se le mira 1,5 s más");
            _ = colgado.Aviso.Should().Be("Cancelado: se envió Ctrl+C al proceso." + (isCierre ? $" {AvisoOtroLector}" : sinSaber is null ? "" : $" {AvisoSinSaber(sinSaber)}"));
            _ = DesdeElCtrlC(escrituras).Should().Equal(isCierre ? [SesionShell.EscrituraEnum.CtrlC] : [SesionShell.EscrituraEnum.CtrlC, SesionShell.EscrituraEnum.Recuperacion]);
        }

        // Aquí la última no llega a contestar: lo cortó el 'timeout' del servidor, no respondió o no lo supo.
        [Theory]
        [InlineData(124)]
        [InlineData(1)]
        [InlineData(null)]
        public async Task Cancelar_SeVioLeerAOtroYLaUltimaMiradaNoContesta_NoSeLeEscribe(int? ultima)
        {
            // Arrange
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(1.5));
            ConcurrentQueue<string> miradas = new();
            FabricaFalsa fabrica = new(c =>
            {
                if (!IsMirada(c))
                    return Guion(c);
                miradas.Enqueue(c);
                return miradas.Count switch
                {
                    1 => new RespuestaFalsa("", 11),
                    2 => new RespuestaFalsa("", 10),
                    _ => ultima is { } codigo ? new RespuestaFalsa("", codigo) : new RespuestaFalsa("", 0, ComportamientoFalsoEnum.Colgado)
                };
            });
            await using SesionShell sesion = Crear(fabrica, opciones);
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = miradas.Select(m => m.Contains("u - i >= 0 )) && [[ $lee ]]", StringComparison.Ordinal)).Should().Equal([true, true, false], "las dos primeras contestan en cuanto ven leer a otro");
            _ = colgado.Aviso.Should().Be($"Cancelado: se envió Ctrl+C al proceso. {AvisoOtroLector}");
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC);
        }

        // Lo mismo si el shell vuelve a su prompt sin tiempo ya para la segunda mirada.
        [Fact]
        public async Task Cancelar_QuedaVivoUnProgramaDeLaOrdenYNoDaTiempoAMirarMas_LoDice()
        {
            // Arrange
            await using SesionShell sesion = Crear(ConMiradas([11]), Opciones() with { EsperaTrasCtrlC = TimeSpan.FromMilliseconds(800) });
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = colgado.Aviso.Should().Be($"Cancelado: se envió Ctrl+C al proceso. {AvisoSinSaber(VolvioTarde)}");
        }

        // El shell volvió a su prompt, se le escribió la línea de recuperación y nadie contesta: puede que la haya leído un programa que no se vio.
        // Antes de cerrar va el SIGHUP, con el canal aún abierto: sin él, ese programa lee el fin de la entrada, y alguno lo toma por un «sí».
        [Theory]
        [InlineData(0, false)]
        [InlineData(1, false)]
        [InlineData(0, true)]
        public async Task Cancelar_NadieContestaALaRecuperacion_RecibeElSighupAntesDeCerrar(int codigoSighup, bool isSinSaber)
        {
            // Arrange
            CanalFalso? canal = null;
            bool? isAbiertoAlSenalar = null;
            FabricaFalsa fabrica = new(c =>
            {
                if (IsMirada(c))
                    return new RespuestaFalsa("", isSinSaber ? 1 : 0);
                if (!c.Contains("kill -HUP", StringComparison.Ordinal))
                    return Guion(c);
                isAbiertoAlSenalar = !canal!.IsDispuesto;
                return new RespuestaFalsa("", codigoSighup);
            });
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) });
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");
            canal = fabrica.Ultima!.CanalActual!;
            canal.RetrasoMarcadorRecuperacion = TimeSpan.FromMinutes(5);

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = isAbiertoAlSenalar.Should().BeTrue();
            _ = colgado.Aviso.Should().Be("Cancelado: se envió Ctrl+C al proceso. El shell volvió a su prompt tras el Ctrl+C, pero no contestó a la línea que lo devuelve a un estado conocido: se cerró el canal del shell (la conexión TCP sigue abierta). "
                + (codigoSighup == 0 ? "" : "El programa, o parte de lo que va detrás de una orden que espera algo del terminal (un read, o un programa que lo lee), puede seguir en marcha: compruébalo con ps. ")
                + "El siguiente comando abrirá un shell nuevo sobre la misma conexión y las variables exportadas se perderán."
                + (isSinSaber ? $" {AvisoSinSaber(NoLoDijo)}" : " Esa línea puede haberla leído un programa lanzado con la orden: si estaba preguntando algo, compruébalo antes de seguir."));
        }

        // Y el SIGHUP sale de lo que quede: si el shell volvió a su prompt con EsperaTrasCtrlC casi agotada, no contesta y el servidor tampoco, la cancelación
        // entera sigue cabiendo en lo que espera ssh_cancel, EsperaTrasCtrlC y 3 s. Con los 1,75 s enteros pasaría.
        [Fact]
        public async Task Cancelar_ElShellVuelveAlFinalYNadieContesta_CabeEnLoQueEsperaSshCancel()
        {
            // Arrange: con 2 s, vuelve a los 1,9; su margen para contestar es de 1,5.
            using ManualResetEventSlim confirmacion = new(false);
            FabricaFalsa fabrica = new(c => IsMirada(c) ? new RespuestaFalsa("", 0) : c.Contains("kill -HUP", StringComparison.Ordinal) ? new RespuestaFalsa("", 0, ComportamientoFalsoEnum.Colgado) : Guion(c));
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(2) });
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            canal.TragarTrasCtrlCDurante(TimeSpan.FromSeconds(1.8));
            canal.RetrasoMarcadorRecuperacion = TimeSpan.FromMinutes(5);
            canal.RetenerCierre(confirmacion);

            // Act
            long desde = Stopwatch.GetTimestamp();
            TimeSpan duracion;
            try
            {
                _ = colgado.SolicitarCancelacion();
                await colgado.Finalizacion.WaitAsync(TimeSpan.FromSeconds(15));
                duracion = Stopwatch.GetElapsedTime(desde);
            }
            finally
            {
                confirmacion.Set();
            }

            // Assert
            _ = colgado.Aviso.Should().Contain("no contestó a la línea").And.Contain("El programa, o parte de lo que va detrás");
            _ = duracion.TotalSeconds.Should().BeInRange(4, 5);
        }

        // De la orden es lo que arrancó después de su marca de inicio, con un segundo de más: lo que dejaron las anteriores no alarga la
        // cancelación. Sin esa marca no se sabe cuándo empezó, y cuenta todo.
        [Theory]
        // Una centésima menos: la espera de aquí y la marca que ve la sesión no redondean igual.
        [InlineData("colgado", 1100, 100 + 109, 100 + 400)]
        [InlineData("sin-inicio", 0, int.MaxValue, int.MaxValue)]
        public async Task Cancelar_LaMiradaDistingueLoQueArrancoConLaOrden(string comando, int enMarchaMs, int minimo, int maximo)
        {
            // Arrange
            FabricaFalsa fabrica = ConMiradas([0]);
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) });
            _ = await EjecutarAsync(sesion, "hola");
            Peticion peticion = Nueva(comando, timeoutSegundos: 60);
            sesion.Encolar(peticion);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima!.Comandos.Contains(comando) && (peticion.IsInicioVisto || enMarchaMs == 0));
            // El tiempo que lleva en marcha es la condición de la prueba.
            await Task.Delay(TimeSpan.FromMilliseconds(enMarchaMs));

            // Act
            _ = peticion.SolicitarCancelacion();
            await peticion.Finalizacion.WaitAsync(Limite);

            // Assert
            string mirada = fabrica.Ultima!.Comandos.Should().ContainSingle(c => IsMirada(c)).Subject;
            string centesimas = mirada[(mirada.IndexOf(">= g - ", StringComparison.Ordinal) + 7)..].Split(' ')[0];
            _ = int.Parse(centesimas, CultureInfo.InvariantCulture).Should().BeInRange(minimo, maximo);
        }

        // Si no se puede saber quién lee, se hace lo de siempre: una línea de recuperación y el shell se conserva; pero se dice, y por qué. Rechazado
        // el canal o con un código que no dice nada, sin esperar más que la pausa de después del Ctrl+C; si el servidor no responde, como mucho
        // EsperaOtroLector más. 124 es el del 'timeout' que corta el script en el servidor.
        [Theory]
        [InlineData("nadie más", 700, null)]
        [InlineData("rechazado", 700, NoAdmitioOtroCanal)]
        [InlineData("otro código", 700, NoLoDijo)]
        [InlineData("cortado", 700, NoRespondio)]
        [InlineData("no responde", 3700, NoRespondio)]
        public async Task Cancelar_SinSaberSiLeeOtro_ConservaElShellSinEsperarDeMas(string caso, int maximoMs, string? sinSaber)
        {
            // Arrange
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(4));
            using SemaphoreSlim sinRespuesta = new(0);
            FabricaFalsa fabrica = ConMiradas([caso switch { "otro código" => 1, "cortado" => 124, _ => 0 }]);
            if (caso == "no responde")
                fabrica.BloqueoExec = sinRespuesta;
            await using SesionShell sesion = Crear(fabrica, opciones);
            _ = await EjecutarAsync(sesion, "hola");
            fabrica.Ultima!.IsRechazandoAperturas = caso == "rechazado";
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");

            // Act
            long desde = Stopwatch.GetTimestamp();
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            TimeSpan duracion = Stopwatch.GetElapsedTime(desde);
            _ = sinRespuesta.Release();
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = (colgado.Estado, colgado.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso." + (sinSaber is null ? "" : $" {AvisoSinSaber(sinSaber)}")));
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC, SesionShell.EscrituraEnum.Recuperacion);
            _ = (Texto(siguiente), siguiente.Aviso).Should().Be(("eco:siguiente\n", null));
            _ = duracion.TotalMilliseconds.Should().BeLessThan(maximoMs);
        }

        // Una lectura que no acaba hasta que se cancela.
        private const string LecturaLarga = "lectura-larga";
        private static readonly RespuestaFalsa SinFin = new("", 0, ComportamientoFalsoEnum.Colgado);

        private static async Task<Task[]> OcuparPlazasAsync(SesionShell sesion, FabricaFalsa fabrica, IEnumerable<CancellationToken> fines)
        {
            Task[] lecturas = [.. fines.Select(fin => sesion.EjecutarExecAsync(LecturaLarga, TimeSpan.FromMinutes(1), fin))];
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima!.ExecActivos == lecturas.Length);
            return lecturas;
        }

        private static async Task AcabarAsync(Task[] lecturas, CancellationTokenSource fin)
        {
            await fin.CancelAsync();
            foreach (Task lectura in lecturas)
                _ = await FluentActions.Awaiting(() => lectura).Should().ThrowAsync<OperationCanceledException>();
        }

        // Con las cuatro plazas de los canales aparte ocupadas por lecturas que no acaban (un modelo lee a la vez que tiene una orden en marcha), la
        // interrupción no hace cola detrás de ellas: mira quién lee por un canal de más. Dos veces, porque ese canal devuelve su plaza al acabar.
        [Theory]
        [InlineData(10)]
        [InlineData(0)]
        public async Task Cancelar_ConLasPlazasOcupadasPorLecturas_MiraIgualQuienLee(int codigo)
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.Contains(LecturaLarga, StringComparison.Ordinal) ? SinFin : IsMirada(c) ? new RespuestaFalsa("", codigo) : Guion(c));
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(2));
            await using SesionShell sesion = Crear(fabrica, opciones);
            using CancellationTokenSource fin = new();
            _ = await EjecutarAsync(sesion, "hola");
            Task[] lecturas = await OcuparPlazasAsync(sesion, fabrica, Enumerable.Repeat(fin.Token, SesionShell.MaxCanalesExecSimultaneos));

            for (int vuelta = 0; vuelta < 2; vuelta++)
            {
                Peticion colgado = await EnMarchaAsync(sesion, "colgado");
                escrituras.Clear();
                SesionShell.EscrituraEnum?[] esperadas = codigo == 10 ? [SesionShell.EscrituraEnum.CtrlC] : [SesionShell.EscrituraEnum.CtrlC, SesionShell.EscrituraEnum.Recuperacion];

                // Act
                _ = colgado.SolicitarCancelacion();
                await colgado.Finalizacion.WaitAsync(Limite);

                // Assert
                _ = (colgado.Estado, colgado.Aviso!.Contains(AvisoOtroLector, StringComparison.Ordinal)).Should().Be((EstadoPeticionEnum.Cancelado, codigo == 10), "aviso: {0}", colgado.Aviso);
                _ = DesdeElCtrlC(escrituras).Should().Equal(esperadas);
            }

            _ = fabrica.Ultima!.ExecActivos.Should().Be(SesionShell.MaxCanalesExecSimultaneos);
            _ = fabrica.Ultima.MaxExecSimultaneos.Should().Be(SesionShell.MaxCanalesExecSimultaneos + 1);
            await AcabarAsync(lecturas, fin);
        }

        // Lo mismo con el SIGHUP de antes de cerrar un shell que no vuelve a su prompt: llega, y el aviso no dice que lo de detrás pueda ejecutarse.
        [Fact]
        public async Task Cancelar_ElShellNoVuelve_ConLasPlazasOcupadasPorLecturas_RecibeElSighup()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.Contains(LecturaLarga, StringComparison.Ordinal) ? SinFin : Guion(c));
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) });
            using CancellationTokenSource fin = new();
            _ = await EjecutarAsync(sesion, "hola");
            Task[] lecturas = await OcuparPlazasAsync(sesion, fabrica, Enumerable.Repeat(fin.Token, SesionShell.MaxCanalesExecSimultaneos));
            Peticion terco = await EnMarchaAsync(sesion, "terco");

            // Act
            _ = terco.SolicitarCancelacion();
            await terco.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = fabrica.Ultima!.Comandos.Should().ContainSingle(c => c.Contains("kill -HUP", StringComparison.Ordinal));
            _ = terco.Aviso.Should().Contain("El shell no volvió a su prompt en 1 s.").And.NotContain("puede seguir en marcha");
            await AcabarAsync(lecturas, fin);
        }

        // Solo la interrupción pasa del cupo: una lectura y un borrado de native_ssh siguen esperando a que acabe una de las cuatro, también
        // mientras se cancela.
        [Fact]
        public async Task Cancelar_ConLasPlazasOcupadasPorLecturas_LosDemasSiguenEsperandoSuTurno()
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.Contains(LecturaLarga, StringComparison.Ordinal) ? SinFin : IsMirada(c) ? new RespuestaFalsa("", 10) : Guion(c));
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) });
            using CancellationTokenSource fin = new();
            _ = await EjecutarAsync(sesion, "hola");
            Task[] lecturas = await OcuparPlazasAsync(sesion, fabrica, Enumerable.Repeat(fin.Token, SesionShell.MaxCanalesExecSimultaneos));
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");
            Task[] enCola = [sesion.EjecutarExecAsync("otra-lectura", Limite, CancellationToken.None), sesion.EjecutarExecControlAsync("un-borrado", Limite, CancellationToken.None)];

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            string[] enviados = [.. fabrica.Ultima!.Comandos.Where(c => c.Contains("otra-lectura", StringComparison.Ordinal) || c.Contains("un-borrado", StringComparison.Ordinal))];
            await AcabarAsync(lecturas, fin);
            await Task.WhenAll(enCola);

            // Assert
            _ = colgado.Aviso.Should().Contain("seguía leyendo del terminal");
            _ = enviados.Should().BeEmpty();
            _ = fabrica.Ultima.MaxExecSimultaneos.Should().Be(SesionShell.MaxCanalesExecSimultaneos + 1);
        }

        // Con el MaxSessions del servidor justo para el shell y las cuatro lecturas, el canal de más lo rechaza. Se espera a que acabe una, dentro
        // de lo que se espera a saber quién lee; si no acaba ninguna, no se sabe, y se escribe.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Cancelar_ElServidorRechazaElCanalDeMas_EsperaAQueAcabeUnaLectura(bool isAcabaUna)
        {
            // Arrange
            FabricaFalsa fabrica = new(c => c.Contains(LecturaLarga, StringComparison.Ordinal) ? SinFin : IsMirada(c) ? new RespuestaFalsa("", 10) : Guion(c));
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(2));
            await using SesionShell sesion = Crear(fabrica, opciones);
            using CancellationTokenSource una = new();
            using CancellationTokenSource fin = new();
            _ = await EjecutarAsync(sesion, "hola");
            Task[] lecturas = await OcuparPlazasAsync(sesion, fabrica, [una.Token, .. Enumerable.Repeat(fin.Token, SesionShell.MaxCanalesExecSimultaneos - 1)]);
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");
            fabrica.Ultima!.IsRechazandoAperturas = true;
            SesionShell.EscrituraEnum?[] esperadas = isAcabaUna ? [SesionShell.EscrituraEnum.CtrlC] : [SesionShell.EscrituraEnum.CtrlC, SesionShell.EscrituraEnum.Recuperacion];

            // Act
            long desde = Stopwatch.GetTimestamp();
            _ = colgado.SolicitarCancelacion();
            if (isAcabaUna)
            {
                _ = await PasaAsync(() => sesion.CanalesRechazados == 1, TimeSpan.FromSeconds(1));
                fabrica.Ultima.IsRechazandoAperturas = false;
                await una.CancelAsync();
            }

            await colgado.Finalizacion.WaitAsync(Limite);
            TimeSpan duracion = Stopwatch.GetElapsedTime(desde);
            await una.CancelAsync();
            await AcabarAsync(lecturas, fin);

            // Assert
            _ = colgado.Aviso.Should().Be("Cancelado: se envió Ctrl+C al proceso. " + (isAcabaUna ? AvisoOtroLector : AvisoSinSaber(NoAdmitioOtroCanal)));
            _ = DesdeElCtrlC(escrituras).Should().Equal(esperadas);
            _ = duracion.TotalSeconds.Should().BeLessThan(3, "se espera como mucho EsperaTrasCtrlC, 2 s");
        }

        // El canal de más es uno. Si el servidor no ha cerrado el anterior de la misma interrupción, el siguiente hace cola como los demás.
        [Fact]
        public async Task Cancelar_ConLasPlazasOcupadasYElCanalDeMasSinCerrar_NoAbreOtro()
        {
            // Arrange: desde la primera mirada el servidor no confirma ningún canal más, ni lo cierra aunque ya no se le espere.
            using SemaphoreSlim aperturas = new(100);
            FabricaFalsa fabrica = new(c =>
            {
                if (c.Contains(LecturaLarga, StringComparison.Ordinal))
                    return SinFin;
                if (!IsMirada(c))
                    return Guion(c);
                while (aperturas.Wait(0))
                {
                }

                return new RespuestaFalsa("", 10);
            })
            { BloqueoAperturaExec = aperturas };
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(2) });
            using CancellationTokenSource fin = new();
            _ = await EjecutarAsync(sesion, "hola");
            Task[] lecturas = await OcuparPlazasAsync(sesion, fabrica, Enumerable.Repeat(fin.Token, SesionShell.MaxCanalesExecSimultaneos));
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");

            // Act
            try
            {
                _ = colgado.SolicitarCancelacion();
                await colgado.Finalizacion.WaitAsync(Limite);
            }
            finally
            {
                _ = aperturas.Release(10);
            }

            // Assert
            _ = colgado.Aviso.Should().Contain("seguía leyendo del terminal").And.Contain("El programa, o parte de lo que va detrás");
            _ = fabrica.Ultima!.MaxExecSimultaneos.Should().Be(SesionShell.MaxCanalesExecSimultaneos + 1);
            _ = fabrica.Ultima.Comandos.Should().NotContain(c => c.Contains("kill -HUP", StringComparison.Ordinal));
            await AcabarAsync(lecturas, fin);
            await EsperasPrueba.EsperarHastaAsync(() => sesion.CanalesExecActivos == 0);
        }

        // La mirada va a la vez que la pausa de 300 ms de después del Ctrl+C: si cabe en ella, cancelar no tarda más. La mediana de siete.
        [Fact]
        public async Task Cancelar_MirarQuienLeeNoAlargaUnaCancelacionCorriente()
        {
            // Arrange
            int miradas = 0;
            FabricaFalsa fabrica = ConMiradas([0], () =>
            {
                _ = Interlocked.Increment(ref miradas);
                Thread.Sleep(TimeSpan.FromMilliseconds(200));
            });
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(4) });
            List<double> tardaron = [];

            // Act
            for (int i = 0; i < 7; i++)
            {
                Peticion colgado = await EnMarchaAsync(sesion, "colgado");
                // Pasada la pausa que sigue a su marca de inicio, para medir solo lo de después del Ctrl+C.
                await Task.Delay(TimeSpan.FromMilliseconds(150));
                long desde = Stopwatch.GetTimestamp();
                _ = colgado.SolicitarCancelacion();
                await colgado.Finalizacion.WaitAsync(Limite);
                tardaron.Add(Stopwatch.GetElapsedTime(desde).TotalMilliseconds);
            }

            // Assert
            _ = miradas.Should().Be(7);
            _ = tardaron.Order().ElementAt(3).Should().BeInRange(290, 450, "ms: {0}", string.Join(' ', tardaron.Select(t => $"{t:0}")));
        }

        // Mientras se espera a que ese programa acabe, ssh_reset_shell y el cierre de la sesión no esperan a nadie.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResetOCierreMientrasLeeOtroPrograma_TerminaAlMomento(bool isCierre)
        {
            // Arrange: la primera mirada lo ve y la segunda no responde nunca.
            int miradas = 0;
            FabricaFalsa fabrica = new(c => !IsMirada(c) ? Guion(c) : Interlocked.Increment(ref miradas) == 1 ? new RespuestaFalsa("", 10) : new RespuestaFalsa("", 0, ComportamientoFalsoEnum.Colgado));
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(60));
            await using SesionShell sesion = Crear(fabrica, opciones);
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");
            _ = colgado.SolicitarCancelacion();
            await EsperasPrueba.EsperarHastaAsync(() => Volatile.Read(ref miradas) == 2);

            // Act
            if (isCierre)
                await sesion.DisposeAsync().AsTask().WaitAsync(Limite);
            else
                _ = sesion.SolicitarResetConLimpieza();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = colgado.Aviso.Should().NotContain("seguía leyendo");
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC);
            if (!isCierre)
                _ = Texto(await EjecutarAsync(sesion, "siguiente")).Should().Be("eco:siguiente\n");
        }

        // Lo mismo si aún no se sabe quién lee y ya ha pasado la pausa que sigue al Ctrl+C: tampoco se escribe nada al salir.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResetOCierreSinSaberAunQuienLee_NoEscribeNada(bool isCierre)
        {
            // Arrange: la primera mirada no responde nunca.
            FabricaFalsa fabrica = new(c => IsMirada(c) ? new RespuestaFalsa("", 0, ComportamientoFalsoEnum.Colgado) : Guion(c));
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(60));
            await using SesionShell sesion = Crear(fabrica, opciones);
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            _ = colgado.SolicitarCancelacion();
            await EsperasPrueba.EsperarHastaAsync(() => canal.InstanteCtrlC != 0 && Stopwatch.GetElapsedTime(canal.InstanteCtrlC) > TimeSpan.FromMilliseconds(600));

            // Act
            if (isCierre)
                await sesion.DisposeAsync().AsTask().WaitAsync(Limite);
            else
                _ = sesion.SolicitarResetConLimpieza();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC);
        }

        // Lo peor que puede tardar: otro programa lee, y desde que se sabe el servidor no contesta a nada, ni a la segunda mirada, ni al SIGHUP, ni
        // al cierre. EsperaTrasCtrlC (aquí 2 s), EsperaColgar (1,75) y el cierre sin confirmar (1): con los 5 s de serie, cabe en los 8 que espera
        // ssh_cancel.
        [Fact]
        public async Task Cancelar_LeeOtroYElServidorDejaDeContestar_NoEsperaMasQueLaSumaDeLosPlazos()
        {
            // Arrange
            int miradas = 0;
            using ManualResetEventSlim confirmacion = new(false);
            FabricaFalsa fabrica = new(c => IsMirada(c) && Interlocked.Increment(ref miradas) == 1 ? new RespuestaFalsa("", 10)
                : IsMirada(c) || c.Contains("kill -HUP", StringComparison.Ordinal) ? new RespuestaFalsa("", 0, ComportamientoFalsoEnum.Colgado) : Guion(c));
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(2));
            await using SesionShell sesion = Crear(fabrica, opciones);
            Peticion colgado = await EnMarchaAsync(sesion, "colgado");
            fabrica.Ultima!.CanalActual!.RetenerCierre(confirmacion);

            // Act
            long desde = Stopwatch.GetTimestamp();
            TimeSpan duracion;
            try
            {
                _ = colgado.SolicitarCancelacion();
                await colgado.Finalizacion.WaitAsync(Limite);
                duracion = Stopwatch.GetElapsedTime(desde);
            }
            finally
            {
                confirmacion.Set();
            }

            // Assert
            _ = miradas.Should().Be(2);
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC);
            _ = colgado.Aviso.Should().Contain("seguía leyendo del terminal (native_ssh no le ha escrito nada, pero al cerrarse el terminal recibe el fin de la entrada: si estaba preguntando algo, compruébalo antes de seguir): se cerró el canal del shell, pero el servidor no confirmó el cierre en 1 s")
                .And.Contain("El programa, o parte de lo que va detrás de una orden que espera algo del terminal");
            _ = duracion.TotalSeconds.Should().BeInRange(4.6, 5.75, "son 4,75 s, y con otro plazo de 1 s o más pasaría de ahí");
        }
    }
}

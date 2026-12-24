using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Sistema;

namespace NativeSsh.Test.Seguridad
{
    public sealed partial class DestinosSoloLecturaTests
    {
        // Lo resuelto de las entradas se recuerda (cada ssh_exec a otro destino no espera otra vez al DNS por ellas); el destino
        // se resuelve en cada llamada.
        [Fact]
        public async Task Resolucion_SeRecuerdaLaDeLasEntradasNoLaDelDestino()
        {
            // Arrange
            Dictionary<string, int> consultas = [];
            Task<IPAddress[]> Contador(string nombre, CancellationToken token)
            {
                lock (consultas)
                    consultas[nombre] = consultas.GetValueOrDefault(nombre) + 1;
                return ResolverFalso(nombre, token);
            }

            _ = DestinosSoloLectura.TryParsear("prod.ejemplo", out DestinosSoloLectura destinos, out _, Contador).Should().BeTrue();

            // Act
            bool isPrimera = await destinos.IsSoloLecturaAsync(Destino("ana@otro.ejemplo"), CancellationToken.None);
            bool isSegunda = await destinos.IsSoloLecturaAsync(Destino("ana@otro.ejemplo"), CancellationToken.None);

            // Assert
            _ = isPrimera.Should().BeFalse();
            _ = isSegunda.Should().BeFalse();
            _ = consultas.Should().BeEquivalentTo(new Dictionary<string, int> { ["prod.ejemplo"] = 1, ["otro.ejemplo"] = 2 });
        }

        // El destino no se recuerda: si su nombre pasa a apuntar a la dirección de una entrada (DNS que cambia entre dos
        // llamadas), la llamada siguiente ya lo ve. Antes se comparaba con lo resuelto hasta 5 minutos antes mientras SSH.NET
        // resolvía de nuevo al conectar.
        [Fact]
        public async Task Destino_QueCambiaDeDireccion_SeVeEnLaLlamadaSiguiente()
        {
            // Arrange
            int consultas = 0;
            Task<IPAddress[]> Cambiante(string nombre, CancellationToken _) =>
                Task.FromResult(new[] { IPAddress.Parse(Interlocked.Increment(ref consultas) == 1 ? "10.0.0.9" : "10.0.0.5") });

            _ = DestinosSoloLectura.TryParsear("10.0.0.5", out DestinosSoloLectura destinos, out _, Cambiante).Should().BeTrue();

            // Act
            ComprobacionSoloLectura antes = await destinos.ComprobarAsync(Destino("root@cambia.ejemplo"), CancellationToken.None);
            bool? isSinRed = destinos.IsSoloLecturaSinRed(Destino("root@cambia.ejemplo"));
            ComprobacionSoloLectura despues = await destinos.ComprobarAsync(Destino("root@cambia.ejemplo"), CancellationToken.None);

            // Assert
            _ = antes.Should().Be(new ComprobacionSoloLectura(false, null));
            _ = isSinRed.Should().BeNull("lo resuelto del destino no se recuerda: ssh_status no puede saberlo sin red");
            _ = despues.Should().Be(new ComprobacionSoloLectura(true, null));
        }

        // Si una entrada que coincide en usuario y puerto, o el propio destino, no se pudo resolver, no se sabe si es la misma
        // máquina: se trata como de solo lectura y se dice qué nombre no se resolvió (ante la duda, se deniega).
        [Theory]
        [InlineData("prod.ejemplo, nadie.ejemplo", "root@10.0.0.9", "nadie.ejemplo")]
        [InlineData("nadie.ejemplo", "root@otro.ejemplo", "nadie.ejemplo")]
        [InlineData("10.0.0.5", "root@nadie.ejemplo", "nadie.ejemplo")]
        [InlineData("prod.ejemplo", "root@nadie.ejemplo", "nadie.ejemplo")]
        public async Task NombreNoResuelto_SeRechazaPorSeguridadYLoNombra(string configuracion, string destino, string noResuelto)
        {
            // Arrange
            _ = DestinosSoloLectura.TryParsear(configuracion, out DestinosSoloLectura destinos, out _, ResolverFalso).Should().BeTrue();

            // Act
            ComprobacionSoloLectura comprobacion = await destinos.ComprobarAsync(Destino(destino), CancellationToken.None);

            // Assert
            _ = comprobacion.IsSoloLectura.Should().BeTrue();
            _ = comprobacion.NoResuelto.Should().Be(noResuelto);
        }

        // Una entrada que no se resuelve no afecta a los destinos que no coinciden en usuario o puerto, ni a la que ya
        // coincide por otra entrada.
        [Theory]
        [InlineData("deploy@nadie.ejemplo", "root@otro.ejemplo", false)]
        [InlineData("nadie.ejemplo:2222", "root@otro.ejemplo", false)]
        [InlineData("nadie.ejemplo, otro.ejemplo", "root@otro.ejemplo", true)]
        [InlineData("nadie.ejemplo, prod.ejemplo", "root@10.0.0.5", true)]
        public async Task NombreNoResuelto_SoloCuentaSiPodriaSerElDestino(string configuracion, string destino, bool isSoloLectura)
        {
            // Arrange
            _ = DestinosSoloLectura.TryParsear(configuracion, out DestinosSoloLectura destinos, out _, ResolverFalso).Should().BeTrue();

            // Act
            ComprobacionSoloLectura comprobacion = await destinos.ComprobarAsync(Destino(destino), CancellationToken.None);

            // Assert
            _ = comprobacion.IsSoloLectura.Should().Be(isSoloLectura);
            _ = comprobacion.NoResuelto.Should().BeNull();
        }

        // Una resolución que acaba bien pero sin ninguna dirección cuenta como no resuelta (no se sabe a qué máquina apunta): no
        // se recuerda como un éxito vacío, que no coincidiría con nada y dejaría escribir.
        [Fact]
        public async Task ResolucionSinDirecciones_CuentaComoNoResuelta()
        {
            // Arrange
            int consultas = 0;
            Task<IPAddress[]> Vacio(string nombre, CancellationToken token)
            {
                _ = Interlocked.Increment(ref consultas);
                return Task.FromResult(Array.Empty<IPAddress>());
            }

            _ = DestinosSoloLectura.TryParsear("prod.ejemplo", out DestinosSoloLectura destinos, out _, Vacio).Should().BeTrue();

            // Act
            ComprobacionSoloLectura primera = await destinos.ComprobarAsync(Destino("root@10.0.0.5"), CancellationToken.None);
            bool? isSinRed = destinos.IsSoloLecturaSinRed(Destino("root@10.0.0.5"));
            ComprobacionSoloLectura segunda = await destinos.ComprobarAsync(Destino("root@10.0.0.5"), CancellationToken.None);

            // Assert
            _ = primera.Should().Be(new ComprobacionSoloLectura(true, "prod.ejemplo", Entrada: "prod.ejemplo"));
            _ = isSinRed.Should().BeNull("no se recordó nada");
            _ = segunda.Should().Be(new ComprobacionSoloLectura(true, "prod.ejemplo", Entrada: "prod.ejemplo"));
            _ = consultas.Should().Be(2, "se vuelve a resolver");
        }

        // Un fallo pasajero del DNS no se recuerda: en cuanto el nombre se resuelve, la comparación es por sus direcciones.
        [Fact]
        public async Task FalloDeResolucion_NoSeRecuerda()
        {
            // Arrange
            int consultas = 0;
            Task<IPAddress[]> Pasajero(string nombre, CancellationToken _) =>
                Interlocked.Increment(ref consultas) == 1
                    ? Task.FromException<IPAddress[]>(new SocketException((int)SocketError.TryAgain))
                    : Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") });

            _ = DestinosSoloLectura.TryParsear("prod.ejemplo", out DestinosSoloLectura destinos, out _, Pasajero).Should().BeTrue();

            // Act
            ComprobacionSoloLectura durante = await destinos.ComprobarAsync(Destino("root@10.0.0.6"), CancellationToken.None);
            ComprobacionSoloLectura despues = await destinos.ComprobarAsync(Destino("root@10.0.0.6"), CancellationToken.None);
            ComprobacionSoloLectura laIp = await destinos.ComprobarAsync(Destino("root@10.0.0.5"), CancellationToken.None);

            // Assert
            _ = durante.Should().Be(new ComprobacionSoloLectura(true, "prod.ejemplo", Entrada: "prod.ejemplo"));
            _ = despues.Should().Be(new ComprobacionSoloLectura(false, null));
            _ = laIp.Should().Be(new ComprobacionSoloLectura(true, null));
            _ = consultas.Should().Be(2, "el fallo no se recuerda; el éxito sí");
        }

        // El plazo se cumple aunque la resolución no haga caso de la cancelación (como getaddrinfo, que no se puede cancelar):
        // se deja de esperar y se rechaza. Las comprobaciones a la vez del mismo nombre comparten la resolución; la siguiente,
        // con la anterior ya vencida, lanza otra (así se vuelve a resolver cuando el DNS responda). Cuánto tarda lo fija su gemelo
        // de la categoría Tiempos.
        [Fact]
        public async Task ResolucionQueNoTermina_SeRechazaAlVencerElPlazoYLaSiguienteLanzaOtra()
        {
            // Arrange y Act
            (ComprobacionSoloLectura[] resultados, ComprobacionSoloLectura otraVez, int consultas, _) = await ResolucionColgadaAsync();

            // Assert
            _ = resultados.Should().AllBeEquivalentTo(new ComprobacionSoloLectura(true, "prod.ejemplo", Entrada: "prod.ejemplo"));
            _ = otraVez.Should().Be(new ComprobacionSoloLectura(true, "prod.ejemplo", Entrada: "prod.ejemplo"));
            _ = consultas.Should().Be(2, "una sola resolución en curso por nombre para las diez a la vez y otra para la siguiente");
        }

        // El mismo caso con el reloj como oráculo: cada llamada espera como mucho el plazo y la recogida (4,5 s). El límite de 11 s
        // es de reloj sobre dos plazos y la carga de la suite lo movía (11,65 s): va con las de tiempos medidos.
        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task ResolucionQueNoTermina_NoEsperaMasQueElPlazo()
        {
            // Arrange y Act
            (_, _, _, TimeSpan tardado) = await ResolucionColgadaAsync();

            // Assert
            _ = tardado.Should().BeLessThan(TimeSpan.FromSeconds(11), "cada llamada espera como mucho el plazo y la recogida (4,5 s)");
        }

        // Diez comprobaciones a la vez de una entrada cuya resolución no termina nunca y, vencidas, otra más: lo que dieron, cuántas
        // resoluciones se lanzaron y cuánto tardó todo.
        private static async Task<(ComprobacionSoloLectura[] Resultados, ComprobacionSoloLectura OtraVez, int Consultas, TimeSpan Tardado)> ResolucionColgadaAsync()
        {
            int consultas = 0;
            TaskCompletionSource<IPAddress[]> nunca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<IPAddress[]> Colgado(string nombre, CancellationToken token)
            {
                _ = Interlocked.Increment(ref consultas);
                return nunca.Task;
            }

            _ = DestinosSoloLectura.TryParsear("prod.ejemplo", out DestinosSoloLectura destinos, out _, Colgado).Should().BeTrue();
            Stopwatch reloj = Stopwatch.StartNew();
            ComprobacionSoloLectura[] resultados = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => destinos.ComprobarAsync(Destino("root@10.0.0.5"), CancellationToken.None))).WaitAsync(TimeSpan.FromSeconds(30));
            ComprobacionSoloLectura otraVez = await destinos.ComprobarAsync(Destino("root@10.0.0.5"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            TimeSpan tardado = reloj.Elapsed;
            int lanzadas = Volatile.Read(ref consultas);
            nunca.SetResult([IPAddress.Parse("10.0.0.5")]);
            return (resultados, otraVez, lanzadas, tardado);
        }

        // Con muchos nombres distintos colgados a la vez, las resoluciones en curso tienen tope: las que pasan de él no se
        // lanzan y se rechazan al momento.
        [Fact]
        public async Task ResolucionesEnCurso_TienenTope()
        {
            // Arrange
            int consultas = 0;
            TaskCompletionSource<IPAddress[]> nunca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<IPAddress[]> Colgado(string nombre, CancellationToken token)
            {
                _ = Interlocked.Increment(ref consultas);
                return nunca.Task;
            }

            _ = DestinosSoloLectura.TryParsear("10.0.0.5", out DestinosSoloLectura destinos, out _, Colgado).Should().BeTrue();

            // Act
            ComprobacionSoloLectura[] resultados = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => destinos.ComprobarAsync(Destino($"root@nombre{i}.ejemplo"), CancellationToken.None))).WaitAsync(TimeSpan.FromSeconds(30));

            // Assert
            _ = resultados.Should().OnlyContain(r => r.IsSoloLectura && r.NoResuelto != null);
            _ = consultas.Should().Be(DestinosSoloLectura.MaxResolucionesEnCurso);
            nunca.SetResult([IPAddress.Parse("10.0.0.9")]);
        }

        // Un destino cuya resolución se queda colgada (no hace caso del plazo, como getaddrinfo con el TCP/53 colgado) no se
        // sigue esperando: al vencer su plazo deja de estar en curso, y cuando el DNS ya responde, la comprobación siguiente
        // vuelve a resolver el nombre (antes esperaba para siempre la colgada y rechazaba).
        [Fact]
        public async Task DestinoColgado_DnsRecuperado_LaSiguienteVuelveAResolver()
        {
            // Arrange
            int consultas = 0;
            TaskCompletionSource<IPAddress[]> nunca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<IPAddress[]> Resolver(string nombre, CancellationToken token) =>
                Interlocked.Increment(ref consultas) == 1 ? nunca.Task : Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") });

            _ = DestinosSoloLectura.TryParsear("10.0.0.5", out DestinosSoloLectura destinos, out _, Resolver).Should().BeTrue();
            ComprobacionSoloLectura colgada = await destinos.ComprobarAsync(Destino("root@prod.ejemplo"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            // Act
            ComprobacionSoloLectura siguiente = await destinos.ComprobarAsync(Destino("root@prod.ejemplo"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            nunca.SetResult([IPAddress.Parse("10.0.0.9")]);

            // Assert
            _ = colgada.Should().Be(new ComprobacionSoloLectura(true, "prod.ejemplo"));
            _ = siguiente.Should().Be(new ComprobacionSoloLectura(true, null), "el DNS ya responde: prod.ejemplo es 10.0.0.5, que es de solo lectura");
            _ = consultas.Should().Be(2);
        }

        // Lo mismo con una entrada: su resolución colgada no se sigue esperando y, con el DNS ya sano, la siguiente la resuelve.
        [Fact]
        public async Task EntradaColgada_DnsRecuperado_LaSiguienteVuelveAResolver()
        {
            // Arrange
            int consultas = 0;
            TaskCompletionSource<DireccionesPorFamilia> nunca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<DireccionesPorFamilia> ResolverEntrada(string nombre, CancellationToken token) =>
                Interlocked.Increment(ref consultas) == 1 ? nunca.Task : Task.FromResult(new DireccionesPorFamilia([IPAddress.Parse("10.0.0.5")], []));

            _ = DestinosSoloLectura.TryParsear("prod.ejemplo", out DestinosSoloLectura destinos, out _, ResolverFalso, ResolverEntrada).Should().BeTrue();
            ComprobacionSoloLectura colgada = await destinos.ComprobarAsync(Destino("root@10.0.0.5"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            // Act
            ComprobacionSoloLectura siguiente = await destinos.ComprobarAsync(Destino("root@10.0.0.5"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            nunca.SetResult(default);

            // Assert
            _ = colgada.Should().Be(new ComprobacionSoloLectura(true, "prod.ejemplo", Entrada: "prod.ejemplo"));
            _ = siguiente.Should().Be(new ComprobacionSoloLectura(true, null));
            _ = consultas.Should().Be(2);
        }

        // Con muchos nombres de destino colgados (más que las resoluciones que puede haber a la vez), las ranuras se liberan al
        // vencer el plazo: después, un nombre que el DNS sí resuelve se resuelve (antes, con 16 colgados, todo se rechazaba
        // por el cupo para siempre).
        [Fact]
        public async Task RanurasConNombresColgados_SeLiberanAlVencerElPlazo()
        {
            // Arrange
            TaskCompletionSource<IPAddress[]> nunca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<IPAddress[]> Resolver(string nombre, CancellationToken token) =>
                nombre.StartsWith("colgado", StringComparison.Ordinal) ? nunca.Task : ResolverFalso(nombre, token);

            _ = DestinosSoloLectura.TryParsear("10.0.0.5", out DestinosSoloLectura destinos, out _, Resolver).Should().BeTrue();
            ComprobacionSoloLectura[] colgados = await Task.WhenAll(Enumerable.Range(0, 2 * DestinosSoloLectura.MaxResolucionesEnCurso).Select(i => destinos.ComprobarAsync(Destino($"root@colgado{i}.ejemplo"), CancellationToken.None))).WaitAsync(TimeSpan.FromSeconds(30));

            // Act
            ComprobacionSoloLectura sano = await destinos.ComprobarAsync(Destino("root@prod.ejemplo"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            nunca.SetResult([IPAddress.Parse("10.0.0.9")]);

            // Assert
            _ = colgados.Should().OnlyContain(r => r.IsSoloLectura && r.NoResuelto != null);
            _ = sano.Should().Be(new ComprobacionSoloLectura(true, null));
        }

        // Con más entradas que resoluciones a la vez y el DNS sano, la primera comprobación no rechaza: las que no caben esperan
        // su turno dentro del plazo (antes, con 20 entradas, las que pasaban de 16 se rechazaban por el cupo).
        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task MasEntradasQueResolucionesALaVez_DnsSano_NoRechaza()
        {
            // Arrange
            int enCurso = 0;
            int maximo = 0;
            async Task<DireccionesPorFamilia> ResolverEntrada(string nombre, CancellationToken token)
            {
                int ahora = Interlocked.Increment(ref enCurso);
                InterlockedMaximo(ref maximo, ahora);
                await Task.Delay(100, token);
                _ = Interlocked.Decrement(ref enCurso);
                return new DireccionesPorFamilia([IPAddress.Parse($"10.1.{nombre.Length}.{nombre[1..nombre.IndexOf('.', StringComparison.Ordinal)]}")], []);
            }

            int entradas = DestinosSoloLectura.MaxResolucionesEnCurso + 4;
            string configuracion = string.Join(',', Enumerable.Range(0, entradas).Select(i => $"x{i}.ejemplo"));
            _ = DestinosSoloLectura.TryParsear(configuracion, out DestinosSoloLectura destinos, out _, ResolverFalso, ResolverEntrada).Should().BeTrue();

            // Act
            ComprobacionSoloLectura resultado = await destinos.ComprobarAsync(Destino("root@10.0.0.99"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            // Assert
            _ = resultado.Should().Be(new ComprobacionSoloLectura(false, null));
            _ = maximo.Should().BeLessThanOrEqualTo(DestinosSoloLectura.MaxResolucionesEnCurso);
        }

        private static void InterlockedMaximo(ref int maximo, int valor)
        {
            int actual = Volatile.Read(ref maximo);
            while (valor > actual)
            {
                int previo = Interlocked.CompareExchange(ref maximo, valor, actual);
                if (previo == actual)
                    return;
                actual = previo;
            }
        }

        // Un nombre que es a la vez el de una entrada (de otro usuario) y el del destino: lo recordado por la entrada no se usa
        // para el destino, que se resuelve de nuevo.
        [Fact]
        public async Task Destino_ConElNombreDeUnaEntradaRecordada_SeResuelveDeNuevo()
        {
            // Arrange
            int consultas = 0;
            Task<IPAddress[]> Cambiante(string nombre, CancellationToken token) =>
                Task.FromResult(new[] { IPAddress.Parse(Interlocked.Increment(ref consultas) == 1 ? "10.0.0.9" : "10.0.0.5") });

            _ = DestinosSoloLectura.TryParsear("10.0.0.5, deploy@cambia.ejemplo", out DestinosSoloLectura destinos, out _, Cambiante).Should().BeTrue();

            // Act
            ComprobacionSoloLectura laEntrada = await destinos.ComprobarAsync(Destino("deploy@10.0.0.9"), CancellationToken.None);
            ComprobacionSoloLectura elDestino = await destinos.ComprobarAsync(Destino("root@cambia.ejemplo"), CancellationToken.None);

            // Assert
            _ = laEntrada.Should().Be(new ComprobacionSoloLectura(true, null));
            _ = elDestino.Should().Be(new ComprobacionSoloLectura(true, null), "cambia.ejemplo apunta ya a 10.0.0.5, aunque la entrada recuerde 10.0.0.9");
            _ = consultas.Should().Be(2);
        }

        // Con todos los turnos de resolución ocupados durante más de lo que se espera turno, lo que no se llegó a resolver se
        // distingue de lo que no se resolvió (fallo o plazo): el rechazo puede decir que se vuelva a intentar en unos segundos
        // en lugar de culpar al DNS.
        [Fact]
        public async Task CupoLleno_SeDistingueDeNoResuelto()
        {
            // Arrange
            TaskCompletionSource<IPAddress[]> nunca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<IPAddress[]> Resolver(string nombre, CancellationToken token) =>
                nombre.StartsWith("colgado", StringComparison.Ordinal) ? nunca.Task : ResolverFalso(nombre, token);

            _ = DestinosSoloLectura.TryParsear("10.0.0.5, deploy@prod.ejemplo", out DestinosSoloLectura destinos, out _, Resolver).Should().BeTrue();
            ComprobacionSoloLectura fallo = await destinos.ComprobarAsync(Destino("root@nadie.ejemplo"), CancellationToken.None);
            Task<ComprobacionSoloLectura>[] colgados = [.. Enumerable.Range(0, DestinosSoloLectura.MaxResolucionesEnCurso).Select(i => destinos.ComprobarAsync(Destino($"root@colgado{i}.ejemplo"), CancellationToken.None))];

            // Act
            Task<ComprobacionSoloLectura> sinCupoTarea = destinos.ComprobarAsync(Destino("root@otro.ejemplo"), CancellationToken.None);
            Task<ComprobacionSoloLectura> entradaSinCupoTarea = destinos.ComprobarAsync(Destino("deploy@10.0.0.9"), CancellationToken.None);
            ComprobacionSoloLectura sinCupo = await sinCupoTarea.WaitAsync(TimeSpan.FromSeconds(30));
            ComprobacionSoloLectura entradaSinCupo = await entradaSinCupoTarea.WaitAsync(TimeSpan.FromSeconds(30));
            ComprobacionSoloLectura[] porPlazo = await Task.WhenAll(colgados).WaitAsync(TimeSpan.FromSeconds(30));
            nunca.SetResult([IPAddress.Parse("10.0.0.9")]);

            // Assert
            _ = sinCupo.Should().Be(new ComprobacionSoloLectura(true, "otro.ejemplo", IsCupoLleno: true));
            _ = entradaSinCupo.Should().Be(new ComprobacionSoloLectura(true, "prod.ejemplo", IsCupoLleno: true));
            _ = porPlazo.Should().OnlyContain(r => r.IsSoloLectura && r.NoResuelto != null && !r.IsCupoLleno);
            _ = fallo.Should().Be(new ComprobacionSoloLectura(true, "nadie.ejemplo", IsCupoLleno: false));
        }


        // Un mismo nombre resuelto a la vez como destino (tolerante: las dos familias juntas) y como entrada (falla cerrado si
        // una familia falla) no comparte la resolución en curso: la entrada no toma lo del destino. Antes, una escritura a la
        // IPv6 de una entrada cuya consulta AAAA fallaba pasaba el modo solo lectura si llegaba mientras se resolvía ese
        // nombre como destino de otra llamada.
        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task MismoNombreComoDestinoYComoEntradaALaVez_LaEntradaNoTomaLaResolucionDelDestino()
        {
            // Arrange
            TaskCompletionSource destinoLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<ResultadoResolucion> soltarDestino = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ResultadoResolucion> ResolverDestino(string nombre, CancellationToken plazo)
            {
                if (nombre != "host.ejemplo")
                    return Task.FromResult(new ResultadoResolucion([IPAddress.Parse("192.0.2.1")]));
                _ = destinoLlamado.TrySetResult();
                return soltarDestino.Task;
            }

            static Task<DireccionesPorFamilia> ResolverEntrada(string nombre, CancellationToken plazo) => Task.FromResult(nombre == "host.ejemplo"
                ? new DireccionesPorFamilia([IPAddress.Parse("10.0.0.5")], null)
                : new DireccionesPorFamilia([IPAddress.Parse("192.0.2.1")], [IPAddress.Parse("2001:db8::99")]));

            DestinosSoloLectura destinos = DestinosSoloLectura.ConResolutores("deploy@host.ejemplo, otro.ejemplo", ResolverDestino, ResolverEntrada, () => []);

            // Act
            Task<ComprobacionSoloLectura> comoDestino = destinos.ComprobarAsync(Destino("root@host.ejemplo"), CancellationToken.None);
            await destinoLlamado.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // La entrada termina sin esperar al destino (con la resolución compartida no podía: esperaba la del destino).
            ComprobacionSoloLectura entrada = await destinos.ComprobarAsync(Destino("deploy@[2001:db8::5]"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            _ = soltarDestino.TrySetResult(new ResultadoResolucion([IPAddress.Parse("10.0.0.5")]));
            ComprobacionSoloLectura destino = await comoDestino.WaitAsync(TimeSpan.FromSeconds(10));

            // Assert
            _ = entrada.IsSoloLectura.Should().BeTrue(entrada.ToString());
            _ = entrada.NoResuelto.Should().Be("host.ejemplo");
            _ = destino.IsSoloLectura.Should().BeFalse(destino.ToString());
        }

        // Una resolución que tiene que esperar turno (las MaxResolucionesEnCurso ocupadas) cuenta su límite desde que se pidió,
        // no desde que consiguió el turno: aunque el resolver no haga caso de su plazo, termina, deja de estar en curso y suelta
        // su turno antes de que venza la espera de quien la pidió. La comprobación siguiente, con el DNS ya sano, lanza otra y
        // resuelve (antes encontraba en curso la vencida, que seguía hasta 6,7 s, y rechazaba en falso).
        [Fact]
        public async Task ResolucionQueEsperaTurno_TerminaDentroDeSuLimite_YLaSiguienteVuelveAResolver()
        {
            // Arrange: las entradas son nombres que tardan 1,2 s en resolverse (un DNS lento: ocupan todos los turnos ese
            // tiempo); el destino se cuelga la primera vez (como getaddrinfo con el TCP/53 colgado) y después resuelve.
            int consultasObjetivo = 0;
            int ocupando = 0;
            TaskCompletionSource todasEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<IPAddress[]> nunca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<IPAddress[]> Resolver(string nombre, CancellationToken token)
            {
                if (nombre.StartsWith("lento", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref ocupando) == DestinosSoloLectura.MaxResolucionesEnCurso)
                        _ = todasEnCurso.TrySetResult();
                    await Task.Delay(TimeSpan.FromMilliseconds(1200), CancellationToken.None);
                    return [IPAddress.Parse("10.0.0.2")];
                }

                return Interlocked.Increment(ref consultasObjetivo) == 1 ? await nunca.Task : [IPAddress.Parse("10.0.0.99")];
            }

            string lista = string.Join(",", Enumerable.Range(0, DestinosSoloLectura.MaxResolucionesEnCurso).Select(i => $"lento{i}.ejemplo"));
            _ = DestinosSoloLectura.TryParsear(lista, out DestinosSoloLectura destinos, out string? error, Resolver).Should().BeTrue(error);
            Task<ComprobacionSoloLectura> entradas = destinos.ComprobarAsync(Destino("root@10.0.0.1"), CancellationToken.None);
            await todasEnCurso.Task.WaitAsync(TimeSpan.FromSeconds(10));
            ComprobacionSoloLectura colgada = await destinos.ComprobarAsync(Destino("root@objetivo.ejemplo"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            _ = await entradas.WaitAsync(TimeSpan.FromSeconds(30));

            // Act
            ComprobacionSoloLectura siguiente = await destinos.ComprobarAsync(Destino("root@objetivo.ejemplo"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            nunca.SetResult([IPAddress.Parse("10.0.0.99")]);

            // Assert
            _ = colgada.Should().Be(new ComprobacionSoloLectura(true, "objetivo.ejemplo"), "la primera no se resolvió: falla cerrado");
            _ = siguiente.Should().Be(new ComprobacionSoloLectura(false, null), "el DNS ya responde: objetivo.ejemplo es 10.0.0.99, que no está en la lista");
            _ = consultasObjetivo.Should().Be(2, "la siguiente lanza otra resolución: la primera ya no estaba en curso");
        }

        // El HostName de cada entrada con la configuración de ssh (ssh -G, que espera a un proceso hasta su plazo de 5 s) se lee
        // en un hilo propio, no en uno del grupo: con varias entradas y llamadas a la vez, un ssh -G lento no deja al grupo sin
        // hilos para lo demás. Lo mismo desde ssh_status (IsSoloLecturaSinRed), que espera bloqueado.
        [Fact]
        public async Task EntradasConLaConfiguracionDeSsh_SshGNoOcupaHilosDelGrupo()
        {
            // Arrange
            int enElGrupo = 0;
            int llamadas = 0;
            string? HostName(string? usuario, string servidor, int? puerto)
            {
                _ = Interlocked.Increment(ref llamadas);
                if (Thread.CurrentThread.IsThreadPoolThread)
                    _ = Interlocked.Increment(ref enElGrupo);
                return HostNameFalso(usuario, servidor, puerto);
            }

            DestinosSoloLectura destinos = ConConfiguracion("prod, interno, otro.ejemplo", HostName);

            // Act
            ComprobacionSoloLectura comprobacion = await destinos.ComprobarAsync(Destino("root@10.0.0.5"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            bool? sinRed = destinos.IsSoloLecturaSinRed(Destino("root@10.0.0.5"));

            // Assert
            _ = comprobacion.IsSoloLectura.Should().BeTrue("prod es 10.0.0.5 por su HostName");
            _ = sinRed.Should().BeTrue();
            _ = llamadas.Should().BeGreaterThanOrEqualTo(6, "tres entradas, en la comprobación y en la de ssh_status");
            _ = enElGrupo.Should().Be(0, "ningún ssh -G en un hilo del grupo");
        }
    }
}

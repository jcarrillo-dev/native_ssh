using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using NativeSsh.Sistema;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sistema
{
    // Resolución de las entradas de NATIVE_SSH_SOLO_LECTURA por familia (A y AAAA por separado).
    public sealed class ResolucionPorFamiliaTests
    {
        // Una familia que falla después de vencer el plazo (getaddrinfo no se puede cancelar: se deja de esperar a su hilo) tiene
        // quien observe su fallo (TareasAbandonadas). Antes quedaba como una excepción de tarea sin observar. Sin esperas por
        // tiempo: el plazo se cancela cuando las dos familias están en curso, y la prueba suelta el fallo después.
        [Fact]
        public async Task FamiliaQueFallaTrasVencerElPlazo_SuFalloSeObserva()
        {
            // Arrange
            SocketException fallo = new((int)SocketError.HostNotFound);
            using ManualResetEventSlim soltar = new(false);
            int enCurso = 0;
            TaskCompletionSource lasDos = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<string> observado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            IPAddress[]? Resolver(string nombre, AddressFamily familia)
            {
                if (Interlocked.Increment(ref enCurso) == 2)
                    _ = lasDos.TrySetResult();
                _ = soltar.Wait(TimeSpan.FromSeconds(30));
                throw fallo;
            }

            void AlObservar(string que, Exception ex)
            {
                if (ReferenceEquals(ex, fallo) || (ex is AggregateException agregada && agregada.Flatten().InnerExceptions.Any(i => ReferenceEquals(i, fallo))))
                    _ = observado.TrySetResult(que);
            }

            NativeSsh.Comun.TareasAbandonadas.OnFalloObservadoPruebaEvent += AlObservar;
            try
            {
                using CancellationTokenSource plazo = new();
                Task<DireccionesPorFamilia> resolucion = ResolucionPorFamilia.ResolverAsync($"abandonada-{Guid.NewGuid():N}.ejemplo", Resolver, plazo.Token);
                await lasDos.Task.WaitAsync(TimeSpan.FromSeconds(10));
                plazo.Cancel();
                DireccionesPorFamilia direcciones = await resolucion.WaitAsync(TimeSpan.FromSeconds(10));

                // Act
                soltar.Set();
                string que = await observado.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Assert
                _ = (direcciones.Ipv4, direcciones.Ipv6).Should().Be((null, null), "precondición: al vencer el plazo, las dos cuentan como fallidas");
                _ = que.Should().NotBeNullOrEmpty();
            }
            finally
            {
                NativeSsh.Comun.TareasAbandonadas.OnFalloObservadoPruebaEvent -= AlObservar;
                soltar.Set();
            }
        }

        // Ese fallo deja su línea en el log (EventId 17, Debug) aunque la resolución no tenga logger propio: la del registro de
        // reserva (TareasAbandonadas.Registro, que fija Program), con los tipos de la excepción y sin su mensaje, que puede
        // llevar texto del servidor.
        [Fact]
        public async Task FamiliaQueFallaTrasVencerElPlazo_SuFalloQuedaEnElLogPorTipo()
        {
            // Arrange
            FalloFamiliaPruebaException fallo = new("MENSAJE-DEL-SERVIDOR-7c1f");
            using ManualResetEventSlim soltar = new(false);
            int enCurso = 0;
            TaskCompletionSource lasDos = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource observado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            IPAddress[]? Resolver(string nombre, AddressFamily familia)
            {
                if (Interlocked.Increment(ref enCurso) == 2)
                    _ = lasDos.TrySetResult();
                _ = soltar.Wait(TimeSpan.FromSeconds(30));
                throw fallo;
            }

            void AlObservar(string que, Exception ex)
            {
                if (ReferenceEquals(ex, fallo) || (ex is AggregateException agregada && agregada.Flatten().InnerExceptions.Any(i => ReferenceEquals(i, fallo))))
                    _ = observado.TrySetResult();
            }

            using LoggerPrueba registro = new();
            ILogger? anterior = NativeSsh.Comun.TareasAbandonadas.Registro;
            NativeSsh.Comun.TareasAbandonadas.Registro = registro;
            NativeSsh.Comun.TareasAbandonadas.OnFalloObservadoPruebaEvent += AlObservar;
            try
            {
                using CancellationTokenSource plazo = new();
                Task<DireccionesPorFamilia> resolucion = ResolucionPorFamilia.ResolverAsync($"registrada-{Guid.NewGuid():N}.ejemplo", Resolver, plazo.Token);
                await lasDos.Task.WaitAsync(TimeSpan.FromSeconds(10));
                plazo.Cancel();
                _ = await resolucion.WaitAsync(TimeSpan.FromSeconds(10));

                // Act
                soltar.Set();
                await observado.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Assert: la línea se escribe antes de avisar a la prueba (TareasAbandonadas.Observar).
                EntradaLog[] lineas = [.. registro.Entradas.Where(e => e.Mensaje.Contains(nameof(FalloFamiliaPruebaException), StringComparison.Ordinal))];
                using (new AssertionScope())
                {
                    _ = lineas.Should().NotBeEmpty();
                    _ = lineas.Should().OnlyContain(e => e.Evento == 17 && e.Nivel == LogLevel.Debug);
                    _ = lineas.Should().OnlyContain(e => !e.Mensaje.Contains("MENSAJE-DEL-SERVIDOR-7c1f", StringComparison.Ordinal));
                }
            }
            finally
            {
                NativeSsh.Comun.TareasAbandonadas.OnFalloObservadoPruebaEvent -= AlObservar;
                NativeSsh.Comun.TareasAbandonadas.Registro = anterior;
                soltar.Set();
            }
        }

        private sealed class FalloFamiliaPruebaException(string mensaje) : Exception(mensaje);

        // Con el resolver asíncrono (el de Linux, un proceso por familia), una familia cuya tarea falla con una excepción cuenta
        // como fallida y su fallo se observa: va al log por tipo (EventId 17), sin su mensaje. Antes se tomaba sin dirección y la
        // excepción se descartaba sin leerla ni dejar rastro.
        [Fact]
        public async Task ResolverAsincronoConUnaFamiliaQueFalla_SuFalloSeObservaYQuedaEnElLogPorTipo()
        {
            // Arrange
            FalloFamiliaPruebaException fallo = new("MENSAJE-DEL-RESOLVER-3b9e");
            TaskCompletionSource<string> observado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<ResultadoResolucion> Lanzar(string nombre, AddressFamily familia, CancellationToken plazo) =>
                familia == AddressFamily.InterNetwork ? Task.FromException<ResultadoResolucion>(fallo) : Task.FromResult(new ResultadoResolucion([IPAddress.Parse("fd00::7")]));

            void AlObservar(string que, Exception ex)
            {
                if (ReferenceEquals(ex, fallo) || (ex is AggregateException agregada && agregada.Flatten().InnerExceptions.Any(i => ReferenceEquals(i, fallo))))
                    _ = observado.TrySetResult(que);
            }

            using LoggerPrueba registro = new();
            ILogger? anterior = NativeSsh.Comun.TareasAbandonadas.Registro;
            NativeSsh.Comun.TareasAbandonadas.Registro = registro;
            NativeSsh.Comun.TareasAbandonadas.OnFalloObservadoPruebaEvent += AlObservar;
            try
            {
                // Act
                DireccionesPorFamilia direcciones = await ResolucionPorFamilia.ResolverAsync($"familia-{Guid.NewGuid():N}.ejemplo", Lanzar, CancellationToken.None);
                string que = await observado.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Assert
                EntradaLog[] lineas = [.. registro.Entradas.Where(e => e.Mensaje.Contains(nameof(FalloFamiliaPruebaException), StringComparison.Ordinal))];
                using (new AssertionScope())
                {
                    _ = direcciones.Ipv4.Should().BeNull("la familia que falló no tiene direcciones");
                    _ = direcciones.Ipv6.Should().Equal(IPAddress.Parse("fd00::7"));
                    _ = que.Should().NotBeNullOrEmpty();
                    _ = lineas.Should().NotBeEmpty();
                    _ = lineas.Should().OnlyContain(e => e.Evento == 17 && e.Nivel == LogLevel.Debug && !e.Mensaje.Contains("MENSAJE-DEL-RESOLVER-3b9e", StringComparison.Ordinal));
                }
            }
            finally
            {
                NativeSsh.Comun.TareasAbandonadas.OnFalloObservadoPruebaEvent -= AlObservar;
                NativeSsh.Comun.TareasAbandonadas.Registro = anterior;
            }
        }

        // Las dos familias a la vez: vacío (sin direcciones de esa familia) y null (fallo) pasan tal cual; una excepción es
        // un fallo de esa familia.
        [Fact]
        public async Task CadaFamiliaPorSuLado()
        {
            // Arrange
            static IPAddress[]? SoloIpv4(string nombre, AddressFamily familia) => familia == AddressFamily.InterNetwork ? [IPAddress.Parse("10.0.0.5")] : [];
            static IPAddress[]? FallaIpv6(string nombre, AddressFamily familia) => familia == AddressFamily.InterNetwork ? [IPAddress.Parse("10.0.0.5")] : null;
            static IPAddress[]? LanzaIpv4(string nombre, AddressFamily familia) => familia == AddressFamily.InterNetwork ? throw new InvalidOperationException("prueba") : [IPAddress.Parse("fd00::5")];

            // Act
            DireccionesPorFamilia soloIpv4 = await ResolucionPorFamilia.ResolverAsync("prod.ejemplo", SoloIpv4, CancellationToken.None);
            DireccionesPorFamilia fallaIpv6 = await ResolucionPorFamilia.ResolverAsync("prod.ejemplo", FallaIpv6, CancellationToken.None);
            DireccionesPorFamilia lanzaIpv4 = await ResolucionPorFamilia.ResolverAsync("prod.ejemplo", LanzaIpv4, CancellationToken.None);

            // Assert
            _ = soloIpv4.Ipv4.Should().Equal(IPAddress.Parse("10.0.0.5"));
            _ = soloIpv4.Ipv6.Should().BeEmpty();
            _ = soloIpv4.HasFallo.Should().BeFalse();
            _ = fallaIpv6.Ipv6.Should().BeNull();
            _ = fallaIpv6.HasFallo.Should().BeTrue();
            _ = lanzaIpv4.Ipv4.Should().BeNull();
            _ = lanzaIpv4.Ipv6.Should().Equal(IPAddress.Parse("fd00::5"));
        }

        // Cada familia se resuelve en un hilo propio, no en uno del grupo: la consulta bloquea su hilo y no se puede cancelar,
        // y con el grupo ocupado (otras consultas colgadas, carga) la que sí termina no empezaría dentro del plazo.
        [Fact]
        public async Task CadaFamiliaEnUnHiloPropio_NoEnElGrupoDeHilos()
        {
            // Arrange
            bool[] enElGrupo = [true, true];
            IPAddress[]? Anotar(string nombre, AddressFamily familia)
            {
                enElGrupo[familia == AddressFamily.InterNetwork ? 0 : 1] = Thread.CurrentThread.IsThreadPoolThread;
                return [];
            }

            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));

            // Act
            _ = await ResolucionPorFamilia.ResolverAsync("prod.ejemplo", Anotar, plazo.Token);

            // Assert
            _ = enElGrupo.Should().Equal([false, false], "IPv4 e IPv6 se resuelven en un hilo propio cada una");
        }

        // El plazo cubre las dos consultas: la familia que no termina (getaddrinfo no se puede cancelar) cuenta como fallida
        // al vencer y la otra se devuelve; no se espera a la colgada.
        [Fact]
        public async Task FamiliaColgada_FallaAlVencerElPlazoYLaOtraSeDevuelve()
        {
            // Arrange
            using ManualResetEventSlim soltar = new(false);
            IPAddress[]? Ipv6Colgada(string nombre, AddressFamily familia)
            {
                if (familia == AddressFamily.InterNetworkV6)
                    _ = soltar.Wait(TimeSpan.FromSeconds(30));
                return [familia == AddressFamily.InterNetwork ? IPAddress.Parse("10.0.0.5") : IPAddress.Parse("fd00::5")];
            }

            using CancellationTokenSource plazo = new(TimeSpan.FromMilliseconds(300));
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            DireccionesPorFamilia resultado = await ResolucionPorFamilia.ResolverAsync("prod.ejemplo", Ipv6Colgada, plazo.Token);
            TimeSpan tardado = reloj.Elapsed;
            soltar.Set();

            // Assert
            _ = resultado.Ipv4.Should().Equal(IPAddress.Parse("10.0.0.5"));
            _ = resultado.Ipv6.Should().BeNull();
            _ = tardado.Should().BeLessThan(TimeSpan.FromSeconds(5));
        }

        // Una familia colgada no se vuelve a lanzar mientras siga sin terminar: las resoluciones siguientes del mismo nombre
        // esperan esa misma (y fallan al vencer su plazo), así que con un DNS colgado los reintentos no suman hilos bloqueados;
        // la familia que terminó sí se vuelve a preguntar, y otro nombre tiene las suyas. Al terminar la colgada, la
        // siguiente resolución la lanza de nuevo.
        [Fact]
        public async Task FamiliaColgada_NoSeVuelveALanzarMientrasSigaSinTerminar()
        {
            // Arrange
            using ManualResetEventSlim soltar = new(false);
            int ipv4Lanzadas = 0;
            int ipv6Lanzadas = 0;
            IPAddress[]? Ipv6Colgada(string nombre, AddressFamily familia)
            {
                if (familia == AddressFamily.InterNetwork)
                {
                    _ = Interlocked.Increment(ref ipv4Lanzadas);
                    return [IPAddress.Parse("10.0.0.5")];
                }

                _ = Interlocked.Increment(ref ipv6Lanzadas);
                _ = soltar.Wait(TimeSpan.FromSeconds(30));
                return [IPAddress.Parse("fd00::5")];
            }

            FamiliasEnCurso enCurso = new();
            async Task<DireccionesPorFamilia> ResolverAsync(string nombre)
            {
                using CancellationTokenSource plazo = new(TimeSpan.FromMilliseconds(200));
                return await ResolucionPorFamilia.ResolverAsync(nombre, Ipv6Colgada, enCurso, plazo.Token);
            }

            // Act
            DireccionesPorFamilia[] colgadas = [await ResolverAsync("prod.ejemplo"), await ResolverAsync("prod.ejemplo"), await ResolverAsync("prod.ejemplo")];
            DireccionesPorFamilia otroNombre = await ResolverAsync("otro.ejemplo");
            int ipv6LanzadasColgada = Volatile.Read(ref ipv6Lanzadas);
            soltar.Set();
            await EsperasPrueba.EsperarHastaAsync(() => enCurso.Cantidad == 0);
            DireccionesPorFamilia tras = await ResolverAsync("prod.ejemplo");

            // Assert
            _ = colgadas.Should().OnlyContain(d => d.Ipv4 != null && d.Ipv4.Length == 1 && d.Ipv6 == null);
            _ = otroNombre.Ipv6.Should().BeNull();
            _ = ipv6LanzadasColgada.Should().Be(2, "una por nombre: los reintentos de prod.ejemplo esperan la que sigue colgada");
            _ = ipv4Lanzadas.Should().Be(5, "la familia que termina se pregunta en cada resolución");
            _ = tras.Ipv6.Should().Equal(IPAddress.Parse("fd00::5"));
            _ = ipv6Lanzadas.Should().Be(3);
        }

        // getaddrinfo de verdad, por familia: localhost tiene 127.0.0.1 (de /etc/hosts o del módulo de NSS de la máquina).
        [Fact]
        public async Task Getaddrinfo_LocalhostPorFamilia()
        {
            // Arrange
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(10));

            // Act
            DireccionesPorFamilia resultado = await ResolucionPorFamilia.ResolverAsync("localhost", plazo.Token);

            // Assert
            _ = resultado.Ipv4.Should().NotBeNull().And.Contain(IPAddress.Loopback);
            _ = resultado.Ipv4.Should().OnlyContain(d => d.AddressFamily == AddressFamily.InterNetwork);
            _ = (resultado.Ipv6 ?? []).Should().OnlyContain(d => d.AddressFamily == AddressFamily.InterNetworkV6);
        }

        [Fact]
        public async Task DireccionesEnHosts_FormatoDeEtcHosts()
        {
            // Arrange
            string ruta = Path.GetTempFileName();
            await File.WriteAllTextAsync(ruta, "127.0.0.1 localhost\n10.0.0.5\tprod  PROD.ejemplo # maquina protegida\n# 10.0.0.6 prod.ejemplo\nfd00::5 prod.ejemplo\n10.0.0.7 prod.ejemplo.com\n10.0.0.9 otro # prod.ejemplo\n10.0.0.8 prod.ejemplo.\n");

            try
            {
                // Act
                IPAddress[] direcciones = ResolucionPorFamilia.DireccionesEnHosts(ruta, "prod.ejemplo");
                IPAddress[] ninguna = ResolucionPorFamilia.DireccionesEnHosts(ruta, "otro.ejemplo");
                IPAddress[] sinFichero = ResolucionPorFamilia.DireccionesEnHosts(ruta + ".no-existe", "prod.ejemplo");

                // Assert
                _ = direcciones.Should().Equal(IPAddress.Parse("10.0.0.5"), IPAddress.Parse("fd00::5"));
                _ = ninguna.Should().BeEmpty();
                _ = sinFichero.Should().BeEmpty();
            }
            finally
            {
                File.Delete(ruta);
            }
        }

        // Solo cuentan las líneas sencillas e inequívocas del fichero hosts (más estricto que glibc, que usa algunas que no lo
        // son): la dirección al principio, sin sangría, como la acepta inet_pton (IPv4 con cuatro números decimales sin ceros
        // a la izquierda; IPv6 sin zona ni corchetes); campos separados por espacios o tabuladores; el nombre entero (sin punto
        // final) y sin mayúsculas solo en ASCII; '#' empieza un comentario; la línea solo ASCII y acabada en '\n' (o "\r\n").
        // Una línea que no cumple eso no da la tolerancia de /etc/hosts.
        [Theory]
        [InlineData("10.1 prod.ejemplo\n")]
        [InlineData("0x0a630007 prod.ejemplo\n")]
        [InlineData("010.099.000.007 prod.ejemplo\n")]
        [InlineData("010.0.0.5 prod.ejemplo\n")]
        [InlineData("10.0.0.05 prod.ejemplo\n")]
        [InlineData("10.99.0.256 prod.ejemplo\n")]
        [InlineData("10.99.0.7. prod.ejemplo\n")]
        [InlineData("10.99.0.7 prod.ejemplo.\n")]
        [InlineData("fe80::1%lo prod.ejemplo\n")]
        [InlineData("[fd00::5] prod.ejemplo\n")]
        [InlineData("fd00::5/64 prod.ejemplo\n")]
        [InlineData("::ffff:010.0.0.1 prod.ejemplo\n")]
        [InlineData("10.99.0.7 prodı.ejemplo\n")]
        [InlineData("10.99.0.7 otro\0 prod.ejemplo\n")]
        [InlineData("10.99.0.7 otro#prod.ejemplo\n")]
        [InlineData("10.99.0.7 Prod.Ejemplo")]
        [InlineData(" 10.99.0.7 prod.ejemplo\n")]
        [InlineData("\t10.99.0.7 prod.ejemplo\n")]
        [InlineData("10.99.0.7\vprod.ejemplo\n")]
        [InlineData("10.99.0.7\fprod.ejemplo\n")]
        [InlineData("10.99.0.7 otro\rprod.ejemplo\n")]
        [InlineData("10.99.0.7\r10.99.0.8 prod.ejemplo\n")]
        [InlineData("10.99.0.7 prod.ejemplo # máquina protegida\n")]
        [InlineData("10.99.0.7 prod.ejemplo\u00a0otro\n")]
        public void DireccionesEnHosts_LineaQueNoEsSencilla_NoCuenta(string linea)
        {
            // Arrange
            string ruta = Path.GetTempFileName();
            File.WriteAllText(ruta, "127.0.0.1 localhost\n" + linea);

            try
            {
                // Act
                IPAddress[] direcciones = ResolucionPorFamilia.DireccionesEnHosts(ruta, "prod.ejemplo");

                // Assert
                _ = direcciones.Should().BeEmpty();
            }
            finally
            {
                File.Delete(ruta);
            }
        }

        [Theory]
        [InlineData("10.99.0.7 prod.ejemplo\r\n", "10.99.0.7")]
        [InlineData("10.99.0.7\tprod.ejemplo\n", "10.99.0.7")]
        [InlineData("10.99.0.7 otro \t PROD.ejemplo   # comentario\n", "10.99.0.7")]
        [InlineData("0.0.0.0 prod.ejemplo\n", "0.0.0.0")]
        [InlineData("fd00:0:0::5 prod.ejemplo\n", "fd00::5")]
        [InlineData("::ffff:10.99.0.7 prod.ejemplo\n", "::ffff:10.99.0.7")]
        public void DireccionesEnHosts_LineaSencilla_Cuenta(string linea, string direccion)
        {
            // Arrange
            string ruta = Path.GetTempFileName();
            File.WriteAllText(ruta, "127.0.0.1 localhost\n" + linea + "10.99.0.8 prod.ejemplo.com # maquina de pruebas\n");

            try
            {
                // Act
                IPAddress[] direcciones = ResolucionPorFamilia.DireccionesEnHosts(ruta, "prod.ejemplo");

                // Assert
                _ = direcciones.Should().Equal(IPAddress.Parse(direccion));
            }
            finally
            {
                File.Delete(ruta);
            }
        }

        // Una sola línea que nombra la entrada y no es sencilla quita la tolerancia aunque otra línea sencilla la nombre: la
        // máquina podría usar también esa dirección (p. ej. una IPv6 en una línea con sangría) y native_ssh no la compararía.
        [Theory]
        [InlineData(" fd00::5 prod.ejemplo\n")]
        [InlineData("fd00::5 prod.ejemplo")]
        [InlineData("fd00::5 prod.ejemplo # máquina protegida\n")]
        [InlineData("fd00::5\vprod.ejemplo\n")]
        [InlineData("10.1 prod.ejemplo\n")]
        [InlineData("prod.ejemplo fd00::5\n")]
        public void DireccionesEnHosts_OtraLineaQueLaNombraYNoEsSencilla_SinTolerancia(string linea)
        {
            // Arrange
            string ruta = Path.GetTempFileName();
            File.WriteAllText(ruta, "10.0.0.5 prod.ejemplo\n" + linea);

            try
            {
                // Act
                IPAddress[] direcciones = ResolucionPorFamilia.DireccionesEnHosts(ruta, "prod.ejemplo");

                // Assert
                _ = direcciones.Should().BeEmpty();
            }
            finally
            {
                File.Delete(ruta);
            }
        }

        // El fichero se lee como bytes: si empieza por una marca de orden de bytes (UTF-8, UTF-16 o UTF-32) o tiene un NUL en
        // cualquier sitio, ninguna línea cuenta (glibc no lo lee como texto; File.ReadAllText quitaba la marca o lo
        // decodificaba). Tampoco la segunda línea, sencilla: la marca no solo estropea la línea en que está.
        [Theory]
        [InlineData("utf8-bom")]
        [InlineData("utf16le")]
        [InlineData("utf16be")]
        [InlineData("utf32le")]
        [InlineData("utf32be")]
        [InlineData("nul-en-otra-linea")]
        public void DireccionesEnHosts_FicheroConMarcaONul_NingunaLineaCuenta(string caso)
        {
            // Arrange
            const string Texto = "127.0.0.1 localhost\n10.0.0.5 prod.ejemplo\n";
            byte[] contenido = caso switch
            {
                "utf8-bom" => [0xEF, 0xBB, 0xBF, .. Encoding.ASCII.GetBytes(Texto)],
                "utf16le" => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(Texto)],
                "utf16be" => [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes(Texto)],
                "utf32le" => [.. Encoding.UTF32.GetPreamble(), .. Encoding.UTF32.GetBytes(Texto)],
                "utf32be" => [0x00, 0x00, 0xFE, 0xFF, .. new UTF32Encoding(true, false).GetBytes(Texto)],
                _ => Encoding.ASCII.GetBytes("127.0.0.1 local\0host\n" + Texto),
            };
            string ruta = Path.GetTempFileName();
            File.WriteAllBytes(ruta, contenido);

            try
            {
                // Act
                IPAddress[] direcciones = ResolucionPorFamilia.DireccionesEnHosts(ruta, "prod.ejemplo");

                // Assert
                _ = direcciones.Should().BeEmpty();
            }
            finally
            {
                File.Delete(ruta);
            }
        }

        [Fact]
        public void DireccionesEnHosts_LineaLarga()
        {
            // Arrange
            string ruta = Path.GetTempFileName();
            File.WriteAllText(ruta, "10.99.0.7 " + string.Join(' ', Enumerable.Range(0, 3000).Select(i => $"a{i}.x")) + " prod.ejemplo\n");

            try
            {
                // Act
                IPAddress[] direcciones = ResolucionPorFamilia.DireccionesEnHosts(ruta, "prod.ejemplo");

                // Assert
                _ = direcciones.Should().Equal(IPAddress.Parse("10.99.0.7"));
            }
            finally
            {
                File.Delete(ruta);
            }
        }
    }
}

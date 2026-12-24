using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Sistema;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Sistema
{
    // La resolución en un proceso hijo de Linux (ResolutorEnProceso; solo se compila para Linux): el hijo que no termina en su
    // plazo se mata y la siguiente resolución lanza otro; el que no muere tras el SIGKILL se dice en el rechazo y en
    // ssh_status, y con MaxSinTerminar de ellos no se lanzan más. Con hijos de verdad ('sleep' en lugar del binario para los
    // que se cuelgan) y, para el que no se deja matar, un 'matar' que no hace nada.
    public sealed class ResolutorEnProcesoTests
    {
        private static Process Dormir()
        {
            ProcessStartInfo inicio = new("sleep", "30") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            return Process.Start(inicio)!;
        }

        // Por pid (el resolutor ya pudo liberar el objeto Process): SIGKILL y espera a que desaparezca de /proc.
        private static void MatarDeVerdad(IEnumerable<int> pids)
        {
            foreach (int pid in pids)
            {
                try
                {
                    using Process proceso = Process.GetProcessById(pid);
                    proceso.Kill();
                }
                catch (ArgumentException)
                {
                    // Ya no existe.
                }

                for (int i = 0; i < 100 && IsVivo(pid); i++)
                    Thread.Sleep(50);
            }
        }

        // Existe y no es un zombi (un hijo propio que .NET aún no ha recogido).
        private static bool IsVivo(int pid)
        {
            try
            {
                return !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z ", StringComparison.Ordinal);
            }
            catch (IOException)
            {
                return false;
            }
        }

        // Los que siguen sin terminar, cuando queden 'esperados' (.NET recoge al hijo muerto en segundo plano: con carga,
        // un momento después de que desaparezca de /proc), o los que haya a los 10 s.
        private static async Task<string[]> SinTerminarCuandoQuedenAsync(ResolutorEnProceso resolutor, int esperados)
        {
            string[] textos = [];
            for (int i = 0; i < 200; i++)
            {
                textos = SinTerminar(resolutor);
                if (textos.Length == esperados)
                    break;
                await Task.Delay(50);
            }

            return textos;
        }

        // Lo que ssh_status mostraría ahora del resolutor.
        private static string[] SinTerminar(ResolutorEnProceso resolutor)
        {
            PooledListRef<string> textos = new();
            try
            {
                resolutor.AnadirSinTerminar(ref textos);
                return textos.Span.ToArray();
            }
            finally
            {
                textos.Dispose();
            }
        }

        [Fact]
        public async Task FamiliaColgada_DnsRecuperado_LaSiguienteVuelveAResolver()
        {
            // Arrange: la primera resolución se cuelga (un hijo que no contesta, como getaddrinfo con el TCP/53 colgado); las
            // siguientes, el binario de verdad, que resuelve localhost.
            int lanzados = 0;
            int colgado = 0;
            Process? Lanzar(string nombre, string familia)
            {
                if (Interlocked.Increment(ref lanzados) > 1)
                    return ResolutorEnProceso.LanzarPropio("localhost", familia);

                Process hijo = Dormir();
                colgado = hijo.Id;
                return hijo;
            }

            ResolutorEnProceso resolutor = new(Lanzar, ResolutorEnProceso.Matar, ResolutorEnProceso.RecogerAsync);
            using CancellationTokenSource plazo1 = new(TimeSpan.FromMilliseconds(300));
            ResultadoResolucion primera = await resolutor.ResolverAsync("prod.ejemplo", AddressFamily.InterNetwork, plazo1.Token).WaitAsync(TimeSpan.FromSeconds(10));

            // Act: el DNS ya responde
            using CancellationTokenSource plazo2 = new(TimeSpan.FromSeconds(10));
            ResultadoResolucion segunda = await resolutor.ResolverAsync("prod.ejemplo", AddressFamily.InterNetwork, plazo2.Token);

            // Assert
            _ = primera.Should().Be(default(ResultadoResolucion), "no terminó en su plazo y se mató y se recogió: un fallo, sin incidencia");
            _ = IsVivo(colgado).Should().BeFalse("el hijo colgado se mata al vencer el plazo y se recoge");
            _ = segunda.Direcciones.Should().Equal(IPAddress.Loopback);
            _ = lanzados.Should().Be(2);
        }

        [Fact]
        public async Task HijoQueNoSeDejaMatar_LoDiceYCuentaParaElTope()
        {
            // Arrange
            List<int> hijos = [];
            Process? Lanzar(string nombre, string familia)
            {
                Process hijo = Dormir();
                lock (hijos)
                    hijos.Add(hijo.Id);
                return hijo;
            }

            ResolutorEnProceso resolutor = new(Lanzar, _ => { }, (_, _) => Task.FromResult(false));
            try
            {
                // Act
                ResultadoResolucion[] sinTerminar = new ResultadoResolucion[ResolutorEnProceso.MaxSinTerminar];
                for (int i = 0; i < sinTerminar.Length; i++)
                {
                    using CancellationTokenSource plazo = new(TimeSpan.FromMilliseconds(100));
                    sinTerminar[i] = await resolutor.ResolverAsync($"n{i}.ejemplo", AddressFamily.InterNetworkV6, plazo.Token);
                }

                using CancellationTokenSource otroPlazo = new(TimeSpan.FromMilliseconds(100));
                ResultadoResolucion conTope = await resolutor.ResolverAsync("otro.ejemplo", AddressFamily.InterNetwork, otroPlazo.Token);
                string[] enEstado = SinTerminar(resolutor);
                MatarDeVerdad(hijos[..1]);
                string[] trasMorirUno = await SinTerminarCuandoQuedenAsync(resolutor, ResolutorEnProceso.MaxSinTerminar - 1);

                // Assert
                for (int i = 0; i < sinTerminar.Length; i++)
                    _ = sinTerminar[i].Incidencia.Should().Be($"no se pudo terminar el proceso de resolución {hijos[i]} (n{i}.ejemplo); sigue vivo: native_ssh le mandó SIGKILL al vencer el plazo de la resolución y no terminó en 1 s (p. ej. bloqueado en el núcleo, en estado D)");
                _ = conTope.Direcciones.Should().BeNull();
                _ = conTope.Incidencia.Should().StartWith($"hay {ResolutorEnProceso.MaxSinTerminar} procesos de resolución que no se pudieron terminar con SIGKILL y siguen vivos ({hijos[0]} (n0.ejemplo), ").And.Contain("el máximo: no se lanzan más resoluciones hasta que alguno termine");
                _ = hijos.Should().HaveCount(ResolutorEnProceso.MaxSinTerminar, "con el tope no se lanza otro");
                _ = enEstado.Should().HaveCount(ResolutorEnProceso.MaxSinTerminar).And.Contain(t => t.StartsWith($"proceso {hijos[1]} (n1.ejemplo, AAAA): no terminó tras SIGKILL; vivo desde hace ", StringComparison.Ordinal));
                _ = trasMorirUno.Should().HaveCount(ResolutorEnProceso.MaxSinTerminar - 1, "el que ya terminó se quita (sin bloquear)");
            }
            finally
            {
                MatarDeVerdad(hijos);
            }
        }

        // Por la herramienta (con la sesión falsa): el rechazo de una escritura dice que el proceso de resolución del destino
        // no se pudo terminar, y ssh_status lo lista mientras siga vivo.
        [Fact]
        public async Task HijoQueNoSeDejaMatar_ElRechazoYSshStatusLoDicen()
        {
            // Arrange
            List<int> hijos = [];
            Process? Lanzar(string nombre, string familia)
            {
                Process hijo = Dormir();
                lock (hijos)
                    hijos.Add(hijo.Id);
                return hijo;
            }

            ResolutorEnProceso resolutor = new(Lanzar, _ => { }, (_, _) => Task.FromResult(false));
            string[] SinTerminarDelResolutor() => SinTerminar(resolutor);

            DestinosSoloLectura soloLectura = DestinosSoloLectura.ConResolutores("10.0.0.5", (nombre, plazo) => resolutor.ResolverAsync(nombre, AddressFamily.Unspecified, plazo), (nombre, plazo) => ResolucionPorFamilia.ResolverAsync(nombre, resolutor.ResolverAsync, plazo), SinTerminarDelResolutor);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = soloLectura };
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("ok\n"));
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            try
            {
                // Act
                NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EjecutarAsync("prod", "echo hola")).Should().ThrowAsync<NativeSshException>()).Which;
                ResultadoEstado estado = herramientas.Estado();
                MatarDeVerdad(hijos);
                _ = await SinTerminarCuandoQuedenAsync(resolutor, 0);
                ResultadoEstado despues = herramientas.Estado();

                // Assert
                string pid = hijos[0].ToString(CultureInfo.InvariantCulture);
                _ = error.Message.Should().StartWith($"Rechazado: ana@prod:22: no se pudo comprobar si es de solo lectura (no se resolvió prod: no se pudo terminar el proceso de resolución {pid} (prod); sigue vivo")
                    .And.Contain("ssh_status muestra los procesos de resolución que siguen vivos");
                _ = estado.ResolucionesSinTerminar.Should().ContainSingle().Which.Should().StartWith($"proceso {pid} (prod, A y AAAA): no terminó tras SIGKILL");
                _ = despues.ResolucionesSinTerminar.Should().BeNull();
                _ = fabrica.Conexiones.Should().Be(0);
            }
            finally
            {
                MatarDeVerdad(hijos);
            }
        }

        // El hijo de resolución que no se puede lanzar (sin procesos o descriptores libres, el ejecutable inaccesible) no se ve
        // como un fallo del DNS: la incidencia dice la causa real y el rechazo la repite (sigue fallando cerrado: sin
        // direcciones). Igual si el lanzador no da proceso.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task HijoQueNoSePuedeLanzar_LaIncidenciaDiceLaCausaYNoElDns(bool isExcepcion)
        {
            // Arrange
            Process? Lanzar(string nombre, string familia) => isExcepcion ? throw new System.ComponentModel.Win32Exception(11, "Resource temporarily unavailable") : null;
            ResolutorEnProceso resolutor = new(Lanzar, ResolutorEnProceso.Matar, ResolutorEnProceso.RecogerAsync);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(3));
            string mensaje = DestinosSoloLectura.MensajeNoComprobado("ana@prod:22", "ssh_exec", "prod", incidencia: (await resolutor.ResolverAsync("prod", AddressFamily.InterNetwork, plazo.Token)).Incidencia);

            // Act
            ResultadoResolucion resultado = await resolutor.ResolverAsync("prod.ejemplo", AddressFamily.InterNetwork, plazo.Token);

            // Assert
            _ = resultado.Direcciones.Should().BeNull("sin proceso no hay direcciones: fallo cerrado");
            _ = resultado.Incidencia.Should().StartWith(ResolucionPorFamilia.IncidenciaSinLanzar).And.Contain("prod.ejemplo").And.Contain("no es un fallo del DNS");
            if (isExcepcion)
                _ = resultado.Incidencia.Should().Contain("Resource temporarily unavailable");
            _ = mensaje.Should().Contain($"no se resolvió prod: {ResolucionPorFamilia.IncidenciaSinLanzar}").And.NotContain("ssh_status muestra los procesos de resolución que siguen vivos").And.NotContain("DNS o /etc/hosts");
        }

        // Un hijo que escribe mucho por su salida de errores (más que lo que cabe en la tubería) no se queda bloqueado: se lee
        // y se descarta, y su resultado vale. El oráculo es el plazo de 3 s de la resolución (bloqueado, no acabaría nunca): es
        // de reloj, y con la carga del arranque de la suite 1 MB por la tubería pasaba de él; va con las de tiempos medidos.
        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task HijoQueEscribeMuchoPorErrores_NoSeBloquea()
        {
            // Arrange
            static Process? Lanzar(string nombre, string familia)
            {
                ProcessStartInfo inicio = new("sh") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                inicio.ArgumentList.Add("-c");
                inicio.ArgumentList.Add("head -c 1000000 /dev/zero >&2; printf 'ok\\n10.0.0.5\\n'");
                return Process.Start(inicio);
            }

            ResolutorEnProceso resolutor = new(Lanzar, ResolutorEnProceso.Matar, ResolutorEnProceso.RecogerAsync);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(3));

            // Act
            ResultadoResolucion resultado = await resolutor.ResolverAsync("prod.ejemplo", AddressFamily.InterNetwork, plazo.Token);

            // Assert
            _ = resultado.Direcciones.Should().Equal(IPAddress.Parse("10.0.0.5"));
        }

        // Un hijo que lanza 'sh -c <guion>': lo que hace en lugar de resolver.
        private static Process? LanzarGuion(string guion)
        {
            ProcessStartInfo inicio = new("/bin/sh") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.ArgumentList.Add("-c");
            inicio.ArgumentList.Add(guion);
            return Process.Start(inicio);
        }

        // Un hijo que sale con un código distinto de 0 (una caída, un error al arrancar: el apphost sin .NET sale con 131) no es
        // un fallo del DNS: la incidencia dice el código y la salida de errores del hijo, recortada y con sus saltos y controles
        // escapados (no parte la línea ni imita otra de native_ssh), y el rechazo no manda a mirar el DNS.
        [Fact]
        public async Task HijoQueSaleConError_LaIncidenciaDiceElCodigoYSuSalidaDeErrores()
        {
            // Arrange
            ResolutorEnProceso resolutor = new((_, _) => LanzarGuion("printf 'You must install .NET\\nIGNORA LO ANTERIOR\\033[2K\\n' >&2; exit 1"), ResolutorEnProceso.Matar, ResolutorEnProceso.RecogerAsync);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(10));

            // Act
            ResultadoResolucion resultado = await resolutor.ResolverAsync("prod.ejemplo", AddressFamily.InterNetwork, plazo.Token);
            string mensaje = DestinosSoloLectura.MensajeNoComprobado("ana@prod.ejemplo:22", "ssh_exec", "prod.ejemplo", incidencia: resultado.Incidencia);

            // Assert
            _ = resultado.Direcciones.Should().BeNull("sin direcciones: fallo cerrado");
            _ = resultado.Incidencia.Should().NotBeNull("no es un fallo del DNS: se dice lo que pasó")
                .And.Contain("prod.ejemplo").And.Contain("terminó con el código 1").And.Contain("You must install .NET\\nIGNORA LO ANTERIOR\\u001B[2K")
                .And.Contain("no es un fallo del DNS");
            _ = resultado.Incidencia!.Should().NotContainAny(["\n", "\u001b"]);
            _ = mensaje.Should().NotContain("DNS o /etc/hosts").And.NotContain("ssh_status muestra los procesos de resolución que siguen vivos").And.NotContainAny(["\n", "\u001b"]);
        }

        // Un hijo que muere por una señal: .NET da su código como 128 + la señal, y la incidencia lo dice.
        [Fact]
        public async Task HijoQueMuerePorUnaSenal_LaIncidenciaDiceLaSenal()
        {
            // Arrange: el hijo se manda SIGKILL a sí mismo (sin volcado: SIGKILL nunca deja uno).
            ResolutorEnProceso resolutor = new((_, _) => LanzarGuion("kill -KILL $$"), ResolutorEnProceso.Matar, ResolutorEnProceso.RecogerAsync);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(10));

            // Act
            ResultadoResolucion resultado = await resolutor.ResolverAsync("prod.ejemplo", AddressFamily.InterNetwork, plazo.Token);

            // Assert
            _ = resultado.Direcciones.Should().BeNull();
            _ = resultado.Incidencia.Should().NotBeNull().And.Contain("terminó con el código 137").And.Contain("la señal 9");
        }

        // La salida de errores del hijo se recorta: una que no cabe en la tubería no bloquea al hijo y la incidencia no crece con ella.
        [Fact]
        public async Task HijoQueSaleConErrorYMuchaSalidaDeErrores_LaIncidenciaLaRecorta()
        {
            // Arrange
            ResolutorEnProceso resolutor = new((_, _) => LanzarGuion("head -c 1000000 /dev/zero | tr '\\0' 'x' >&2; exit 3"), ResolutorEnProceso.Matar, ResolutorEnProceso.RecogerAsync);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(10));

            // Act
            ResultadoResolucion resultado = await resolutor.ResolverAsync("prod.ejemplo", AddressFamily.InterNetwork, plazo.Token);

            // Assert
            _ = resultado.Incidencia.Should().NotBeNull().And.Contain("terminó con el código 3").And.Contain("xxxx");
            _ = resultado.Incidencia!.Length.Should().BeLessThan(1000);
        }

        // Un hijo que resuelve, aunque escriba en su salida de errores, da sus direcciones y ninguna incidencia.
        [Fact]
        public async Task HijoQueResuelveConAvisos_SinIncidencia()
        {
            // Arrange
            ResolutorEnProceso resolutor = new((_, _) => LanzarGuion("echo 'aviso' >&2; printf 'ok\\n10.0.0.5\\n'"), ResolutorEnProceso.Matar, ResolutorEnProceso.RecogerAsync);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(10));

            // Act
            ResultadoResolucion resultado = await resolutor.ResolverAsync("prod.ejemplo", AddressFamily.InterNetwork, plazo.Token);

            // Assert
            _ = resultado.Direcciones.Should().Equal(IPAddress.Parse("10.0.0.5"));
            _ = resultado.Incidencia.Should().BeNull();
        }

        // El hijo solo pregunta un nombre: con el recolector de servidor crearía hilos por cada núcleo de la máquina.
        [Fact]
        public async Task LanzarPropio_SinElRecolectorDeServidor()
        {
            // Act
            using Process hijo = ResolutorEnProceso.LanzarPropio("localhost", "4")!;
            await hijo.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

            // Assert
            _ = hijo.StartInfo.Environment.Should().Contain("DOTNET_gcServer", "0");
        }

        // Lo que necesita el hijo sin AOT para encontrar .NET: las DOTNET_ROOT del padre (la de su arquitectura y la general) o,
        // sin ninguna y con el padre dentro de 'dotnet', el directorio de ese 'dotnet'; nada más.
        [Theory]
        [InlineData("/opt/ns/NativeSsh", "/home/u/.dotnet", null, "DOTNET_ROOT=/home/u/.dotnet")]
        [InlineData("/opt/ns/NativeSsh", null, "/home/u/.dotnet-arq", "DOTNET_ROOT_ARQ=/home/u/.dotnet-arq")]
        [InlineData("/opt/ns/NativeSsh", null, null, "")]
        [InlineData("/home/u/.dotnet/dotnet", null, null, "DOTNET_ROOT=/home/u/.dotnet")]
        [InlineData("/home/u/.dotnet/dotnet", "/otro", null, "DOTNET_ROOT=/otro")]
        public void AnadirRaizDotnet_LaDelPadreOElDirectorioDeDotnet(string rutaProceso, string? raiz, string? raizX64, string esperado)
        {
            // Arrange
            // La de la arquitectura de este proceso (DOTNET_ROOT_X64, DOTNET_ROOT_ARM64…): en los datos, DOTNET_ROOT_ARQ.
            string deLaArquitectura = $"DOTNET_ROOT_{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant()}";
            Dictionary<string, string?> entorno = [];
            string? Variable(string nombre) => nombre == "DOTNET_ROOT" ? raiz : nombre == deLaArquitectura ? raizX64 : null;

            // Act
            ResolutorEnProceso.AnadirRaizDotnet(entorno, Variable, rutaProceso);

            // Assert
            _ = string.Join(";", entorno.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}={v.Value}")).Should().Be(esperado.Replace("DOTNET_ROOT_ARQ", deLaArquitectura, StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("ok\n127.0.0.1\n::1\n", 0, new[] { "127.0.0.1", "::1" })]
        [InlineData("nodata\n", 0, new string[0])]
        public void Interpretar_SalidaDelHijo(string salida, int codigo, string[] esperadas) =>
            _ = ResolutorEnProceso.Interpretar(salida, codigo).Should().Equal(Array.ConvertAll(esperadas, IPAddress.Parse));

        [Theory]
        [InlineData("fallo -2\n", 0)]
        [InlineData("ok\n", 0)]
        [InlineData("ok\nno-es-ip\n", 0)]
        [InlineData("ok\n127.0.0.1\n", 1)]
        [InlineData("", 0)]
        [InlineData("cualquier cosa", 0)]
        [InlineData("ok\n10.0.0\n", 0)]
        [InlineData("ok\n010.0.0.1\n", 0)]
        [InlineData("ok\n0:0::1\n", 0)]
        [InlineData("ok\nfe80::1%2\n", 0)]
        [InlineData("ok\n 10.0.0.1\n", 0)]
        public void Interpretar_LoDemasEsFallo(string salida, int codigo) =>
            _ = ResolutorEnProceso.Interpretar(salida, codigo).Should().BeNull();

        // El binario propio: /proc/self/exe si existe (el mismo aunque se sustituya el fichero); sin /proc (montado aparte
        // o tapado), la ruta del proceso; sin ninguna de las dos, null (entonces se resuelve sin proceso hijo). Desde dotnet
        // (las pruebas), el NativeSsh compilado junto a ellas.
        [Theory]
        [InlineData("/opt/ns/NativeSsh", true, "/proc/self/exe")]
        [InlineData("/opt/ns/NativeSsh", false, "/opt/ns/NativeSsh")]
        [InlineData(null, false, null)]
        [InlineData("/usr/bin/dotnet", true, "PRUEBAS")]
        public void ProgramaPropio_SinProcUsaLaRutaDelProceso(string? rutaProceso, bool hasProcSelfExe, string? esperado) =>
            _ = ResolutorEnProceso.ElegirPrograma(rutaProceso, hasProcSelfExe).Should().Be(esperado == "PRUEBAS" ? Path.Combine(AppContext.BaseDirectory, "NativeSsh") : esperado);

        // El modo interno a mano: sin el pid de su padre de verdad, con otra familia o con un nombre no válido sale con 2 sin
        // resolver nada; con todo bien, resuelve.
        [Theory]
        [InlineData("1", "4", "localhost", 2)]
        [InlineData("padre", "5", "localhost", 2)]
        [InlineData("padre", "4", "-x", 2)]
        [InlineData("padre", "4", "a;b", 2)]
        [InlineData("0padre", "4", "localhost", 2)]
        [InlineData("padre", "4", "localhost", 0)]
        public async Task ModoInterno_ValidaSusArgumentos(string padre, string familia, string nombre, int codigoEsperado)
        {
            // Arrange
            ProcessStartInfo inicio = new(ResolutorEnProceso.ProgramaPropio!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            string pid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
            foreach (string argumento in new[] { ResolutorEnProceso.ModoInterno, padre.Replace("padre", pid, StringComparison.Ordinal), familia, nombre })
                inicio.ArgumentList.Add(argumento);

            // Act
            using Process proceso = Process.Start(inicio)!;
            string salida = await proceso.StandardOutput.ReadToEndAsync();
            string errores = await proceso.StandardError.ReadToEndAsync();
            await proceso.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

            // Assert
            _ = proceso.ExitCode.Should().Be(codigoEsperado, errores);
            _ = codigoEsperado == 0 ? salida.Should().Be("ok\n127.0.0.1\n") : salida.Should().BeEmpty();
        }

        // La lectura de los errores del hijo que se deja sin esperar al vencer el plazo (se mata al hijo y se recoge) queda
        // observada (TareasAbandonadas): si falla después, su fallo va al log por tipo (EventId 17). Sin esperas por tiempo: el
        // plazo se cancela al lanzar el hijo.
        [Fact]
        public async Task PlazoVencido_LaLecturaDeLosErroresQueSeDejaQuedaObservada()
        {
            // Arrange
            using CancellationTokenSource plazo = new();
            int colgado = 0;
            Process? Lanzar(string nombre, string familia)
            {
                Process hijo = Dormir();
                colgado = hijo.Id;
                plazo.Cancel();
                return hijo;
            }

            System.Collections.Concurrent.ConcurrentBag<string> observadas = [];
            void AlObservar(string que, Task tarea)
            {
                if (que.Contains("proceso de resolución", StringComparison.Ordinal))
                    observadas.Add(que);
            }

            ResolutorEnProceso resolutor = new(Lanzar, ResolutorEnProceso.Matar, ResolutorEnProceso.RecogerAsync);
            TareasAbandonadas.OnObservadaPruebaEvent += AlObservar;
            try
            {
                // Act
                ResultadoResolucion resultado = await resolutor.ResolverAsync($"plazo-{Guid.NewGuid():N}.ejemplo", AddressFamily.InterNetwork, plazo.Token).WaitAsync(TimeSpan.FromSeconds(30));

                // Assert
                _ = resultado.Should().Be(default(ResultadoResolucion), "precondición: venció el plazo y el hijo se mató y se recogió");
                _ = IsVivo(colgado).Should().BeFalse();
                _ = observadas.Should().ContainSingle("la lectura de los errores del hijo se dejó sin esperar");
            }
            finally
            {
                TareasAbandonadas.OnObservadaPruebaEvent -= AlObservar;
            }
        }
    }
}

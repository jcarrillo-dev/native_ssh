using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades.Falsos;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Ssh
{
    // CI4: los destinos se resuelven con 'ssh -G' sobre un fichero de configuración PROPIO de cada prueba (ssh -F), nunca
    // el ~/.ssh/config real del usuario ni /etc/ssh/ssh_config. Necesita el cliente de OpenSSH en la máquina.
    [SupportedOSPlatform("linux")]
    public sealed class ResolutorConfiguracionSshTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cfg_{Guid.NewGuid():N}")).FullName;
        private readonly LoggerPrueba _log = new();

        public void Dispose()
        {
            _log.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        // El Match exec de un proceso en segundo plano que escribe 'linea' en la salida de ssh en cuanto ssh termina. El orden
        // lo fijan los procesos, no un sleep: el Match exec no vuelve hasta que el proceso tiene abierta la salida de ssh (su
        // marca), y el proceso escribe en cuanto ssh ya no está (o es un zombi). Con 'sleep 0.2' tras abrirla, bajo carga el
        // proceso podía no abrir /proc/$PPID/fd/1 antes de que ssh saliera (no escribía nada) o escribir después de los 500 ms
        // que el resolutor espera la salida tras ssh (lo mataba antes), y ssh -G daba un destino bueno.
        private string EscritorTrasSsh(string linea)
        {
            string marca = Path.Combine(_directorio, $"abierta_{Guid.NewGuid():N}");
            return $"(exec 3>/proc/$PPID/fd/1; : > {marca}; while [ -e /proc/$PPID ] && ! grep -q '^[0-9]* ([^)]*) Z' /proc/$PPID/stat 2>/dev/null; do sleep 0.01; done; echo {linea} >&3) & n=0; until [ -e {marca} ] || [ $n -gt 1000 ]; do n=$((n+1)); sleep 0.01; done; true";
        }

        private string Configuracion(string contenido)
        {
            string ruta = Path.Combine(_directorio, $"config_{Guid.NewGuid():N}");
            File.WriteAllText(ruta, contenido);
            return ruta;
        }

        private ResolutorConfiguracionSsh Resolutor(string configuracion, bool isIdentidadesExplicitas = false, string binario = "ssh", TimeSpan? plazo = null) =>
            new(new OpcionesNativeSsh
            {
                UsuarioPorDefecto = Environment.UserName,
                ConfiguracionSsh = configuracion,
                IsRutasIdentidadExplicitas = isIdentidadesExplicitas,
                BinarioSsh = binario,
                TimeoutConfiguracionSsh = plazo ?? TimeSpan.FromSeconds(5)
            }, new LoggerDe<ResolutorConfiguracionSsh>(_log));

        private static DestinoSsh Resolver(ResolutorConfiguracionSsh resolutor, string texto)
        {
            _ = DestinoSsh.TryParse(texto, Environment.UserName, out DestinoSsh destino, out bool isUsuario, out bool isPuerto).Should().BeTrue();
            return resolutor.Resolver(destino, isUsuario, isPuerto);
        }

        [Fact]
        public void Alias_SeResuelveConHostNameUserPortEIdentityFile()
        {
            // Arrange
            string clave = Path.Combine(_directorio, "id_web");
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion($"Host web\n  HostName 127.0.0.1\n  User deploy\n  Port 2222\n  IdentityFile {clave}\n"));

            // Act
            DestinoSsh destino = Resolver(resolutor, "web");

            // Assert
            _ = destino.Clave.Should().Be("deploy@127.0.0.1:2222");
            _ = destino.Identidades.Should().Equal(clave);
        }

        [Fact]
        public void UsuarioYPuertoExplicitos_MandanSobreLaConfiguracion()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host web\n  HostName 127.0.0.1\n  User deploy\n  Port 2222\n"));

            // Act
            DestinoSsh destino = Resolver(resolutor, "otro@web:33");

            // Assert
            _ = destino.Clave.Should().Be("otro@127.0.0.1:33");
        }

        // El usuario explícito llega a ssh -G (-l): Match user y %r lo ven, como en ssh.
        [Fact]
        public void UsuarioExplicito_LoVeMatchUser()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Match user otro\n  Port 4444\nHost web\n  HostName 127.0.0.1\n"));

            // Act
            DestinoSsh conOtro = Resolver(resolutor, "otro@web");
            DestinoSsh sinOtro = Resolver(resolutor, "web");

            // Assert
            _ = conOtro.Puerto.Should().Be(4444);
            _ = sinOtro.Puerto.Should().Be(22);
        }

        // Un nombre que ssh -G sí leyó, con su HostName igual al nombre (no es un alias), queda marcado como leído: la pista
        // «si es un alias, no se pudo leer» no sale para él. Sin el programa ssh, el destino sigue sin marcar.
        [Fact]
        public void NombreLeidoConHostNameIgual_QuedaLeidoSinAlias()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host web\n  HostName web\n"));
            ResolutorConfiguracionSsh sinSsh = Resolutor(Configuracion("Host web\n  HostName 127.0.0.1\n"), binario: Path.Combine(_directorio, "no_existe_ssh"));

            // Act
            DestinoSsh conEntrada = Resolver(resolutor, "web");
            DestinoSsh sinEntrada = Resolver(resolutor, "otro.example");
            DestinoSsh sinPrograma = Resolver(sinSsh, "web");

            // Assert
            _ = conEntrada.Alias.Should().BeNull();
            _ = conEntrada.IsLeidoConConfiguracion.Should().BeTrue();
            _ = sinEntrada.IsLeidoConConfiguracion.Should().BeTrue();
            _ = sinPrograma.IsLeidoConConfiguracion.Should().BeFalse();
            _ = sinPrograma.Servidor.Should().Be("web");
        }

        // Host * y Match se aplican también a una IP o a un nombre que no es un alias.
        [Fact]
        public void DestinoQueNoEsAlias_TambienRecibeLaConfiguracionGeneral()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host 10.1.2.*\n  User admin\n  Port 2200\n"));

            // Act
            DestinoSsh destino = Resolver(resolutor, "10.1.2.3");

            // Assert
            _ = destino.Clave.Should().Be("admin@10.1.2.3:2200");
        }

        [Fact]
        public void Ipv6EntreCorchetes_SeResuelve()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host ::1\n  User seis\n"));

            // Act
            DestinoSsh destino = Resolver(resolutor, "[::1]:2022");

            // Assert
            _ = destino.Clave.Should().Be("seis@[::1]:2022");
        }

        // [ipv6] sin puerto no es un puerto explícito: no se pasa -p 22 y vale el Port de la configuración, como en ssh.
        [Fact]
        public void Ipv6EntreCorchetesSinPuerto_UsaElPortDeLaConfiguracion()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host ::1\n  User seis\n  Port 2222\n"));

            // Act
            DestinoSsh destino = Resolver(resolutor, "[::1]");

            // Assert
            _ = destino.Clave.Should().Be("seis@[::1]:2222");
        }

        // Sin IdentityFile en la configuración, ssh -G lista sus claves por defecto (~/.ssh/id_*): se reconocen y se dejan las
        // de native_ssh (las de NATIVE_SSH_DIRECTORIO_SSH), sin leer las del ~/.ssh real.
        [Fact]
        public void SinIdentityFile_UsaLasClavesDeNativeSsh()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host web\n  HostName 127.0.0.1\n"));

            // Act
            DestinoSsh destino = Resolver(resolutor, "web");

            // Assert
            _ = destino.Identidades.Should().BeNull();
        }

        // NATIVE_SSH_IDENTIDADES manda sobre los IdentityFile (precedencia explícita).
        [Fact]
        public void ConIdentidadesExplicitas_SeIgnoranLosIdentityFile()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion($"Host web\n  HostName 127.0.0.1\n  IdentityFile {_directorio}/id_web\n"), isIdentidadesExplicitas: true);

            // Act
            DestinoSsh destino = Resolver(resolutor, "web");

            // Assert
            _ = destino.Identidades.Should().BeNull();
        }

        [Fact]
        public void VariosIdentityFile_TodosEnOrdenYSinRepetir()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion($"Host web\n  HostName 127.0.0.1\n  IdentityFile {_directorio}/b\n  IdentityFile {_directorio}/a\nHost *\n  IdentityFile {_directorio}/b\n  IdentityFile {_directorio}/c\n"));

            // Act
            DestinoSsh destino = Resolver(resolutor, "web");

            // Assert
            _ = destino.Identidades.Should().Equal($"{_directorio}/b", $"{_directorio}/a", $"{_directorio}/c");
        }

        // ssh -G ya quita las líneas repetidas literalmente; las que solo coinciden tras expandirlas las quita native_ssh.
        [Fact]
        public void IdentityFileQueCoincidenTrasExpandir_SinRepetir()
        {
            // Arrange
            string casa = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host web\n  HostName 127.0.0.1\n  IdentityFile ~/clave_ns\n  IdentityFile %d/clave_ns\n"));

            // Act
            DestinoSsh destino = Resolver(resolutor, "web");

            // Assert
            _ = destino.Identidades.Should().Equal($"{casa}/clave_ns");
        }

        [Fact]
        public void IdentityFileConTildeYTokens_SeExpanden()
        {
            // Arrange
            string casa = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string usuario = Environment.UserName;
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host web\n  HostName 127.0.0.1\n  User deploy\n  Port 2222\n  IdentityFile ~/k_%h_%r_%p_%n_%u_%%\n  IdentityFile %d/d\n  IdentityFile ${HOME}/v\n"));

            // Act
            DestinoSsh destino = Resolver(resolutor, "web");

            // Assert
            _ = destino.Identidades.Should().Equal($"{casa}/k_127.0.0.1_deploy_2222_web_{usuario}_%", $"{casa}/d", $"{Environment.GetEnvironmentVariable("HOME")}/v");
        }

        [Theory]
        [InlineData("%C/x", "usa '%C'")]
        [InlineData("~root/x", "'~usuario'")]
        [InlineData("${NS_VARIABLE_QUE_NO_EXISTE_9F}/x", "${NS_VARIABLE_QUE_NO_EXISTE_9F}, que no está definida")]
        [InlineData("claves/id", "es una ruta relativa")]
        public void IdentityFileQueNoSeSabeExpandir_ErrorQueLoDice(string identityFile, string motivo)
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion($"Host web\n  HostName 127.0.0.1\n  IdentityFile {identityFile}\n"));

            // Act
            Action resolver = () => Resolver(resolutor, "web");

            // Assert
            _ = resolver.Should().Throw<NativeSshException>().Which.Message.Should().Contain($"El IdentityFile '{identityFile}'").And.Contain(motivo).And.Contain("NATIVE_SSH_IDENTIDADES");
        }

        [Theory]
        [InlineData("ProxyJump bastion", "ProxyJump")]
        [InlineData("ProxyCommand nc %h %p", "ProxyCommand")]
        public void ProxyJumpOProxyCommand_SeRechazan(string linea, string nombre)
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion($"Host web\n  HostName 10.0.0.5\n  {linea}\n"));

            // Act
            Action resolver = () => Resolver(resolutor, "web");

            // Assert
            _ = resolver.Should().Throw<NativeSshException>().Which.Message.Should().Contain($"usa {nombre}, que native_ssh no admite");
        }

        [Fact]
        public void ProxyJumpNone_NoSeRechaza()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host web\n  HostName 127.0.0.1\n  ProxyJump none\n"));

            // Act & Assert
            _ = Resolver(resolutor, "web").Servidor.Should().Be("127.0.0.1");
        }

        // El destino lo escribe el cliente: nada que ssh -G pudiera tomar por una opción o una URI llega a ejecutarse.
        [Theory]
        [InlineData("-oProxyCommand=touch")]
        [InlineData("[ssh://h]")]
        [InlineData("-l@web")]
        [InlineData("a/b")]
        [InlineData("web%x")]
        public void DestinoConOpcionesOUris_SeRechazaSinEjecutarSsh(string texto)
        {
            // Arrange: si se ejecutara ssh, el binario que no existe dejaría el destino tal cual en vez de lanzar.
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion(""), binario: Path.Combine(_directorio, "no-existe"));

            // Act
            Action resolver = () => Resolver(resolutor, texto);

            // Assert
            _ = resolver.Should().Throw<NativeSshException>().Which.Message.Should().Contain("no válido para leerlo con la configuración de ssh");
        }

        // Un usuario o un servidor con otras letras (ñ, acentos) no va a la orden de ssh: el error dice que solo admite las de la a a
        // la z y cómo entrar con ese usuario, y así se entra.
        [Theory]
        [InlineData("ñandu@web")]
        [InlineData("ana@peña")]
        public void DestinoConUnaLetraQueNoEsAscii_DiceQueLetrasAdmiteYComoUsarEseUsuario(string texto)
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host web\n  HostName 127.0.0.1\n  User ñandu\n"));

            // Act
            Action resolver = () => Resolver(resolutor, texto);
            DestinoSsh porElAlias = Resolver(resolutor, "web");

            // Assert
            _ = resolver.Should().Throw<NativeSshException>().Which.Message.Should().Be($"Destino '{texto}' no válido para leerlo con la configuración de ssh: el servidor solo admite letras de la a a la z (mayúsculas o minúsculas), números, '.', '_', '-' y ':' (sin empezar por '-'), y el usuario lo mismo con '@' en lugar de ':'. Para un usuario con otros caracteres, ponlo en el User de un alias de la configuración de ssh y usa el alias como destino.");
            _ = porElAlias.Clave.Should().Be("ñandu@127.0.0.1:22");
        }

        // Los caracteres que admite un destino que se lee con la configuración de ssh, uno a uno: los que dice el error con que se
        // rechaza otro (sus letras y sus números, y los que nombra entre comillas), ni uno menos ni uno más, en el servidor y en el
        // usuario, y el '-' en cualquier sitio menos el primero. Sin programa ssh, uno admitido deja el destino tal cual. Los de otros
        // alfabetos, con la función que los mira: por el resolutor, cada uno lanzaría un error y dejaría su línea en la traza.
        [Fact]
        public void Destino_CaracterACaracter_LosQueDiceSuError()
        {
            // Arrange
            string configuracion = Configuracion("");
            string error = Rechazo("a/b", "ana")!;
            _ = error.Should().MatchRegex(@"números, ('.', )*'.' y '.' \(sin empezar por '-'\), y el usuario lo mismo con '.' en lugar de '.'\.", "de esa frase salen los signos");
            char[] delServidor = [.. error.Split("números, ")[1].Split(" (sin")[0].Split('\'').Where(static (_, i) => i % 2 == 1).Select(static x => x[0])];
            string[] cambio = error.Split("lo mismo con ")[1].Split('\'');
            char[] delUsuario = [.. delServidor.Select(c => c == cambio[3][0] ? cambio[1][0] : c)];
            Func<string, bool, bool> isTextoValido = typeof(ResolutorConfiguracionSsh).GetMethod("IsTextoValido", BindingFlags.NonPublic | BindingFlags.Static)!.CreateDelegate<Func<string, bool, bool>>();
            List<string> distintos = [];

            // Act
            for (char c = '\u0001'; c <= '\u017f'; c++)
            {
                Mirar(c, "el servidor", delServidor, texto => Rechazo(texto, "ana"));
                Mirar(c, "el usuario", delUsuario, texto => Rechazo("web", texto));
            }

            string[] deOtrosAlfabetos = [.. Enumerable.Range('\u0180', char.MaxValue + 1 - '\u0180')
                .Where(codigo => isTextoValido($"a{(char)codigo}b", true) || isTextoValido($"a{(char)codigo}b", false)).Select(static codigo => $"U+{codigo:X4}")];

            // Assert
            _ = delServidor.Should().HaveCount(4, error);
            _ = distintos.Should().BeEmpty(error);
            _ = deOtrosAlfabetos.Should().BeEmpty(error);

            void Mirar(char c, string sitio, char[] signos, Func<string, string?> rechazo)
            {
                bool isDicho = char.IsAsciiLetterOrDigit(c) || signos.Contains(c);
                bool isAdmitido = rechazo($"a{c}b") is null;
                bool isAdmitidoElPrimero = rechazo($"{c}b") is null;
                if (isAdmitido != isDicho || isAdmitidoElPrimero != (isDicho && c != '-'))
                    distintos.Add($"U+{(int)c:X4} en {sitio}: dicho={isDicho}, admitido={isAdmitido}, el primero={isAdmitidoElPrimero}");
            }

            // El error con que se rechaza el destino, o null si se admite. Un resolutor nuevo cada vez: el que no encuentra ssh ya no
            // mira nada.
            string? Rechazo(string servidor, string usuario)
            {
                DestinoSsh destino = DestinoSsh.Resuelto(usuario, servidor, DestinoSsh.PuertoPorDefecto, null, null);
                try
                {
                    _ = Resolutor(configuracion, binario: Path.Combine(_directorio, "no-existe")).Resolver(destino, isUsuarioExplicito: true, isPuertoExplicito: false).Should().Be(destino);
                    return null;
                }
                catch (NativeSshException ex)
                {
                    return ex.Message;
                }
            }
        }

        // Plazo: un Match exec que se cuelga no bloquea la llamada, y ssh y lo que lanzó mueren. Cuánto tarda lo fija su gemelo
        // de la categoría Tiempos.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task SshQueNoTermina_ErrorTrasElPlazoYSinProcesosColgados()
        {
            // Arrange
            string marca = $"37.{Random.Shared.Next(100000, 999999)}";
            using ProcesosAnotados anotados = new();
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion($"Match exec \"sh -c '{anotados.ScriptSh($"sleep {marca}")}'\"\n  Port 9\n"), plazo: TimeSpan.FromSeconds(1));

            // Act
            Action resolver = () => Resolver(resolutor, "web");

            // Assert
            _ = resolver.Should().Throw<NativeSshException>().Which.Message.Should().Contain("no terminó en 1 s");
            await EsperasPruebaSinProceso(anotados, $"sleep {marca}");
        }

        // El mismo caso con el reloj como oráculo: la llamada vuelve poco después del plazo de 1 s. El límite de 4 s es de reloj
        // y la carga del arranque de la suite lo movía (4,56 s): va con las de tiempos medidos.
        [Trait("Categoria", "Tiempos")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task SshQueNoTermina_VuelvePocoDespuesDelPlazo()
        {
            // Arrange
            string marca = $"36.{Random.Shared.Next(100000, 999999)}";
            using ProcesosAnotados anotados = new();
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion($"Match exec \"sh -c '{anotados.ScriptSh($"sleep {marca}")}'\"\n  Port 9\n"), plazo: TimeSpan.FromSeconds(1));
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            Exception? error = Record.Exception(() => Resolver(resolutor, "web"));
            TimeSpan tardado = reloj.Elapsed;

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            _ = tardado.Should().BeLessThan(TimeSpan.FromSeconds(4));
            await EsperasPruebaSinProceso(anotados, $"sleep {marca}");
        }

        // Un Match exec que deja un proceso en segundo plano con la salida de ssh abierta: ssh termina al momento con toda su
        // salida, así que el destino se resuelve (sin decir que ssh no terminó), y lo que dejó en segundo plano muere (ssh va
        // en su propio grupo de procesos). La espera tiene tope para que una lectura sin plazo falle en vez de colgarse.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task MatchExecQueDejaUnProcesoEnSegundoPlano_SeResuelveYNoQuedanHuerfanos()
        {
            // Arrange
            string marca = $"39.{Random.Shared.Next(100000, 999999)}";
            using ProcesosAnotados anotados = new();
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion($"Match originalhost fondo exec \"(sh -c '{anotados.ScriptSh($"sleep {marca}")}' &) ; true\"\n  Port 9\n"));

            // Act
            DestinoSsh destino = await Task.Run(() => Resolver(resolutor, "fondo")).WaitAsync(TimeSpan.FromSeconds(20));

            // Assert
            _ = destino.Puerto.Should().Be(9);
            await EsperasPruebaSinProceso(anotados, $"sleep {marca}");
        }

        // El mismo caso con el reloj como oráculo: la llamada no espera a lo que quedó en segundo plano. El límite de 4 s es de
        // reloj y la carga del arranque de la suite lo movía (4,019 s): va con las de tiempos medidos.
        [Trait("Categoria", "Tiempos")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task MatchExecQueDejaUnProcesoEnSegundoPlano_VuelveSinEsperarlo()
        {
            // Arrange
            string marca = $"41.{Random.Shared.Next(100000, 999999)}";
            using ProcesosAnotados anotados = new();
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion($"Match originalhost fondo exec \"(sh -c '{anotados.ScriptSh($"sleep {marca}")}' &) ; true\"\n  Port 9\n"));
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            DestinoSsh destino = await Task.Run(() => Resolver(resolutor, "fondo")).WaitAsync(TimeSpan.FromSeconds(20));
            TimeSpan tardado = reloj.Elapsed;

            // Assert
            _ = destino.Puerto.Should().Be(9);
            _ = tardado.Should().BeLessThan(TimeSpan.FromSeconds(4));
            await EsperasPruebaSinProceso(anotados, $"sleep {marca}");
        }

        // Un Match exec que deja en segundo plano algo que escribe en la salida de ssh después de que ssh termine (un segundo
        // 'hostname', 'user' o 'port'): ssh -G escribe cada opción una sola vez, así que una repetida no es suya y el destino
        // no se resuelve con ella; da un error que lo dice y no se conecta.
        [Theory]
        [InlineData("hostname 10.99.99.98", "hostname")]
        [InlineData("user intruso", "user")]
        [InlineData("port 2299", "port")]
        [Trait("Categoria", "SoloLinux")]
        public void MatchExecQueEscribeEnLaSalidaDeSshTrasTerminar_NoCambiaElDestino(string linea, string opcion)
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion(
                "Host tarde\n  HostName 127.0.0.1\n  User deploy\n  Port 2222\n" +
                $"Match originalhost tarde exec \"{EscritorTrasSsh(linea)}\"\n  IdentityFile /nada\n"));

            // Act
            Action resolver = () => Resolver(resolutor, "tarde");

            // Assert
            _ = resolver.Should().Throw<NativeSshException>().Which.Message.Should().Contain($"'{opcion}' más de una vez").And.Contain("no se ha conectado");
        }

        // El mismo caso al resolver el HostName de una entrada de solo lectura (NATIVE_SSH_SOLO_LECTURA o ssh_set_readonly):
        // el error nombra la entrada sin atribuirlo a la variable.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void HostNameDeEntrada_ConHostNameRepetido_ErrorDelModoSoloLectura()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion(
                "Host tarde\n  HostName 127.0.0.1\n" +
                $"Match originalhost tarde exec \"{EscritorTrasSsh("hostname 10.99.99.98")}\"\n  IdentityFile /nada\n"));

            // Act
            Func<string?> resolver = () => resolutor.HostNameDeEntrada(null, "tarde", null);

            // Assert
            _ = resolver.Should().Throw<NativeSshException>().Which.Message.Should().Be("'ssh -G' no devolvió un único HostName de 'tarde' (para el modo solo lectura).");
        }

        // Si lo que dejó en segundo plano salió del grupo (su propio setsid) y retiene la salida, el error dice que ssh sí
        // terminó y qué la retiene, no que no terminó.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task MatchExecQueSaleDelGrupoYRetieneLaSalida_ErrorQueDiceQueSshTermino()
        {
            // Arrange
            string marca = $"40.{Random.Shared.Next(100000, 999999)}";
            using ProcesosAnotados anotados = new();
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion($"Match originalhost fondo exec \"(setsid sh -c '{anotados.ScriptSh($"sleep {marca}")}' &) ; true\"\n  Port 9\n"));

            // Act
            Func<Task> resolver = () => Task.Run(() => Resolver(resolutor, "fondo")).WaitAsync(TimeSpan.FromSeconds(20));

            // Assert
            try
            {
                _ = (await resolver.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("'ssh -G' terminó").And.Contain("mantiene abierta su salida").And.NotContain("no terminó");
            }
            finally
            {
                anotados.Matar();
            }
        }

        // Las lecturas de la salida y de los errores de 'ssh -G' que se dejan sin terminar (lo que lanzó un Match exec retiene
        // la salida más allá de la espera) quedan observadas (TareasAbandonadas): si fallan después, su fallo va al log por tipo
        // (EventId 17) y no queda como una excepción de tarea sin observar. Antes se dejaban sin más.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task MatchExecQueRetieneLaSalida_LasLecturasAbandonadasQuedanObservadas()
        {
            // Arrange
            string marca = $"40.{Random.Shared.Next(100000, 999999)}";
            using ProcesosAnotados anotados = new();
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion($"Match originalhost fondo exec \"(setsid sh -c '{anotados.ScriptSh($"sleep {marca}")}' &) ; true\"\n  Port 9\n"));
            System.Collections.Concurrent.ConcurrentBag<string> observadas = [];
            void AlObservar(string que, Task tarea)
            {
                if (que.Contains("ssh -G", StringComparison.Ordinal))
                    observadas.Add(que);
            }

            TareasAbandonadas.OnObservadaPruebaEvent += AlObservar;
            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => Task.Run(() => Resolver(resolutor, "fondo")).WaitAsync(TimeSpan.FromSeconds(20)));

                // Assert
                _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("mantiene abierta su salida");
                _ = observadas.Should().HaveCount(2, "la lectura de la salida y la de los errores se dejan sin terminar");
            }
            finally
            {
                TareasAbandonadas.OnObservadaPruebaEvent -= AlObservar;
                anotados.Matar();
            }
        }

        // El plazo por defecto es de 5 s: un Match exec colgado no retiene la llamada más que eso.
        [Trait("Categoria", "Tiempos")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task PlazoPorDefecto_CincoSegundos()
        {
            // Arrange
            string marca = $"38.{Random.Shared.Next(100000, 999999)}";
            using ProcesosAnotados anotados = new();
            ResolutorConfiguracionSsh resolutor = new(new OpcionesNativeSsh { ConfiguracionSsh = Configuracion($"Match exec \"sh -c '{anotados.ScriptSh($"sleep {marca}")}'\"\n  Port 9\n") }, NullLogger<ResolutorConfiguracionSsh>.Instance);
            _ = DestinoSsh.TryParse("web", "ana", out DestinoSsh destino);
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            Task<DestinoSsh> resolucion = Task.Run(() => resolutor.Resolver(destino, false, false));
            Func<Task> esperar = () => resolucion.WaitAsync(TimeSpan.FromSeconds(20));

            // Assert
            _ = (await esperar.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("no terminó en 5 s");
            _ = reloj.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(4.5)).And.BeLessThan(TimeSpan.FromSeconds(9));
            await EsperasPruebaSinProceso(anotados, $"sleep {marca}");
        }

        // El 'sleep' que anotó el propio Match exec (su pid es el del 'sh -c', que se sustituye por él) ya no vive.
        private static async Task EsperasPruebaSinProceso(ProcesosAnotados anotados, string orden)
        {
            for (int i = 0; i < 50 && anotados.Vivos(o => o == orden).Length > 0; i++)
                await Task.Delay(100);
            _ = anotados.Vivos(o => o == orden).Should().BeEmpty();
        }

        [Fact]
        public void ConfiguracionConErrores_ErrorConElMotivoDeSsh()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host *\n  OpcionInventada si\n"));

            // Act
            Action resolver = () => Resolver(resolutor, "web");

            // Assert
            _ = resolver.Should().Throw<NativeSshException>().Which.Message.Should().Contain("'ssh -G' no pudo leer la configuración de ssh de 'web' (código 255)").And.Contain("Bad configuration option");
        }

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void ErrorDeSshLargo_ConUnEmojiEnElCorte_NoLoParte()
        {
            // Arrange: un 'ssh' que falla con un error de más de 400 caracteres, que se cita hasta el 400 con '…'; el 400 es la
            // segunda mitad del emoji.
            string falso = Path.Combine(_directorio, "ssh_falso");
            File.WriteAllText(falso, "#!/bin/sh\nprintf '%s' '" + new string('a', 399) + "😀zz' >&2\nexit 255\n");
            ArchivoEjecutable.Reinstalar(falso, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host web\n  HostName 127.0.0.1\n"), binario: falso);

            // Act
            Action resolver = () => Resolver(resolutor, "web");

            // Assert
            string mensaje = resolver.Should().Throw<NativeSshException>().Which.Message;
            _ = mensaje.Should().Contain("(código 255)").And.EndWith("…");
            _ = char.IsHighSurrogate(mensaje[^2]).Should().BeFalse("el corte no deja la primera mitad del emoji delante de '…'");
        }

        [Fact]
        public void FicheroDeConfiguracionQueNoExiste_Error()
        {
            // Arrange
            string ruta = Path.Combine(_directorio, "no-existe");
            ResolutorConfiguracionSsh resolutor = Resolutor(ruta);

            // Act
            Action resolver = () => Resolver(resolutor, "web");

            // Assert: con la ruta del fichero (el ssh.exe de OpenSSH para Windows la escribe con cada barra invertida doblada).
            string mensaje = resolver.Should().Throw<NativeSshException>().Which.Message;
            _ = mensaje.Should().Contain("no pudo leer");
            _ = mensaje.Should().ContainAny(ruta, ruta.Replace(@"\", @"\\", StringComparison.Ordinal));
        }

        // Sin el programa ssh, el destino se usa tal cual (lo de antes) y un aviso en el log, una sola vez.
        [Fact]
        public void SinProgramaSsh_DestinoTalCualYUnSoloAviso()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor(Configuracion("Host web\n  HostName 127.0.0.1\n"), binario: Path.Combine(_directorio, "ssh-que-no-existe"));

            // Act
            DestinoSsh primero = Resolver(resolutor, "web");
            DestinoSsh segundo = Resolver(resolutor, "ana@web:2222");

            // Assert
            _ = primero.Clave.Should().Be($"{Environment.UserName}@web:22");
            _ = segundo.Clave.Should().Be("ana@web:2222");
            _ = _log.Entradas.Where(e => e.Nivel == LogLevel.Warning).Should().ContainSingle().Which.Mensaje.Should().Contain("ssh-que-no-existe");
        }

        [Theory]
        [InlineData("none", false, null)]
        [InlineData("/ruta/config", false, "/ruta/config")]
        [InlineData(null, false, "")]
        [InlineData("", false, "")]
        [InlineData(null, true, "DIRECTORIO")]
        public void ElegirConfiguracionSsh_SegunLasVariables(string? variable, bool isConDirectorio, string? esperado)
        {
            // Arrange
            File.WriteAllText(Path.Combine(_directorio, "config"), "");

            // Act
            string? elegida = OpcionesNativeSsh.ElegirConfiguracionSsh(variable, isConDirectorio ? _directorio : null);

            // Assert
            // El fichero config del directorio, con el separador del sistema (barra invertida en Windows).
            _ = elegida.Should().Be(esperado?.Replace("DIRECTORIO", Path.Combine(_directorio, "config"), StringComparison.Ordinal));
        }

        // Con NATIVE_SSH_DIRECTORIO_SSH y sin config en él, no se usa ninguna configuración (nunca el ~/.ssh/config real).
        [Fact]
        public void ElegirConfiguracionSsh_DirectorioSinConfig_Ninguna() =>
            OpcionesNativeSsh.ElegirConfiguracionSsh(null, _directorio).Should().BeNull();

        // Un config que está y no se puede leer no es lo mismo que no tener ninguno: con su ruta, lo dice ssh (un enlace roto) o la
        // comprobación de solo lectura (un directorio, que ssh lee como vacío).
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ElegirConfiguracionSsh_ConfigQueNoSePuedeLeer_SuRuta(bool isEnlaceRoto)
        {
            // Arrange
            string config = Path.Combine(_directorio, "config");
            _ = isEnlaceRoto ? File.CreateSymbolicLink(config, "no-esta") : Directory.CreateDirectory(config);

            // Act
            string? elegida = OpcionesNativeSsh.ElegirConfiguracionSsh(null, _directorio);

            // Assert
            _ = elegida.Should().Be(config);
        }
    }

    // ssh hereda el entorno sin los secretos de native_ssh (un Match exec los vería). Cambia variables del proceso: sin
    // paralelismo con otras pruebas.
    [CollectionDefinition(Nombre, DisableParallelization = true)]
    public sealed class ColeccionEntornoProceso
    {
        public const string Nombre = "entorno del proceso";
    }

    [Collection(ColeccionEntornoProceso.Nombre)]
    [SupportedOSPlatform("linux")]
    public sealed class ResolutorConfiguracionSshEntornoTests : IDisposable
    {
        private static readonly string[] Variables = ["NATIVE_SSH_PASSWORD", "NATIVE_SSH_PASSPHRASE", "NATIVE_SSH_TOKEN_HTTP"];
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cfg_env_{Guid.NewGuid():N}")).FullName;
        private readonly Dictionary<string, string?> _anteriores = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);

        public void Dispose()
        {
            foreach ((string variable, string? valor) in _anteriores)
                Environment.SetEnvironmentVariable(variable, valor);
            Directory.Delete(_directorio, recursive: true);
        }

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void MatchExec_NoVeLosSecretosDeNativeSsh()
        {
            // Arrange
            string volcado = Path.Combine(_directorio, "entorno");
            string configuracion = Path.Combine(_directorio, "config");
            File.WriteAllText(configuracion, $"Match exec \"env > {volcado}\"\n  Port 9\n");
            foreach (string variable in Variables)
                Environment.SetEnvironmentVariable(variable, "Canario-secreto-entorno");
            ResolutorConfiguracionSsh resolutor = new(new OpcionesNativeSsh { ConfiguracionSsh = configuracion }, NullLogger<ResolutorConfiguracionSsh>.Instance);
            _ = DestinoSsh.TryParse("web", "ana", out DestinoSsh destino);

            // Act
            DestinoSsh resuelto = resolutor.Resolver(destino, false, false);

            // Assert
            _ = resuelto.Puerto.Should().Be(9);
            string entorno = File.ReadAllText(volcado);
            _ = entorno.Should().Contain("PATH=").And.NotContain("Canario-secreto-entorno");
        }

        // ${VAR} de un IdentityFile no expande los secretos de native_ssh (ssh tampoco los tiene en su entorno): se tratan
        // como no definidas y su valor no llega ni al error ni a las rutas (que van a los mensajes de credenciales y al log).
        [Theory]
        [InlineData("NATIVE_SSH_PASSPHRASE", "${{{0}}}")]
        [InlineData("NATIVE_SSH_PASSPHRASE", "/nada/${{{0}}}")]
        [InlineData("NATIVE_SSH_PASSWORD", "/nada/${{{0}}}")]
        [InlineData("NATIVE_SSH_TOKEN_HTTP", "~/${{{0}}}/id")]
        public void IdentityFileConUnaVariableSecreta_ComoNoDefinidaYSinSuValor(string variable, string formato)
        {
            // Arrange
            const string Canario = "Canario-secreto-identityfile";
            string identityFile = string.Format(System.Globalization.CultureInfo.InvariantCulture, formato, variable);
            string configuracion = Path.Combine(_directorio, "config");
            File.WriteAllText(configuracion, $"Host web\n  HostName 127.0.0.1\n  IdentityFile {identityFile}\n");
            Environment.SetEnvironmentVariable(variable, Canario);
            using LoggerPrueba log = new();
            ResolutorConfiguracionSsh resolutor = new(new OpcionesNativeSsh { ConfiguracionSsh = configuracion }, new LoggerDe<ResolutorConfiguracionSsh>(log));
            _ = DestinoSsh.TryParse("web", "ana", out DestinoSsh destino);

            // Act
            Action resolver = () => resolutor.Resolver(destino, false, false);

            // Assert
            _ = resolver.Should().Throw<NativeSshException>().Which.Message.Should().Contain($"${{{variable}}}, que no está definida").And.NotContain(Canario);
            _ = log.Entradas.Should().NotContain(e => e.Mensaje.Contains(Canario, StringComparison.Ordinal));
        }
    }

    // Ocupa el grupo de hilos del proceso entero: sin paralelismo con otras pruebas.
    [CollectionDefinition(Nombre, DisableParallelization = true)]
    public sealed class ColeccionGrupoDeHilos
    {
        public const string Nombre = "grupo de hilos ocupado";
    }

    // Con el grupo de hilos ocupado (muchas llamadas a la vez en una máquina cargada), 'ssh -G' termina enseguida y su salida
    // se lee igual: la lectura no espera turno en el grupo. Antes, la lectura de un ssh ya terminado esperaba más que el plazo
    // de lectura y la resolución fallaba con «no se pudo leer entera» (en Linux y en Windows con esta prueba; en la suite de
    // Windows, sin ocupar el grupo a propósito). Con el ssh del sistema, en los dos.
    [Collection(ColeccionGrupoDeHilos.Nombre)]
    public sealed class ResolutorConfiguracionSshGrupoDeHilosTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cfg_hilos_{Guid.NewGuid():N}")).FullName;
        private readonly LoggerPrueba _log = new();

        public void Dispose()
        {
            _log.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        [Fact]
        public void GrupoDeHilosOcupado_LeeLaConfiguracion()
        {
            // Act
            (Exception? error, string? clave, TimeSpan _) = ResolverConElGrupoOcupado();

            // Assert
            _ = error.Should().BeNull();
            _ = clave.Should().Be("deploy@127.0.0.1:2222");
        }

        // El mismo caso con el reloj como oráculo: el límite de 2 s es de reloj y la carga de la suite puede moverlo, así que va
        // con las de tiempos medidos.
        [Trait("Categoria", "Tiempos")]
        [Fact]
        public void GrupoDeHilosOcupado_LeeLaConfiguracionATiempo()
        {
            // Act
            (Exception? error, string? clave, TimeSpan tardado) = ResolverConElGrupoOcupado();

            // Assert
            _ = error.Should().BeNull();
            _ = clave.Should().Be("deploy@127.0.0.1:2222");
            _ = tardado.Should().BeLessThan(TimeSpan.FromSeconds(2));
        }

        // Resuelve 'web' con el grupo de hilos ocupado (más trabajos bloqueados que hilos tiene); el error, si lo hubo, para el
        // Assert (que lo muestra entero), y lo que tardó.
        private (Exception? Error, string? Clave, TimeSpan Tardado) ResolverConElGrupoOcupado()
        {
            string configuracion = Path.Combine(_directorio, "config");
            File.WriteAllText(configuracion, "Host web\n  HostName 127.0.0.1\n  User deploy\n  Port 2222\n");
            ResolutorConfiguracionSsh resolutor = new(new OpcionesNativeSsh
            {
                UsuarioPorDefecto = Environment.UserName,
                ConfiguracionSsh = configuracion,
                BinarioSsh = "ssh",
                TimeoutConfiguracionSsh = TimeSpan.FromSeconds(5)
            }, new LoggerDe<ResolutorConfiguracionSsh>(_log));
            _ = DestinoSsh.TryParse("web", Environment.UserName, out DestinoSsh destino, out bool isUsuario, out bool isPuerto).Should().BeTrue();
            // Sin Dispose: los trabajos que el grupo aún no haya empezado esperan en él después de la prueba (ya liberado).
            ManualResetEventSlim liberar = new();
            // Más trabajos bloqueados que hilos tiene el grupo, con cola de sobra para que los que añada al verse sin hilos
            // (unos pocos por segundo) no lleguen a lo que se encole detrás durante la prueba.
            int bloqueos = ThreadPool.ThreadCount + 512;
            for (int i = 0; i < bloqueos; i++)
                _ = ThreadPool.UnsafeQueueUserWorkItem(static evento => evento.Wait(), liberar, preferLocal: false);
            Stopwatch reloj = Stopwatch.StartNew();
            string? clave = null;
            Exception? error = null;
            try
            {
                clave = resolutor.Resolver(destino, isUsuario, isPuerto).Clave;
            }
            catch (NativeSshException ex)
            {
                // Se guarda para el Assert (que lo muestra entero si falla), después de soltar los hilos bloqueados.
                error = ex;
            }
            finally
            {
                liberar.Set();
            }

            return (error, clave, reloj.Elapsed);
        }
    }
}

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Conexion
{
    // La negociación de la clave del host contra sshd propios sin privilegios y sin ningún método de autenticación que puedan
    // aceptar: si la clave del host se acepta, lo siguiente es «Autenticación rechazada». native_ssh ofrece solo los nombres
    // exactos de las claves de known_hosts (con la curva) y nunca un certificado de host (*-cert-v01@openssh.com), así que con
    // una clave plana guardada conecta por ella aunque el servidor tenga además un certificado (de una CA cualquiera,
    // caducado o con una extensión repetida), y lo que no está guardado o no coincide sigue sin conectar, con el texto de
    // siempre. Ningún caso conecta sin comprobar la clave ni acepta otra.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed partial class NegociacionClaveHostIntegracionTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_m11_{Guid.NewGuid():N}")).FullName;
        private Process? _sshd;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_sshd is not null)
            {
                if (!_sshd.HasExited)
                    _sshd.Kill();
                await _sshd.WaitForExitAsync();
                _sshd.Dispose();
            }

            Directory.Delete(_directorio, recursive: true);
        }

        private string Clave(string nombre, string tipo, int? bits = null)
        {
            string ruta = Path.Combine(_directorio, nombre);
            if (!File.Exists(ruta))
                _ = BashLocal.Ejecutar($"ssh-keygen -q -t {tipo} -N '' -f '{ruta}'{(bits is { } b ? $" -b {b}" : string.Empty)}");
            return ruta;
        }

        private static string Publica(string ruta) => string.Join(' ', File.ReadAllText(ruta + ".pub").Split(' ', StringSplitOptions.RemoveEmptyEntries)[..2]);

        // El certificado de host de 'clave' firmado por 'ca', copiado con su propio nombre.
        private string Certificar(string clave, string ca, string nombre, string extra = "")
        {
            _ = BashLocal.Ejecutar($"ssh-keygen -q -s '{ca}' -I '{nombre}' -h -n 127.0.0.1 {extra} '{clave}.pub'");
            string destino = Path.Combine(_directorio, $"{nombre}-cert.pub");
            File.Copy(clave + "-cert.pub", destino, overwrite: true);
            return destino;
        }

        // Once casos (de A a K): qué claves y certificados tiene el servidor, qué guarda known_hosts y qué se
        // espera; y L, un servidor sin ninguna clave del tipo guardado (la fase de la clave del host falla antes de compararla, y
        // el error también es el de native_ssh, no el crudo de SSH.NET).
        public static TheoryData<string> Casos() => ["A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L"];

        [Theory]
        [MemberData(nameof(Casos))]
        public async Task ClaveDelHost_SoloLaGuardadaYSinCertificados(string caso)
        {
            // Arrange: el sshd del caso, en otro puerto si no pudo escuchar en el que dio Libre() porque ya estaba en uso (su log
            // lo dice), hasta PuertosPruebas.IntentosPuertoTomado veces. Escucha cuando su log lo dice, no cuando el puerto acepta
            // conexiones: eso no dice quién las acepta.
            string casoDir = Directory.CreateDirectory(Path.Combine(_directorio, caso)).FullName;
            string rutaKnownHosts = Path.Combine(casoDir, "known_hosts");
            string rutaConfiguracion = Path.Combine(casoDir, "sshd_config");
            string rutaLog = Path.Combine(casoDir, "sshd.log");
            int puerto;
            (ClaveDelServidor[] Claves, string KnownHosts, string Esperado, string? Negociado) datos;
            for (int intento = 1; ; intento++)
            {
                puerto = PuertosPruebas.Libre();
                datos = Caso(caso, puerto);
                await File.WriteAllTextAsync(rutaKnownHosts, datos.KnownHosts.Length == 0 ? string.Empty : datos.KnownHosts + "\n");
                await File.WriteAllLinesAsync(rutaConfiguracion, ConfiguracionSshd(puerto, datos.Claves));
                File.Delete(rutaLog);
                _sshd = Process.Start(new ProcessStartInfo("/usr/bin/sshd", ["-D", "-e", .. ArgumentosConfiguracion(rutaConfiguracion), "-E", rutaLog]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
                string escuchando = $"Server listening on 127.0.0.1 port {puerto.ToString(CultureInfo.InvariantCulture)}.";
                await EsperasPrueba.EsperarHastaAsync(() => _sshd.HasExited || LogDice(rutaLog, escuchando), TimeSpan.FromSeconds(30));
                if (!_sshd.HasExited)
                    break;
                string logFallido = File.Exists(rutaLog) ? await File.ReadAllTextAsync(rutaLog) : "(sin log)";
                bool isPuertoTomado = logFallido.Contains($"Bind to port {puerto.ToString(CultureInfo.InvariantCulture)} on 127.0.0.1 failed: Address already in use.", StringComparison.Ordinal);
                _ = (isPuertoTomado && intento < PuertosPruebas.IntentosPuertoTomado).Should().BeTrue($"el sshd del caso arranca: {logFallido}");
                _sshd.Dispose();
                _sshd = null;
                PuertosPruebas.AnotarPuertoTomado("sshd de la negociación", puerto, intento);
            }

            (_, string knownHosts, string esperado, string? negociado) = datos;
            OpcionesNativeSsh opciones = new() { RutasIdentidad = [Clave("cliente", "ed25519")] };
            using FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([rutaKnownHosts]), NullLogger<FabricaConexionSsh>.Instance);

            // Act
            _ = DestinoSsh.TryParse($"nadie@127.0.0.1:{puerto}", "nadie", out DestinoSsh destino).Should().BeTrue();
            async Task Conectar() => (await fabrica.ConectarAsync(destino, CancellationToken.None)).Dispose();
            string mensaje = (await FluentActions.Awaiting(Conectar).Should().ThrowAsync<NativeSshException>()).Which.Message;
            _sshd.Kill();
            await _sshd.WaitForExitAsync();
            string log = await File.ReadAllTextAsync(rutaLog);
            Match oferta = OfertaDelCliente().Match(log);
            Match elegido = AlgoritmoElegido().Match(log);
            salida.WriteLine($"{caso}: {mensaje}\noferta: {oferta.Groups[1].Value}\nnegociado: {elegido.Groups[1].Value}");

            // Assert
            _ = mensaje.Should().Contain(esperado);
            _ = oferta.Success.Should().BeTrue("el log del sshd trae la propuesta del cliente");
            _ = oferta.Groups[1].Value.Should().NotContain("-cert-v01@openssh.com", "native_ssh no admite certificados de host");
            if (negociado is not null)
                _ = elegido.Groups[1].Value.Should().Be(negociado);
            if (knownHosts.Length > 0)
                _ = oferta.Groups[1].Value.Split(',').Should().OnlyContain(a => IsDelTipoGuardado(a, knownHosts.Split(' ')[1]), "solo se ofrecen los algoritmos del tipo guardado, con la curva");
        }

        // El sshd de estos casos va fuera de pruebas/sshd-local.sh, sin confinar (docs/pruebas.md), porque no abre sesiones: no
        // deja entrar a nadie. sshd -T da la configuración efectiva que sale de la que genera la prueba, y en ella no queda forma
        // de completar ninguno de los métodos de autenticación de OpenSSH (sshd_config(5), AuthenticationMethods):
        // - publickey: ninguna clave autorizada (AuthorizedKeysFile none, que -T solo lista si tiene ficheros, y
        //   AuthorizedKeysCommand none) ni certificados de una CA (TrustedUserCAKeys none; AuthorizedPrincipalsFile y
        //   AuthorizedPrincipalsCommand, que solo los acotan, none);
        // - password, y none (una cuenta sin contraseña): PasswordAuthentication no y PermitEmptyPasswords no;
        //   KerberosAuthentication (esa contraseña, contra Kerberos), no;
        // - keyboard-interactive: KbdInteractiveAuthentication no, y UsePAM no;
        // - hostbased: HostbasedAuthentication no;
        // - gssapi-with-mic: GSSAPIAuthentication no.
        // GSSAPIAuthentication y KerberosAuthentication solo salen en -T si sshd se compiló con ellos: si no salen, el método no
        // existe. Un bloque Match podría cambiar algo de esto para una conexión (-T sin -C no lo aplica): la configuración no
        // puede tener ninguno, ni un Include que lo traiga.
        // El reintento del sshd del caso, forzado: el gancho de Libre() ocupa el primer puerto que da, como otro que lo toma
        // entre la sonda y la escucha; el caso arranca en otro y se cumple igual.
        [Fact]
        public async Task ClaveDelHost_ConElPuertoTomadoAlEscuchar_ArrancaEnOtro()
        {
            // Arrange
            using LadronPuertos ladron = new();

            // Act
            await ClaveDelHost_SoloLaGuardadaYSinCertificados("A");

            // Assert
            _ = ladron.Robados.Should().ContainSingle("el gancho tomó el primer puerto");
        }

        [Theory]
        [MemberData(nameof(Casos))]
        public async Task ConfiguracionDelSshd_NoAutorizaNingunaSesion(string caso)
        {
            // Arrange: la configuración del caso, con sus claves y certificados (el puerto no se abre: -T no escucha).
            string casoDir = Directory.CreateDirectory(Path.Combine(_directorio, $"t_{caso}")).FullName;
            int puerto = PuertosPruebas.RangoManual.Inicio;
            List<string> configuracion = ConfiguracionSshd(puerto, Caso(caso, puerto).Claves);
            string rutaConfiguracion = Path.Combine(casoDir, "sshd_config");
            await File.WriteAllLinesAsync(rutaConfiguracion, configuracion);

            // Act
            Dictionary<string, string> efectiva = await ConfiguracionEfectivaAsync(rutaConfiguracion);

            // Assert
            _ = configuracion.Where(l => BloqueCondicional().IsMatch(l)).Should().BeEmpty("sin bloques Match ni Include");
            _ = efectiva.Should().NotContainKey("authorizedkeysfile", "AuthorizedKeysFile none: ningún fichero de claves autorizadas");
            foreach ((string clave, string valor) in ExigidasSinSesiones)
                _ = efectiva.Should().ContainKey(clave).WhoseValue.Should().Be(valor, $"{clave} en la configuración efectiva");
            foreach ((string clave, string valor) in SiSeCompilaron)
                if (efectiva.TryGetValue(clave, out string? efectivo))
                    _ = efectivo.Should().Be(valor, $"{clave} en la configuración efectiva");
        }

        // La comprobación de que la configuración no tiene bloques Match ni Include ve las formas que sshd lee igual: en
        // cualquier caja, entre comillas y tras un salto de línea dentro de una línea de la lista.
        [Theory]
        [InlineData("Match User nadie")]
        [InlineData("  match all")]
        [InlineData("\"Match\" User nadie")]
        [InlineData("Include /etc/ssh/otro")]
        [InlineData("PidFile none\nMatch User nadie")]
        public void BloqueCondicional_VeLasFormasQueLeeSshd(string linea) =>
            _ = BloqueCondicional().IsMatch(linea).Should().BeTrue();

        // Lo que tiene que dar sshd -T para que no se complete ningún método (arriba, por qué es todo).
        private static readonly (string Clave, string Valor)[] ExigidasSinSesiones =
        [
            ("authorizedkeyscommand", "none"), ("trustedusercakeys", "none"), ("authorizedprincipalsfile", "none"), ("authorizedprincipalscommand", "none"),
            ("passwordauthentication", "no"), ("permitemptypasswords", "no"), ("kbdinteractiveauthentication", "no"), ("usepam", "no"),
            ("hostbasedauthentication", "no")
        ];

        // Las de los métodos que dependen de cómo se compiló sshd: si sshd -T no las da, el método no existe.
        private static readonly (string Clave, string Valor)[] SiSeCompilaron = [("gssapiauthentication", "no"), ("kerberosauthentication", "no")];

        // Los argumentos de sshd que cambian su configuración, los mismos al arrancar el caso y en sshd -T: lo que -T comprueba es
        // lo que se lanza (-D, -e y -E solo cambian dónde escribe y que no se separe del terminal).
        private static string[] ArgumentosConfiguracion(string rutaConfiguracion) => ["-f", rutaConfiguracion];

        // sshd -T sobre esa configuración (solo la comprueba y la escribe, sin escuchar): cada línea, «Clave valor», con la clave
        // en minúsculas.
        private static async Task<Dictionary<string, string>> ConfiguracionEfectivaAsync(string rutaConfiguracion)
        {
            using Process sshd = Process.Start(new ProcessStartInfo("/usr/bin/sshd", ["-T", .. ArgumentosConfiguracion(rutaConfiguracion)]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            Task<string> errores = sshd.StandardError.ReadToEndAsync();
            string salida = await sshd.StandardOutput.ReadToEndAsync();
            await sshd.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            _ = sshd.ExitCode.Should().Be(0, $"sshd -T acepta la configuración: {await errores}");
            Dictionary<string, string> efectiva = [];
            foreach (string linea in salida.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                int espacio = linea.IndexOf(' ', StringComparison.Ordinal);
                if (espacio > 0)
                    _ = efectiva.TryAdd(linea[..espacio].ToLowerInvariant(), linea[(espacio + 1)..].Trim());
            }

            return efectiva;
        }

        // En cualquier caja y entre comillas, como las lee sshd, y también tras un salto de línea dentro de un elemento.
        [GeneratedRegex(@"^\s*""?(Match|Include)\b", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
        private static partial Regex BloqueCondicional();

        // Lo que tiene el servidor del caso, lo que guarda known_hosts y lo que se espera; las claves y los certificados, en el
        // directorio de la prueba (se generan la primera vez).
        private (ClaveDelServidor[] Claves, string KnownHosts, string Esperado, string? Negociado) Caso(string caso, int puerto)
        {
            string e256 = Clave("h_e256", "ecdsa", 256);
            string e521 = Clave("h_e521", "ecdsa", 521);
            string ed = Clave("h_ed", "ed25519");
            string rsa = Clave("h_rsa", "rsa", 3072);
            string otra256 = Clave("h_otra256", "ecdsa", 256);
            string caEd = Clave("ca_ed", "ed25519");
            string caE256 = Clave("ca_e256", "ecdsa", 256);
            string h = $"[127.0.0.1]:{puerto.ToString(CultureInfo.InvariantCulture)}";
            return caso switch
            {
                "A" => ([new ClaveDelServidor(ed, null)], "", "no está en", null),
                "B" => ([new ClaveDelServidor(ed, null)], $"{h} {Publica(ed)}", "Autenticación rechazada", "ssh-ed25519"),
                "C" => ([new ClaveDelServidor(rsa, null)], $"{h} {Publica(rsa)}", "Autenticación rechazada", "rsa-sha2-512"),
                "D" => ([new ClaveDelServidor(e256, null), new ClaveDelServidor(e521, null)], $"{h} {Publica(e521)}", "Autenticación rechazada", "ecdsa-sha2-nistp521"),
                "E" => ([new ClaveDelServidor(e256, Certificar(e256, caEd, "cert_e256_caed"))], $"{h} {Publica(e256)}", "Autenticación rechazada", "ecdsa-sha2-nistp256"),
                "F" => ([new ClaveDelServidor(e256, Certificar(e256, caE256, "cert_e256_cae256"))], $"{h} {Publica(e256)}", "Autenticación rechazada", "ecdsa-sha2-nistp256"),
                "G" => ([new ClaveDelServidor(otra256, Certificar(otra256, caE256, "cert_otra256_cae256"))], $"{h} {Publica(e256)}", "NO coincide", null),
                "H" => ([new ClaveDelServidor(e256, Certificar(e256, caE256, "cert_e256_caducado", "-V 20200101:20200102"))], $"{h} {Publica(e256)}", "Autenticación rechazada", "ecdsa-sha2-nistp256"),
                "I" => ([new ClaveDelServidor(e256, Certificar(e256, caE256, "cert_e256_cae256"))], "", "no está en", null),
                "J" => ([new ClaveDelServidor(e256, Certificar(e256, caE256, "cert_e256_cae256"))], $"{h} {Publica(caE256)}", "NO coincide", null),
                "K" => ([new ClaveDelServidor(e256, Certificar(e256, caE256, "cert_e256_dup", "-O extension:ext-a -O extension:ext-a"))], $"{h} {Publica(e256)}", "Autenticación rechazada", "ecdsa-sha2-nistp256"),
                _ => ([new ClaveDelServidor(ed, null)], $"{h} {Publica(rsa)}", "no ofrece ninguna clave de host de los tipos guardados", null)
            };
        }

        // La configuración del sshd de los casos: no autoriza ninguna clave ni admite contraseña ni teclado (ni PAM), y no tiene
        // bloques Match ni Include (ConfiguracionDelSshd_NoAutorizaNingunaSesion lo comprueba con sshd -T); solo cambian las
        // claves y los certificados del servidor.
        private static List<string> ConfiguracionSshd(int puerto, IEnumerable<ClaveDelServidor> claves)
        {
            List<string> configuracion = [$"Port {puerto.ToString(CultureInfo.InvariantCulture)}", "ListenAddress 127.0.0.1", "PidFile none", "UsePAM no", "StrictModes no", "AuthorizedKeysFile none", "PasswordAuthentication no", "KbdInteractiveAuthentication no", "LogLevel DEBUG3"];
            foreach ((string clave, string? certificado) in claves)
            {
                configuracion.Add($"HostKey {clave}");
                if (certificado is not null)
                    configuracion.Add($"HostCertificate {certificado}");
            }

            return configuracion;
        }

        // Si el log del sshd ya lleva 'texto'.
        private static bool LogDice(string rutaLog, string texto) => File.Exists(rutaLog) && File.ReadAllText(rutaLog).Contains(texto, StringComparison.Ordinal);

        // Una clave del servidor y su certificado de host, si lo tiene.
        private readonly record struct ClaveDelServidor(string Ruta, string? Certificado);

        [GeneratedRegex(@"peer client KEXINIT proposal.*?host key algorithms: ([^\s]*)", RegexOptions.Singleline)]
        private static partial Regex OfertaDelCliente();

        [GeneratedRegex(@"kex: host key algorithm: (\S+)")]
        private static partial Regex AlgoritmoElegido();

        // Los algoritmos que valen para una clave guardada de 'tipo': el mismo nombre, y para RSA sus tres firmas.
        private static bool IsDelTipoGuardado(string algoritmo, string tipo) =>
            string.Equals(algoritmo, tipo, StringComparison.Ordinal) || (tipo == "ssh-rsa" && algoritmo is "rsa-sha2-512" or "rsa-sha2-256" or "ssh-rsa");
    }
}

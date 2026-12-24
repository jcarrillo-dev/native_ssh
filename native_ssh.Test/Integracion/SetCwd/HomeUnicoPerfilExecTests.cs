using System.Linq;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.SetCwd
{
    // Un perfil que solo leen los canales exec (como ~/.bashrc cuando el perfil del login no lo carga; aquí 'SetEnv
    // BASH_ENV', que el bash -l del terminal no lee), con el sshd local y la cuenta de quien pasa las pruebas: sin
    // ssh_set_cwd, lo relativo y '~' van al directorio de la cuenta en passwd o fallan cerrados, nunca al del perfil, y
    // dan lo mismo antes de abrir el shell, con él, tras ssh_reset_shell y en solo lectura. Solo se lee en el directorio
    // de la cuenta (es el de quien pasa las pruebas): el archivo de la sonda solo existe en el del perfil. Y un $HOME que no
    // pone ningún perfil, sino sshd ('SetEnv HOME'): la causa nombra las dos fuentes.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y los gestores se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class HomeUnicoPerfilExecTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_hu_exec_{Guid.NewGuid():N}")).FullName;
        private readonly List<GestorSesiones> _gestores = [];
        private SshdPropio? _sshd;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            foreach (GestorSesiones gestor in _gestores)
                await gestor.DisposeAsync();
            _sshd?.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        // El sshd con 'perfil' como BASH_ENV de los canales exec y el directorio del perfil, con la sonda dentro.
        private string Arrancar(string perfil)
        {
            string otro = Directory.CreateDirectory(Path.Combine(_directorio, "otro")).FullName;
            string ruta = Path.Combine(_directorio, "perfil.sh");
            File.WriteAllText(ruta, string.Format(System.Globalization.CultureInfo.InvariantCulture, perfil, otro));
            _sshd = new SshdPropio($"LogLevel DEBUG\nSetEnv BASH_ENV={ruta}");
            return otro;
        }

        private HerramientasSsh Herramientas(bool isSoloLectura)
        {
            DestinosSoloLectura soloLectura = DestinosSoloLectura.Ninguno;
            if (isSoloLectura)
                _ = DestinosSoloLectura.TryParsear("127.0.0.1", out soloLectura, out string? error).Should().BeTrue(error);
            OpcionesNativeSsh opciones = _sshd!.Sshd.Opciones() with { RutaBandeja = Path.Combine(_directorio, "bandeja"), SoloLectura = soloLectura };
            GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _gestores.Add(gestor);
            return new HerramientasSsh(gestor, opciones);
        }

        private static async Task<string> MedirAsync(Func<Task<string>> paso)
        {
            try
            {
                return "OK:" + await paso();
            }
            catch (NativeSshException ex)
            {
                return $"ERR:{ex.Message}";
            }
        }

        private static async Task<string> HomeDeInfoAsync(HerramientasSsh h, string destino) =>
            (await h.InformarHerramientaAsync(destino, refresh: true, detalle: true)).Split('\n').FirstOrDefault(l => l.Contains("$HOME", StringComparison.Ordinal) && l.Contains("usuario", StringComparison.Ordinal)) ?? string.Empty;

        [Theory]
        [InlineData("solo cd", "cd '{0}'\n")]
        [InlineData("export HOME", "export HOME='{0}'\n")]
        [InlineData("export HOME y cd", "export HOME='{0}'\ncd '{0}'\n")]
        public async Task PerfilDeLosCanalesExec_LoRelativoYLaTildeNuncaVanAlDelPerfilYElShellNoLoRestaura(string caso, string perfil)
        {
            // Arrange
            string otro = Arrancar(perfil);
            string sonda = $"ns_hu_{Guid.NewGuid():N}.txt";
            File.WriteAllText(Path.Combine(otro, sonda), "EN_OTRO\n");
            string destino = _sshd!.Sshd.Destino.Clave;
            string casa = _sshd!.Sshd.HomePruebas;
            HerramientasSsh soloLectura = Herramientas(isSoloLectura: true);
            HerramientasSsh h = Herramientas(isSoloLectura: false);
            List<(string Paso, string Resultado)> medidas = [];

            // Act
            medidas.Add(("solo lectura, relativa", await MedirAsync(() => soloLectura.LeerArchivoAsync(destino, sonda))));
            medidas.Add(("solo lectura, ~/", await MedirAsync(() => soloLectura.LeerArchivoAsync(destino, "~/" + sonda))));
            medidas.Add(("sin shell, relativa", await MedirAsync(() => h.LeerArchivoAsync(destino, sonda))));
            medidas.Add(("sin shell, ~/", await MedirAsync(() => h.LeerArchivoAsync(destino, "~/" + sonda))));
            ResultadoComando apertura = await h.EjecutarAsync(destino, "true", 30, 30).ComoComando();
            medidas.Add(("con shell, relativa", await MedirAsync(() => h.LeerArchivoAsync(destino, sonda))));
            medidas.Add(("con shell, ~/", await MedirAsync(() => h.LeerArchivoAsync(destino, "~/" + sonda))));
            _ = h.ReiniciarShell(destino);
            medidas.Add(("tras reset, relativa", await MedirAsync(() => h.LeerArchivoAsync(destino, sonda))));
            medidas.Add(("tras reset, ~/", await MedirAsync(() => h.LeerArchivoAsync(destino, "~/" + sonda))));
            string homeInfoSoloLectura = await HomeDeInfoAsync(soloLectura, destino);
            string homeInfo = await HomeDeInfoAsync(h, destino);

            // Assert
            salida.WriteLine($"caso={caso}; apertura: {apertura.Estado} {apertura.Aviso}");
            foreach ((string paso, string resultado) in medidas)
                salida.WriteLine($"  {paso}: {resultado}");
            salida.WriteLine($"  ssh_info (solo lectura): {homeInfoSoloLectura}\n  ssh_info: {homeInfo}");
            _ = medidas.Should().OnlyContain(m => !m.Resultado.Contains("EN_OTRO", StringComparison.Ordinal), "nada relativo ni '~' va al directorio del perfil");
            _ = homeInfoSoloLectura.Should().NotContain($"$HOME «{otro}»");
            _ = homeInfo.Should().NotContain($"$HOME «{otro}»");
            // El archivo solo existe en el del perfil: si hay directorio de partida (el de la cuenta), no está; si no lo hay,
            // falla cerrado. La primera medida es la de un canal exec, que con el perfil que cambia HOME no lo tiene, y la
            // conexión se queda sin él: ni el shell (que no lee ese perfil y sí lo tiene) ni ssh_reset_shell lo restauran.
            // Antes, con el shell abierto, valía el que medía el shell.
            bool isConHome = caso == "solo cd";
            _ = medidas.Should().OnlyContain(m => m.Resultado.StartsWith("ERR:", StringComparison.Ordinal));
            foreach ((string paso, string resultado) in medidas)
            {
                bool isEnLaCuenta = isConHome;
                _ = isEnLaCuenta
                    ? resultado.Should().Contain("no existe", paso).And.NotContain("$HOME", "con el directorio de la cuenta la lectura llega al archivo, que no existe en él")
                    : resultado.Should().Contain("$HOME", paso).And.NotContain("el archivo no existe", "sin directorio de partida nada relativo ni '~' se resuelve");
            }
            _ = homeInfo.Should().Contain(isConHome ? $"$HOME «{casa}»" : "$HOME: ninguno");
            _ = homeInfoSoloLectura.Should().Contain(isConHome ? $"$HOME «{casa}»" : "$HOME: ninguno");
        }

        // ssh_set_cwd con una ruta relativa en solo lectura (sin shell) parte del mismo directorio que todo lo demás: con el
        // perfil que exporta otro HOME y entra en él, no fija un directorio dentro del del perfil.
        [Fact]
        public async Task SoloLectura_SetCwdRelativo_NoPartedelDirectorioDelPerfil()
        {
            // Arrange
            string otro = Arrancar("export HOME='{0}'\ncd '{0}'\n");
            string sub = $"ns_hu_sub_{Guid.NewGuid():N}";
            _ = Directory.CreateDirectory(Path.Combine(otro, sub));
            string destino = _sshd!.Sshd.Destino.Clave;
            HerramientasSsh soloLectura = Herramientas(isSoloLectura: true);

            // Act
            string fijado = await MedirAsync(async () => (await soloLectura.FijarDirectorioAsync(destino, sub)).Directorio ?? "(ninguno)");

            // Assert
            salida.WriteLine($"ssh_set_cwd: {fijado}");
            _ = fijado.Should().NotStartWith("OK:", "con el perfil que cambia $HOME no hay directorio de partida del que resolver la relativa");
            _ = fijado.Should().StartWith("ERR:").And.Contain("$HOME");
        }

        // ssh_set_cwd("") en solo lectura, con un directorio fijado y sin directorio de partida (el perfil de los canales exporta
        // otro HOME): no responde «restablecido» ni pierde el directorio fijado (antes lo borraba y lo relativo siguiente
        // fallaba).
        [Fact]
        public async Task SoloLectura_VueltaAHomeSinDirectorioDePartida_FallaYConservaElFijado()
        {
            // Arrange
            string otro = Arrancar("export HOME='{0}'\n");
            string destino = _sshd!.Sshd.Destino.Clave;
            HerramientasSsh soloLectura = Herramientas(isSoloLectura: true);
            _ = (await soloLectura.FijarDirectorioAsync(destino, otro)).Directorio.Should().Be(otro);

            // Act
            Exception? vuelta = await Record.ExceptionAsync(() => soloLectura.FijarDirectorioAsync(destino, string.Empty));
            string? fijado = _gestores[^1].ListarSesiones().Single().DirectorioTrabajo;

            // Assert
            salida.WriteLine($"vuelta: {vuelta?.Message}\nfijado: {fijado}");
            _ = vuelta.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha restablecido el directorio de trabajo");
            _ = fijado.Should().Be(otro);
        }

        // '~/' en una escritura con el perfil de los canales exec que exporta otro HOME: no escribe en él (antes '~' se leía
        // del $HOME del canal y la escritura se saltaba la guarda «sin home» de las rutas relativas). La escritura mide '~' por
        // el shell, que no lee ese perfil: escribe en el directorio de la cuenta.
        [Fact]
        public async Task PerfilDeLosCanalesExecQueExportaOtroHome_LaEscrituraConTildeNoVaAEl()
        {
            // Arrange
            string otro = Arrancar("export HOME='{0}'\ncd '{0}'\n");
            string destino = _sshd!.Sshd.Destino.Clave;
            HerramientasSsh h = Herramientas(isSoloLectura: false);
            string nombre = $"ns_hu_til_{Guid.NewGuid():N}.txt";

            // Act
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(destino, "~/" + nombre, "NUEVO\n"));

            // Assert
            salida.WriteLine($"escritura: {escritura?.Message}");
            _ = File.Exists(Path.Combine(otro, nombre)).Should().BeFalse();
            _ = escritura.Should().BeNull();
            _ = File.ReadAllText(Path.Combine(_sshd!.Sshd.HomePruebas, nombre)).Should().Be("NUEVO\n");
        }

        // Una bajada con ruta relativa no abre el shell de ssh_exec (va por canales aparte, como dice su descripción): el
        // directorio de partida lo da un canal exec.
        [Fact]
        public async Task BajadaRelativa_SinShellAbierto_NoAbreElShell()
        {
            // Arrange
            _ = Arrancar(":\n");
            string destino = _sshd!.Sshd.Destino.Clave;
            HerramientasSsh h = Herramientas(isSoloLectura: false);
            string nombre = $"ns_hu_baja_{Guid.NewGuid():N}.txt";

            // Act
            Exception? bajada = await Record.ExceptionAsync(() => h.BajarArchivoAsync(destino, nombre, nombre, esperarSegundos: 60));
            int shells = _sshd.Sshd.ContarLineasLog("req pty-req", "req shell");

            // Assert
            salida.WriteLine($"bajada: {bajada?.Message}\nshells: {shells}");
            _ = shells.Should().Be(0);
            _ = bajada.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(_sshd!.Sshd.HomePruebas + "/" + nombre);
        }

        // Un $HOME que pone sshd ('SetEnv HOME' en sshd_config) y no el perfil: el bash de login busca su perfil en ese $HOME,
        // que no tiene ninguno. native_ssh solo ve el valor, así que el error de ssh_exec y la línea de $HOME de ssh_info
        // nombran las dos fuentes. Antes decían que lo había cambiado el perfil del login.
        [Fact]
        public async Task HomeQuePoneSshd_LaCausaNombraElPerfilYSshd()
        {
            // Arrange
            string otro = Directory.CreateDirectory(Path.Combine(_directorio, "otro")).FullName;
            _sshd = new SshdPropio($"SetEnv HOME={otro}");
            string destino = _sshd.Sshd.Destino.Clave;
            HerramientasSsh h = Herramientas(isSoloLectura: false);
            string causa = $"el perfil del login o sshd (p. ej. con SetEnv) cambió $HOME («{otro}»), que no es el directorio de la cuenta en passwd";

            // Act
            ResultadoComando comando = await h.EjecutarAsync(destino, "pwd", 30, 30).ComoComando();
            string homeInfo = await HomeDeInfoAsync(h, destino);

            // Assert
            salida.WriteLine($"ssh_exec: {comando.Estado} {comando.Aviso}\nssh_info: {homeInfo}");
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = comando.Aviso.Should().Contain("El comando NO se ejecutó").And.Contain(causa);
            _ = homeInfo.Should().Contain("$HOME: ninguno").And.Contain(causa);
        }
    }
}

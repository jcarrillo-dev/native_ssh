using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.SetCwd
{
    // Sin ssh_set_cwd, el directorio de las rutas relativas y de los comandos lo decide native_ssh con lo que capturó al abrir
    // el shell (el $HOME en que lo dejó sshd), no lo que el shell crea que es su $HOME o su __NS_CWD en cada momento: un
    // comando puede cambiar las dos variables o dejar el shell en otro directorio, y un usuario sin $HOME (sshd lo deja en
    // '/') no tiene directorio en que resolverlas. Con un bash local como servidor (ServidorBashLocal), que deja simular las dos
    // cosas sin tocar la cuenta de quien pasa las pruebas.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class DirectorioInicialTests(ITestOutputHelper salida) : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_inicial_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        private string Crear(string nombre, string? archivo = null, string? contenido = null)
        {
            string directorio = Directory.CreateDirectory(Path.Combine(_directorio, nombre)).FullName;
            if (archivo is not null)
                File.WriteAllText(Path.Combine(directorio, archivo), contenido);
            return directorio;
        }

        // Un usuario sin $HOME (sshd deja el shell en '/') y un 'cd' de un comando a otro directorio: ni la escritura ni el
        // reemplazo relativos ni el comando siguiente caen en ese otro directorio. Antes la entrada aceptaba '[ ! -d ~ ]' y el
        // script hacía 'cd ~' sin comprobarlo: se sobrescribía el archivo del otro directorio con éxito.
        [Fact]
        public async Task SinHome_TrasUnCd_NadaRelativoCaeEnElOtroDirectorio()
        {
            // Arrange
            string otro = Crear("otro", "rel.txt", "ORIGINAL\n");
            await using ServidorBashLocal servidor = new("/", Path.Combine(_directorio, "no_existe"));
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));

            // Act
            ResultadoComando cd = await h.EjecutarAsync(ServidorBashLocal.Destino, $"cd '{otro}' && pwd", 20, 20).ComoComando();
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(ServidorBashLocal.Destino, "rel.txt", "PISADO\n", overwrite: true));
            Exception? reemplazo = await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync(ServidorBashLocal.Destino, "rel.txt", "ORIGINAL", "PISADO"));
            ResultadoComando pwd = await h.EjecutarAsync(ServidorBashLocal.Destino, "pwd -P", 20, 20).ComoComando();

            // Assert
            salida.WriteLine($"cd: {cd.Estado} {cd.Aviso}\nescritura: {escritura?.Message}\nreemplazo: {reemplazo?.Message}\npwd: {pwd.Estado} {pwd.Salida} {pwd.Aviso}");
            _ = File.ReadAllText(Path.Combine(otro, "rel.txt")).Should().Be("ORIGINAL\n");
            _ = escritura.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("no existe");
            _ = reemplazo.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("no existe");
            _ = pwd.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = pwd.Aviso.Should().StartWith("El comando NO se ejecutó: no hay directorio de trabajo fijado con ssh_set_cwd");
        }

        // El directorio de la cuenta existe pero no se puede entrar en él (sin permiso de paso): sin ssh_set_cwd el comando no
        // se ejecuta y el error da esa causa medida, no otra (que no existe, o que el shell no dijo dónde empezó).
        [Fact]
        public async Task HomeSinPermisoDePaso_ElComandoNoSeEjecutaYLoDice()
        {
            // Arrange
            string casa = Crear("sin_paso");
            File.SetUnixFileMode(casa, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            try
            {
                await using ServidorBashLocal servidor = new("/", casa);
                HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));

                // Act
                ResultadoComando pwd = await h.EjecutarAsync(ServidorBashLocal.Destino, "pwd -P", 20, 20).ComoComando();

                // Assert
                salida.WriteLine($"pwd: {pwd.Estado} {pwd.Salida} {pwd.Aviso}");
                _ = pwd.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = pwd.Aviso.Should().Contain($"no se puede entrar en el directorio de la cuenta en passwd («{casa}»)");
            }
            finally
            {
                File.SetUnixFileMode(casa, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        // 'export HOME=…' en un comando no cambia adónde van las rutas relativas: al $HOME del arranque, y la respuesta da la
        // ruta absoluta usada. Antes la escritura iba al $HOME nuevo y las lecturas, por canal aparte, al de verdad.
        [Fact]
        public async Task ExportHome_LaEscrituraYElReemplazoRelativosVanAlHomeDelArranque()
        {
            // Arrange
            string home = Crear("home", "datos.txt", "EN_HOME\n");
            string otro = Crear("otro", "datos.txt", "EN_OTRO\n");
            await using ServidorBashLocal servidor = new(home, home);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));
            ResultadoComando export = await h.EjecutarAsync(ServidorBashLocal.Destino, $"export HOME='{otro}'; cd ~", 20, 20).ComoComando();
            _ = export.Estado.Should().Be(EstadoPeticionEnum.Completado, export.Aviso);

            // Act
            ResultadoEscritura escritura = await h.EscribirArchivoAsync(ServidorBashLocal.Destino, "datos.txt", "NUEVO\n", overwrite: true);
            ResultadoEscritura reemplazo = await h.ReemplazarContenidoArchivoAsync(ServidorBashLocal.Destino, "datos.txt", "NUEVO", "OTRA_VEZ");
            ResultadoComando pwd = await h.EjecutarAsync(ServidorBashLocal.Destino, "pwd -P", 20, 20).ComoComando();

            // Assert
            salida.WriteLine($"escritura: {escritura.Ruta} {escritura.Mensaje}\nreemplazo: {reemplazo.Ruta} {reemplazo.Mensaje}\npwd: {pwd.Estado} {pwd.Salida}");
            _ = File.ReadAllText(Path.Combine(otro, "datos.txt")).Should().Be("EN_OTRO\n");
            _ = File.ReadAllText(Path.Combine(home, "datos.txt")).Should().Be("OTRA_VEZ\n");
            _ = escritura.Ruta.Should().Be(Path.Combine(home, "datos.txt"));
            _ = reemplazo.Ruta.Should().Be(Path.Combine(home, "datos.txt"));
            _ = pwd.Salida.Should().Be(home + "\n");
        }

        // Lo mismo con '__NS_CWD' puesta a mano (la skill dice que no se toque): ni la escritura relativa ni el comando
        // siguiente van al directorio de la variable.
        [Fact]
        public async Task ExportNsCwd_NiLaEscrituraNiElComandoVanAlDirectorioDeLaVariable()
        {
            // Arrange
            string home = Crear("home");
            string otro = Crear("otro", "datos.txt", "EN_OTRO\n");
            await using ServidorBashLocal servidor = new(home, home);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));
            ResultadoComando export = await h.EjecutarAsync(ServidorBashLocal.Destino, $"export __NS_CWD='{otro}'", 20, 20).ComoComando();
            _ = export.Estado.Should().Be(EstadoPeticionEnum.Completado, export.Aviso);

            // Act
            ResultadoEscritura escritura = await h.EscribirArchivoAsync(ServidorBashLocal.Destino, "datos.txt", "NUEVO\n", overwrite: true);
            ResultadoComando pwd = await h.EjecutarAsync(ServidorBashLocal.Destino, "pwd -P", 20, 20).ComoComando();

            // Assert
            salida.WriteLine($"escritura: {escritura.Ruta} {escritura.Mensaje}\npwd: {pwd.Estado} {pwd.Salida} {pwd.Aviso}");
            _ = File.ReadAllText(Path.Combine(otro, "datos.txt")).Should().Be("EN_OTRO\n");
            _ = File.ReadAllText(Path.Combine(home, "datos.txt")).Should().Be("NUEVO\n");
            _ = pwd.Salida.Should().NotContain(otro);
        }

        // 'HOME=' (vacío) y un 'cd' en un comando: el comando siguiente no corre en ese directorio ('cd ""' sale con 0 sin
        // moverse en bash, y la vuelta del protocolo era 'cd "${__NS_CWD:-$HOME}"').
        [Fact]
        public async Task HomeVacio_ElComandoSiguienteNoCorreDondeLoDejoElCd()
        {
            // Arrange
            string home = Crear("home");
            string otro = Crear("otro");
            await using ServidorBashLocal servidor = new(home, home);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));
            ResultadoComando previo = await h.EjecutarAsync(ServidorBashLocal.Destino, $"cd '{otro}' && HOME=", 20, 20).ComoComando();
            _ = previo.Estado.Should().Be(EstadoPeticionEnum.Completado, previo.Aviso);

            // Act
            ResultadoComando pwd = await h.EjecutarAsync(ServidorBashLocal.Destino, "pwd -P", 20, 20).ComoComando();

            // Assert
            salida.WriteLine($"pwd: {pwd.Estado} {pwd.Salida} {pwd.Aviso}");
            _ = pwd.Estado.Should().Be(EstadoPeticionEnum.Completado, pwd.Aviso);
            _ = pwd.Salida.Should().Be(home + "\n");
        }

        // ssh_set_cwd("") con 'cd' desactivado (sin 'cd' externo, como en Debian): el shell no puede volver al $HOME y la
        // respuesta no dice que lo hizo. Antes respondía «restablecido a $HOME» con el shell en el directorio anterior.
        [Fact]
        public async Task VueltaAHome_ConCdDesactivado_NoRespondeRestablecido()
        {
            // Arrange
            string home = Crear("home");
            string a = Crear("a", "datos.txt", "EN_A\n");
            await using ServidorBashLocal servidor = new(home, home);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));
            _ = (await h.FijarDirectorioAsync(ServidorBashLocal.Destino, a)).Directorio.Should().Be(a);
            ResultadoComando hostil = await h.EjecutarAsync(ServidorBashLocal.Destino, "enable -n cd; true", 20, 20).ComoComando();
            _ = hostil.Estado.Should().Be(EstadoPeticionEnum.Completado, hostil.Aviso);

            // Act
            Exception? vuelta = await Record.ExceptionAsync(() => h.FijarDirectorioAsync(ServidorBashLocal.Destino, string.Empty));
            string? directorio = servidor.Gestor.ListarSesiones()[0].DirectorioTrabajo;

            // Assert
            salida.WriteLine($"vuelta: {vuelta?.Message}\ndirectorio de native_ssh: {directorio}");
            _ = vuelta.Should().BeOfType<NativeSshException>().Which.Message.Should().NotContain("restablecido");
            _ = directorio.Should().Be(a);
        }

        // Un solo directorio de partida por conexión: el shell que abre ssh_reset_shell lo vuelve a medir y, si es el mismo, lo
        // relativo sigue yendo a él; si el de la cuenta cambió entre los dos shells (otro directorio en passwd), la conexión
        // se queda sin directorio de partida y nada relativo se hace, ni en el de antes ni en el nuevo. Antes cada shell
        // tenía el suyo y la misma ruta relativa iba a uno u otro según el shell.
        [Fact]
        public async Task ResetShell_ElMismoDirectorioDePartidaONinguno()
        {
            // Arrange
            string uno = Crear("uno");
            string dos = Crear("dos");
            await using ServidorBashLocal servidor = new(uno, uno);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));
            ResultadoEscritura antes = await h.EscribirArchivoAsync(ServidorBashLocal.Destino, "f.txt", "1\n");
            _ = h.ReiniciarShell(ServidorBashLocal.Destino);
            ResultadoEscritura igual = await h.EscribirArchivoAsync(ServidorBashLocal.Destino, "g.txt", "1\n");
            servidor.DirectorioInicial = dos;
            servidor.Home = dos;

            // Act
            _ = h.ReiniciarShell(ServidorBashLocal.Destino);
            ResultadoComando apertura = await h.EjecutarAsync(ServidorBashLocal.Destino, "true", 20, 20).ComoComando();
            Exception? despues = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(ServidorBashLocal.Destino, "f.txt", "2\n"));

            // Assert
            salida.WriteLine($"apertura: {apertura.Estado} {apertura.Aviso}\ndespués: {despues?.Message}");
            _ = antes.Ruta.Should().Be(Path.Combine(uno, "f.txt"));
            _ = igual.Ruta.Should().Be(Path.Combine(uno, "g.txt"));
            _ = despues.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("dos directorios distintos");
            _ = File.ReadAllText(Path.Combine(uno, "f.txt")).Should().Be("1\n");
            _ = File.Exists(Path.Combine(dos, "f.txt")).Should().BeFalse();
        }
    }
}

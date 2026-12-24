using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Herramientas.Comun
{
    // El directorio de partida de la conexión (SesionShell.HomeDeLaConexion), con el servidor falso:
    // - un solo valor por conexión, que también decide en el shell ya abierto;
    // - «sin home» (una medida sin directorio, distinta o ilegible, del shell o de un canal exec) queda hasta que se abre otra
    //   conexión: ni otro shell (ssh_reset_shell, con o sin perfil) ni una medida válida posterior lo restauran, así que el
    //   orden entre el shell y los canales exec no decide nada;
    // - '~' en las herramientas que escriben se mide por el shell (que comprueba antes si la conexión es de solo lectura) y
    //   la petición solo se envía si el shell sigue teniendo ese mismo directorio;
    // - ssh_info dice el valor de ahora, también desde lo guardado.
    public sealed class HomeConexionTests
    {
        private const string Home = "/home/ana";

        private static OpcionesNativeSsh Opciones() => new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };

        private static GestorSesiones Gestor(FabricaFalsa fabrica, OpcionesNativeSsh opciones) =>
            new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);

        // La medida de un canal exec sin directorio, con la causa dada (como la daría el script en el servidor).
        private static string BloqueSinHome(string id, char causa, string homeLogin, string homeCuenta) =>
            $"__NSH_{id}_\n-{causa}\n__NSJ_{id}_\n{Convert.ToBase64String(Encoding.UTF8.GetBytes(homeLogin + "\0" + homeCuenta))}\n__NSK_{id}_\n";

        // La medida de un canal exec que no se puede leer: lleva las marcas, pero el directorio no es base64.
        private static string BloqueIlegible(string id) => $"__NSH_{id}_\nno es base64!\n__NSJ_{id}_\n\n__NSK_{id}_\n";

        // El primer shell de la conexión no tiene directorio de partida (el de la cuenta no existía, o el perfil del login
        // cambió HOME); aunque después se cree, o con un shell sin perfil, el shell que abre ssh_reset_shell no lo restaura: la
        // conexión sigue sin él hasta que se abre otra (ssh_disconnect), que vuelve a medir. Antes el shell nuevo lo restauraba.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SinHomeAlAbrir_TrasResetConHome_SigueSinDirectorioHastaOtraConexion(bool isSinPerfil)
        {
            // Arrange
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("ok\n", 0)) { HomeShell = null, HomeLogin = "/otro" };
            OpcionesNativeSsh opciones = Opciones();
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);
            ResultadoComando primero = await h.EjecutarAsync("servidor", "true", 10, 10).ComoComando();
            fabrica.Ultima!.HomeShell = Home;
            fabrica.Ultima.HomeLogin = Home;

            // Act
            _ = h.ReiniciarShell("servidor", sinPerfil: isSinPerfil);
            ResultadoComando trasReset = await h.EjecutarAsync("servidor", "pwd", 10, 10).ComoComando();
            CapturaHome? trasResetHome = gestor.ObtenerSesion("servidor").HomeDeLaConexion;
            _ = await h.DesconectarAsync("servidor");
            fabrica.HomeShell = Home;
            fabrica.HomeLogin = Home;
            ResultadoComando otraConexion = await h.EjecutarAsync("servidor", "pwd", 10, 10).ComoComando();

            // Assert
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = trasReset.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = trasReset.Aviso.Should().Contain("El comando NO se ejecutó: no hay directorio de trabajo fijado con ssh_set_cwd").And.EndWith(SesionShell.TextoRecuperacionSinHome, "D97: el error dice que solo ssh_disconnect lo recupera");
            _ = trasResetHome!.Directorio.Should().BeNull();
            _ = otraConexion.Estado.Should().Be(EstadoPeticionEnum.Completado, otraConexion.Aviso);
            _ = gestor.ObtenerSesion("servidor").HomeDeLaConexion!.Directorio.Should().Be(Home);
        }

        // Al revés: con directorio al abrir y sin él en el shell nuevo (el perfil pasó a cambiar HOME), el nuevo manda.
        [Fact]
        public async Task ConHomeAlAbrir_TrasResetSinHome_ElShellNuevoFallaCerrado()
        {
            // Arrange
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("ok\n", 0));
            OpcionesNativeSsh opciones = Opciones();
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);
            _ = (await h.EjecutarAsync("servidor", "true", 10, 10).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            fabrica.Ultima!.HomeShell = null;

            // Act
            _ = h.ReiniciarShell("servidor");
            ResultadoComando trasReset = await h.EjecutarAsync("servidor", "pwd", 10, 10).ComoComando();

            // Assert
            _ = trasReset.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = trasReset.Aviso.Should().Contain("no existe");
        }

        // Dos shells seguidos de la misma conexión dan directorios distintos (el de la cuenta cambió en passwd entre los dos):
        // sin directorio de partida, y el error lo dice así, con los dos, no como si lo hubiera medido un canal aparte.
        [Fact]
        public async Task DosShellsConDirectoriosDistintos_ElErrorNombraLosDos()
        {
            // Arrange
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("ok\n", 0));
            OpcionesNativeSsh opciones = Opciones();
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);
            _ = (await h.EjecutarAsync("servidor", "true", 10, 10).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            fabrica.Ultima!.HomeShell = "/home/otra";
            fabrica.Ultima.HomeLogin = "/home/otra";

            // Act
            _ = h.ReiniciarShell("servidor");
            ResultadoComando trasReset = await h.EjecutarAsync("servidor", "pwd", 10, 10).ComoComando();

            // Assert
            _ = trasReset.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = trasReset.Aviso.Should().Contain("dos shells de la misma conexión dieron dos directorios distintos para la cuenta («/home/ana» y «/home/otra»").And.NotContain("un canal aparte");
        }

        // Un canal exec mide antes que el shell y no da directorio (el perfil de los comandos sin terminal cambió HOME); el
        // shell lo mide después y sí: la conexión sigue sin directorio, igual que si el shell hubiera medido primero y el canal
        // después. Antes valía el del shell: el orden decidía.
        [Fact]
        public async Task CanalExecSinHomeAntesQueElShell_ElShellNoLoRestaura()
        {
            // Arrange
            FabricaFalsa fabrica = new(comando => FabricaFalsa.IdBloqueHome(comando) is { } id
                ? new RespuestaFalsa(BloqueSinHome(id, 'H', "/otro", Home), 0, IsSinMarcaLectura: true)
                : MetadatosFalsos.IsScript(comando) ? MetadatosFalsos.Responder(comando, _ => ("NO_EXISTE\n", 0))
                : new RespuestaFalsa("ok\n", 0));
            OpcionesNativeSsh opciones = Opciones();
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);
            Exception? lecturaAntes = await Record.ExceptionAsync(() => h.LeerArchivoAsync("servidor", "rel.txt"));

            // Act
            ResultadoComando comando = await h.EjecutarAsync("servidor", "pwd", 10, 10).ComoComando();

            // Assert
            _ = lecturaAntes.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("cambió $HOME");
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = comando.Aviso.Should().Contain("El comando NO se ejecutó").And.Contain("cambió $HOME");
            _ = gestor.ObtenerSesion("servidor").HomeDeLaConexion!.Causa.Should().Be(CapturaHome.CausaOtroHome);
        }

        // Una medida ilegible de un canal exec (una lectura relativa antes de abrir el shell) y después la del shell, que sí da
        // el directorio: la conexión sigue sin él, para el comando de ssh_exec y para la lectura siguiente. Antes el shell la
        // sustituía y valía.
        [Fact]
        public async Task MedidaIlegibleDeUnCanal_AntesQueLaDelShell_LaConexionQuedaSinDirectorio()
        {
            // Arrange
            FabricaFalsa fabrica = new(comando => FabricaFalsa.IdBloqueHome(comando) is { } id
                ? new RespuestaFalsa(BloqueIlegible(id), 0, IsSinMarcaLectura: true)
                : MetadatosFalsos.IsScript(comando) ? MetadatosFalsos.Responder(comando, _ => ("NO_EXISTE\n", 0))
                : new RespuestaFalsa("ok\n", 0));
            OpcionesNativeSsh opciones = Opciones();
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);
            Exception? lecturaAntes = await Record.ExceptionAsync(() => h.LeerArchivoAsync("servidor", "rel.txt"));

            // Act
            ResultadoComando comando = await h.EjecutarAsync("servidor", "pwd", 10, 10).ComoComando();
            Exception? lecturaDespues = await Record.ExceptionAsync(() => h.LeerArchivoAsync("servidor", "rel.txt"));

            // Assert
            _ = lecturaAntes.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("el canal que mide el directorio de la cuenta no dijo cuál es");
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = comando.Aviso.Should().Contain("El comando NO se ejecutó").And.Contain("el canal que mide el directorio de la cuenta no dijo cuál es");
            _ = lecturaDespues.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("la ruta es relativa, no hay directorio de trabajo fijado con ssh_set_cwd y el canal que mide el directorio de la cuenta no dijo cuál es").And.EndWith(SesionShell.TextoRecuperacionSinHome);
            _ = gestor.ObtenerSesion("servidor").HomeDeLaConexion!.Directorio.Should().BeNull();
            _ = fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("/home/ana/rel.txt", StringComparison.Ordinal));
        }

        // Al revés: el shell mide primero (con directorio) y la medida ilegible de un canal exec que ya estaba en marcha llega
        // después. La conexión queda sin directorio y ni otro shell (ssh_reset_shell, que vuelve a medir con directorio) la
        // restaura. Antes la restauraba el shell nuevo: el orden de las medidas decidía.
        [Fact]
        public async Task MedidaIlegibleDeUnCanal_TrasLaDelShell_NiOtroShellLaRestaura()
        {
            // Arrange
            FabricaFalsa fabrica = new(comando => FabricaFalsa.IdBloqueHome(comando) is { } id
                ? new RespuestaFalsa(BloqueIlegible(id), 0, IsSinMarcaLectura: true)
                : MetadatosFalsos.IsScript(comando) ? MetadatosFalsos.Responder(comando, _ => ("NO_EXISTE\n", 0))
                : new RespuestaFalsa("ok\n", 0));
            using SemaphoreSlim bloqueo = new(0);
            fabrica.BloqueoExec = bloqueo;
            OpcionesNativeSsh opciones = Opciones();
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);
            Task<string> lectura = h.LeerArchivoAsync("servidor", "rel.txt");
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima?.ExecActivos == 1);
            ResultadoComando conDirectorio = await h.EjecutarAsync("servidor", "pwd", 10, 10).ComoComando();
            _ = bloqueo.Release();
            Exception? lecturaIlegible = await Record.ExceptionAsync(() => lectura.WaitAsync(TimeSpan.FromSeconds(10)));

            // Act
            ResultadoComando mismoShell = await h.EjecutarAsync("servidor", "pwd", 10, 10).ComoComando();
            _ = h.ReiniciarShell("servidor");
            ResultadoComando otroShell = await h.EjecutarAsync("servidor", "pwd", 10, 10).ComoComando();
            Exception? lecturaDespues = await Record.ExceptionAsync(() => h.LeerArchivoAsync("servidor", "rel.txt"));

            // Assert
            _ = conDirectorio.Estado.Should().Be(EstadoPeticionEnum.Completado, conDirectorio.Aviso);
            _ = lecturaIlegible.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("el canal que mide el directorio de la cuenta no dijo cuál es");
            foreach (ResultadoComando sinDirectorio in (ResultadoComando[])[mismoShell, otroShell])
            {
                _ = sinDirectorio.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = sinDirectorio.Aviso.Should().Contain("El comando NO se ejecutó").And.Contain("el canal que mide el directorio de la cuenta no dijo cuál es");
            }

            _ = lecturaDespues.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("la ruta es relativa, no hay directorio de trabajo fijado con ssh_set_cwd y el canal que mide el directorio de la cuenta no dijo cuál es").And.EndWith(SesionShell.TextoRecuperacionSinHome);
            _ = gestor.ObtenerSesion("servidor").HomeDeLaConexion!.Directorio.Should().BeNull();
        }

        // Una medida posterior en la misma conexión que no coincide deja la conexión sin directorio: también el shell ya
        // abierto deja de ejecutar sin ssh_set_cwd (antes seguía con el que capturó al abrirse).
        [Fact]
        public async Task SegundaMedidaDistinta_ElShellYaAbiertoTambienFallaCerrado()
        {
            // Arrange
            FabricaFalsa fabrica = new(comando => MetadatosFalsos.IsScript(comando)
                ? MetadatosFalsos.Responder(comando, _ => ("NO_EXISTE\n", 0))
                : new RespuestaFalsa("ok\n", 0));
            OpcionesNativeSsh opciones = Opciones();
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);
            _ = (await h.EjecutarAsync("servidor", "echo 1", 10, 10).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            SesionShell sesion = gestor.ObtenerSesion("servidor");
            _ = sesion.FijarHomeDeLaConexion(new CapturaHome("/otro/home", "/otro/home", IsDelCanal: true), fabrica.Ultima!);

            // Act
            ResultadoComando segundo = await h.EjecutarAsync("servidor", "echo 2", 10, 10).ComoComando();

            // Assert
            _ = sesion.HomeDeLaConexion!.Causa.Should().Be(CapturaHome.CausaDistintos);
            _ = segundo.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = segundo.Aviso.Should().Contain("dos directorios distintos");
        }

        // '~' en una escritura, con los canales exec en el directorio de la cuenta y el shell de login sin él (su perfil cambia
        // HOME): no se escribe ni se valida nada en el directorio de la cuenta. Antes se medía por un canal exec, la ruta quedaba
        // absoluta y el shell la escribía aunque la conexión ya no tuviera directorio de partida.
        [Fact]
        public async Task TildeEnEscritura_ConElShellDeLoginSinHome_NoEscribeNada()
        {
            // Arrange
            FabricaFalsa fabrica = new(comando => FabricaFalsa.IdBloqueHome(comando) is { } id
                ? new RespuestaFalsa(FabricaFalsa.BloqueHome(id, Home, Home), 0, IsSinMarcaLectura: true)
                : new RespuestaFalsa("ok\n", 0))
            { HomeShell = null, HomeLogin = "/otro" };
            OpcionesNativeSsh opciones = Opciones();
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);

            // Act
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync("servidor", "~/archivo.txt", "datos"));
            Exception? cwd = await Record.ExceptionAsync(() => h.FijarDirectorioAsync("servidor", "~/sub"));

            // Assert
            _ = escritura.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("'~' es el directorio de la cuenta y el directorio de la cuenta en passwd").And.EndWith(SesionShell.TextoRecuperacionSinHome);
            _ = cwd.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha fijado el directorio de trabajo: '~/sub' empieza por '~', el directorio de la cuenta: el directorio de la cuenta en passwd");
            _ = fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("/home/ana/archivo.txt", StringComparison.Ordinal) || c.Contains("/home/ana/sub", StringComparison.Ordinal));
        }

        // Lo mismo cuando un canal exec ya midió el directorio de la cuenta antes (una lectura con '~'): la escritura se expande
        // con él, pero el shell que se abre para hacerla no lo tiene, y la petición no se envía.
        [Fact]
        public async Task TildeEnEscritura_MedidaAntesPorUnCanal_ElShellSinHomeNoLaRecibe()
        {
            // Arrange
            FabricaFalsa fabrica = new(comando => FabricaFalsa.IdBloqueHome(comando) is { } id
                ? new RespuestaFalsa(FabricaFalsa.BloqueHome(id, Home, Home), 0, IsSinMarcaLectura: true)
                : MetadatosFalsos.IsScript(comando) ? MetadatosFalsos.Responder(comando, _ => ("NO_EXISTE\n", 0))
                : new RespuestaFalsa("ok\n", 0))
            { HomeShell = null, HomeLogin = "/otro" };
            OpcionesNativeSsh opciones = Opciones();
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);
            _ = await Record.ExceptionAsync(() => h.LeerArchivoAsync("servidor", "~/x.txt"));
            _ = gestor.ObtenerSesion("servidor").HomeDeLaConexion!.Directorio.Should().Be(Home);

            // Act
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync("servidor", "~/archivo.txt", "datos"));

            // Assert
            _ = escritura.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("la ruta se resolvió con el directorio de partida de la conexión («/home/ana»), y el shell que la iba a ejecutar ya no lo tiene: el directorio de la cuenta en passwd");
            _ = fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("/home/ana/archivo.txt", StringComparison.Ordinal));
        }

        // Con un ~/.bashrc que hace salir a todo comando sin terminal, el error de los canales exec dice que ssh_write_file
        // repara ~/.bashrc: con '~' tiene que poder hacerlo (mide el directorio por el shell, que sí arranca).
        [Fact]
        public async Task TildeEnEscritura_ConCanalesExecQueNoArrancan_EscribePorElShell()
        {
            // Arrange
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa(string.Empty, 0, IsSinPrograma: true));
            OpcionesNativeSsh opciones = Opciones();
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);

            // Act
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync("servidor", "~/.bashrc", "# arreglado\n", overwrite: true));

            // Assert
            _ = (escritura?.Message ?? string.Empty).Should().NotContain("terminó antes de ejecutar la orden de native_ssh");
            _ = fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains("/home/ana/.bashrc", StringComparison.Ordinal));
        }

        // La dirección de la conexión es de solo lectura (el nombre no lo es): '~' en una escritura no abre ningún canal exec
        // para medirlo antes de que se rechace.
        [Fact]
        public async Task TildeEnEscritura_ConexionDeSoloLectura_NoAbreCanalesAntesDelRechazo()
        {
            // Arrange
            FabricaFalsa fabrica = new(comando => FabricaFalsa.IdBloqueHome(comando) is { } id
                ? new RespuestaFalsa(FabricaFalsa.BloqueHome(id, Home, Home), 0, IsSinMarcaLectura: true)
                : new RespuestaFalsa("ok\n", 0))
            { DireccionRemota = _ => IPAddress.Parse("10.0.0.5") };
            static Task<IPAddress[]> Resolver(string nombre, CancellationToken _) => nombre == "ventana.ejemplo"
                ? Task.FromResult(new[] { IPAddress.Parse("10.0.0.7") })
                : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
            _ = DestinosSoloLectura.TryParsear("10.0.0.5", out DestinosSoloLectura soloLectura, out string? error, Resolver).Should().BeTrue(error);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = soloLectura };
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);

            // Act
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync("ventana.ejemplo", "~/x.txt", "hola"));

            // Assert
            _ = escritura.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("solo lectura");
            _ = fabrica.Ultima!.ComandosExec.Should().BeEmpty();
        }

        // ssh_logs de podman en un destino escribible por el nombre cuya conexión va a una dirección de solo lectura, sin el
        // directorio de partida medido: se rechaza sin abrir ningún canal (tampoco el que mediría el directorio de partida).
        [Fact]
        public async Task LogsDePodman_ConexionDeSoloLectura_NoAbreCanalesAntesDelRechazo()
        {
            // Arrange
            FabricaFalsa fabrica = new(comando => FabricaFalsa.IdBloqueHome(comando) is { } id
                ? new RespuestaFalsa(FabricaFalsa.BloqueHome(id, Home, Home), 0, IsSinMarcaLectura: true)
                : new RespuestaFalsa("ok\n", 0))
            { DireccionRemota = _ => IPAddress.Parse("10.0.0.5") };
            static Task<IPAddress[]> Resolver(string nombre, CancellationToken _) => nombre == "ventana.ejemplo"
                ? Task.FromResult(new[] { IPAddress.Parse("10.0.0.7") })
                : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
            _ = DestinosSoloLectura.TryParsear("10.0.0.5", out DestinosSoloLectura soloLectura, out string? error, Resolver).Should().BeTrue(error);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = soloLectura };
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);

            // Act
            Exception? logs = await Record.ExceptionAsync(() => h.LeerLogsAsync("ventana.ejemplo", "podman", "web"));

            // Assert
            _ = logs.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("La fuente podman se rechaza").And.Contain("No se ha enviado nada");
            _ = (fabrica.Ultima?.ComandosExec.Count ?? 0).Should().Be(0);
        }

        // ssh_info, tras perder la conexión su directorio de partida, no repite el que guardó, y la sección del shell no dice
        // «directorio de trabajo $HOME» si no lo hay.
        [Fact]
        public async Task Info_TrasPerderElDirectorioDePartida_DiceQueNoHay()
        {
            // Arrange
            static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
            FabricaFalsa fabrica = new(comando => FabricaFalsa.IdBloqueHome(comando) is { } id
                ? new RespuestaFalsa(FabricaFalsa.BloqueHome(id, Home, Home), 0, IsSinMarcaLectura: true)
                : comando.Contains("v fin si", StringComparison.Ordinal)
                ? new RespuestaFalsa($"os={B64("Linux")}\nnucleo={B64("6.0")}\narquitectura={B64("x86_64")}\nshell={B64("/bin/bash")}\nbash={B64("5.2")}\nusuario={B64("ana")}\ntimeout={B64("si")}\nfin={B64("si")}\n", 0)
                : new RespuestaFalsa("ok\n", 0))
            { HuellaHost = "ssh-ed25519 SHA256:prueba" };
            OpcionesNativeSsh opciones = Opciones();
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);
            _ = await h.EjecutarAsync("servidor", "true", 10, 10).ComoComando();
            _ = await h.InformarHerramientaAsync("servidor", detalle: true);
            SesionShell sesion = gestor.ObtenerSesion("servidor");
            _ = sesion.FijarHomeDeLaConexion(new CapturaHome("/otro/home", "/otro/home", IsDelCanal: true), fabrica.Ultima!);

            // Act
            string guardada = await h.InformarHerramientaAsync("servidor", detalle: true);
            string refrescada = await h.InformarHerramientaAsync("servidor", refresh: true, detalle: true);

            // Assert
            foreach (string info in (string[])[guardada, refrescada])
            {
                _ = info.Should().Contain("$HOME: ninguno").And.NotContain("$HOME «/home/ana»").And.Contain("la conexión sigue sin él hasta ssh_disconnect, ni ssh_reset_shell lo restaura");
                _ = info.Should().NotContain("directorio de trabajo $HOME");
            }
        }

        // Una lectura relativa mide el directorio de partida por un canal exec en la conexión A; A cae antes de que esa medida
        // se guarde, otra llamada reconecta (B) y el shell de B mide «sin directorio», que se queda hasta ssh_disconnect.
        // Cuando por fin llega la medida de A, no cuenta: ni sustituye a la de B (la lectura relativa siguiente, en B, falla
        // cerrada en vez de leer en el directorio que mida un canal exec de B), ni la lectura que la pidió lee en B con el
        // directorio de A.
        [Fact]
        public async Task MedidaTardiaDeUnaConexionSustituida_NoDeshaceLaDeLaVigente()
        {
            // Arrange
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("contenido\n", 0));
            using SemaphoreSlim barrera = new(0);
            fabrica.BloqueoExec = barrera;
            OpcionesNativeSsh opciones = Opciones();
            await using GestorSesiones gestor = Gestor(fabrica, opciones);
            HerramientasSsh h = new(gestor, opciones);
            Task<string> lecturaA = h.LeerArchivoAsync("servidor", "archivo.txt", 1, 3);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima is not null && gestor.ListarSesiones().Length == 1 && gestor.ObtenerSesion("servidor").CanalesExecActivos > 0, TimeSpan.FromSeconds(20));
            SesionShell sesion = gestor.ObtenerSesion("servidor");
            ConexionFalsa a = fabrica.Ultima!;
            fabrica.BloqueoExec = null;
            fabrica.HomeShell = null;
            fabrica.HomeLogin = "/otro";
            a.Caer();
            // Reconecta (B); el comando falla cerrado porque el shell de B no tiene directorio de partida: es lo que se mide.
            ResultadoComando enB = await h.EjecutarAsync("servidor", "true", 10, 10).ComoComando();
            ConexionFalsa b = fabrica.Ultima!;
            b.HomeShell = Home;
            b.HomeLogin = Home;

            // Act
            _ = barrera.Release();
            Exception? errorA = await Record.ExceptionAsync(() => lecturaA);
            Exception? errorB = await Record.ExceptionAsync(() => h.LeerArchivoAsync("servidor", "archivo.txt", 1, 3));

            // Assert
            _ = ReferenceEquals(a, b).Should().BeFalse();
            _ = enB.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = sesion.HomeDeLaConexion.Should().NotBeNull();
            _ = sesion.HomeDeLaConexion!.Directorio.Should().BeNull("la conexión vigente sigue sin directorio de partida hasta ssh_disconnect");
            _ = errorA.Should().BeOfType<NativeSshException>("la medida de A ya no es la de la conexión en que se leería");
            _ = errorB.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("ssh_disconnect");
        }
    }
}

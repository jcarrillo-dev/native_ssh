using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using FluentAssertions;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Archivos
{
    // Herramientas de archivo contra el sshd local: lo que depende del shell real (enlaces, permisos, tiempos...).
    [Collection(ColeccionSshdAislado.Nombre)]
    [Trait("Categoria", "Integracion")]
    // IAsyncLifetime (no IAsyncDisposable): es lo que xUnit v2 invoca al terminar cada prueba.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed partial class HerramientasArchivoIntegracionTests : IAsyncLifetime
    {
        private readonly SshdLocal _sshd;
        private readonly string _directorio = Path.Combine(Path.GetTempPath(), $"ns_archivos_{Guid.NewGuid():N}");
        private readonly GestorSesiones _gestor;
        private readonly FabricaMedidora _fabrica;

        // Los comandos falsos (SustituirComandoAsync) anotan aquí su pid al arrancar: las pruebas los localizan por él, no
        // buscándolos por su línea de órdenes en toda la máquina. No se matan al terminar: solo se leen. El fichero va fuera
        // del directorio de la prueba, cuyo contenido comprueban las pruebas.
        private readonly ProcesosAnotados _falsos = new();

        // Los programas que sustituye la prueba (SustituirComandoAsync) y su sudo, en un directorio de stubs propio
        // (ArnesProgramas): sudo=true lanza el sudo de ahí (el que falla, o el simulado de SimularSudoAsync), nunca el del
        // sistema, y el lanzador de las herramientas usa el PATH que la prueba puso en el shell (ProgramasPrueba.PathProcesos).
        private readonly string _programas = ArnesProgramas.NuevoDirectorio();
        private readonly ProgramasPrueba _programasPrueba;

        public HerramientasArchivoIntegracionTests(SshdLocalAislado aislado)
        {
            SshdLocal sshd = aislado.Sshd;
            _sshd = sshd;
            _ = Directory.CreateDirectory(_directorio);
            _programasPrueba = ArnesProgramas.Para(_programas);
            OpcionesNativeSsh opciones = sshd.Opciones() with { ProgramasPrueba = _programasPrueba };
            _fabrica = new FabricaMedidora(sshd.Fabrica(opciones));
            _gestor = new GestorSesiones(
                _fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
        }

        // Con un servidor sin /proc (SinProcAsync), las pruebas van a él.
        private Action? _cerrarSinProc;
        private GestorSesiones? _gestorSinProc;

        private string? DestinoSinProc { get; set; }

        private string Destino => DestinoSinProc ?? _sshd.Destino.Clave;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            await _gestor.DisposeAsync();
            if (_gestorSinProc is not null)
                await _gestorSinProc.DisposeAsync();
            _cerrarSinProc?.Invoke();
            File.Delete(_falsos.Fichero);
            File.Delete(FicheroPadres);
            // Los temporales que los scripts de esta prueba crearon fuera de su directorio (en el /tmp de la sesión) y siguen
            // ahí: son suyos (los anotó su mktemp) y se borran uno a uno, por su nombre.
            foreach (string temporal in TemporalesFuera())
                File.Delete(temporal);
            Directory.Delete(_programas, recursive: true);
            if (!Directory.Exists(_directorio))
                return;

            // Las pruebas de sudo dejan directorios 0000 (sin devolver los permisos no se podrían borrar) y archivos de
            // otros uid, que solo puede borrar el "root" de la simulación.
            try
            {
                _ = Bash($"chmod -R u+rwx '{_directorio}' 2>/dev/null");
                Directory.Delete(_directorio, recursive: true);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _ = SudoSimulado.ComoRoot("rm -rf -- \"$1\"", _directorio);
            }
        }

        private HerramientasSsh Herramientas(OpcionesNativeSsh? opciones = null, TimeSpan? timeout = null) =>
            new(_gestor, opciones ?? _sshd.Opciones()) { TimeoutForzado = timeout };

        private string Ruta(string nombre) => Path.Combine(_directorio, nombre);

        // Un programa sustituido por la prueba (SustituirComandoAsync), en su directorio de stubs.
        private string Programa(string nombre) => Path.Combine(_programas, nombre);

        // Un socket UNIX escuchando en 'ruta'. La dirección de un socket UNIX admite como mucho 108 bytes y el directorio
        // de la prueba, bajo TMPDIR, puede pasar de ahí: se enlaza a través de un enlace simbólico corto en /tmp al
        // directorio de 'ruta' (bind lo resuelve) y el socket queda en 'ruta'; el enlace se borra en cuanto existe.
        private static Socket CrearSocket(string ruta)
        {
            string enlace = Path.Combine("/tmp", $"ns_s_{Guid.NewGuid():N}");
            _ = Directory.CreateSymbolicLink(enlace, Path.GetDirectoryName(ruta)!);
            Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                socket.Bind(new UnixDomainSocketEndPoint(Path.Combine(enlace, Path.GetFileName(ruta))));
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
            finally
            {
                File.Delete(enlace);
            }
        }

        private static string Bash(string comando)
        {
            ProcessStartInfo inicio = new("bash", ["-c", comando]) { RedirectStandardOutput = true };
            using Process proceso = Process.Start(inicio)!;
            string salida = proceso.StandardOutput.ReadToEnd();
            proceso.WaitForExit();
            return salida.Trim();
        }

        // ssh_search sobre una FIFO sin escritor se bloquea hasta su plazo: error de tiempo agotado, el lector remoto no
        // queda huérfano y las herramientas siguen funcionando.
        [Fact]
        public async Task Buscar_BloqueadoEnUnaFifo_LanzaTiempoAgotadoYNoDejaElLectorHuerfano()
        {
            // Arrange
            string fifo = Ruta("fifo");
            _ = Bash($"mkfifo '{fifo}'");
            string normal = Ruta("normal.txt");
            await File.WriteAllTextAsync(normal, "uno\n");
            HerramientasSsh herramientas = Herramientas(timeout: TimeSpan.FromSeconds(1));

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.BuscarAsync(Destino, "x", fifo))
                .Should().ThrowAsync<NativeSshException>()).Which;
            string siguiente = await herramientas.LeerArchivoAsync(Destino, normal);

            // Assert
            _ = error.Message.Should().Contain("tiempo agotado");
            _ = siguiente.Should().Be("[Líneas 1-1 de 1]\nuno\n");

            // Y el lector remoto no queda huérfano: sin lector, abrir la FIFO para escribir no termina (timeout = 124).
            await EsperasPrueba.EsperarHastaAsync(() => Bash($"timeout 0.5 bash -c \"echo x > '{fifo}'\"; echo $?") == "124", TimeSpan.FromSeconds(10));
        }

        // Una FIFO, un socket o un dispositivo no se leen: error al momento en lugar de esperar al plazo (una FIFO sin
        // escritor) o de devolver un contenido que no es el de un archivo (/dev/null, /dev/zero).
        [Theory]
        [InlineData("fifo")]
        [InlineData("enlace_fifo")]
        [InlineData("socket")]
        [InlineData("/dev/null")]
        [InlineData("/dev/zero")]
        public async Task LeerArchivo_DestinoQueNoEsUnArchivoRegular_FallaAlMomento(string destino)
        {
            // Arrange
            _ = Bash($"mkfifo '{Ruta("fifo")}'");
            _ = File.CreateSymbolicLink(Ruta("enlace_fifo"), "fifo");
            using Socket socket = CrearSocket(Ruta("socket"));
            string ruta = destino.StartsWith('/') ? destino : Ruta(destino);
            HerramientasSsh herramientas = Herramientas(timeout: TimeSpan.FromSeconds(20));
            Stopwatch cronometro = Stopwatch.StartNew();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.LeerArchivoAsync(Destino, ruta))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"Error: {ruta} no es un archivo regular (es una FIFO, un socket o un dispositivo): no se lee.");
            _ = cronometro.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        }

        // Los archivos de /proc y /sys son regulares aunque su tamaño no sea el de su contenido (0 en /proc, 4096 en /sys):
        // se leen.
        [Theory]
        [InlineData("/proc/version", "0")]
        [InlineData("/proc/sys/kernel/ostype", "0")]
        [InlineData("/sys/class/net/lo/mtu", "4096")]
        public async Task LeerArchivo_ArchivoDeProcOSys_SeLee(string ruta, string tamano)
        {
            // Arrange
            string esperado = await File.ReadAllTextAsync(ruta);
            HerramientasSsh herramientas = Herramientas();

            // Act
            string leido = await herramientas.LeerArchivoAsync(Destino, ruta);

            // Assert
            _ = Bash($"stat -c %s '{ruta}'").Should().Be(tamano);
            _ = leido.Should().Be($"[Líneas 1-1 de 1]\n{esperado}");
        }

        // El tipo de ssh_stat es uno de unos valores fijos, el mismo en cualquier servidor e idioma (no el texto traducido
        // de 'stat').
        [Fact]
        public async Task ConsultarMetadatos_Tipo_EsUnValorFijoParaCadaClaseDeArchivo()
        {
            // Arrange
            await File.WriteAllTextAsync(Ruta("archivo.txt"), "x");
            await File.WriteAllTextAsync(Ruta("vacio.txt"), string.Empty);
            _ = Directory.CreateDirectory(Ruta("directorio"));
            _ = File.CreateSymbolicLink(Ruta("enlace"), "archivo.txt");
            _ = Bash($"mkfifo '{Ruta("fifo")}'");
            using Socket socket = CrearSocket(Ruta("socket"));
            string bloques = Bash("find /dev -maxdepth 1 -type b 2>/dev/null | head -n 1");
            Dictionary<string, string> esperados = new()
            {
                [Ruta("archivo.txt")] = "archivo regular",
                [Ruta("vacio.txt")] = "archivo regular",
                [Ruta("directorio")] = "directorio",
                [Ruta("enlace")] = "enlace simbólico",
                [Ruta("fifo")] = "fifo",
                [Ruta("socket")] = "socket",
                ["/dev/null"] = "dispositivo de caracteres",
            };
            if (bloques.Length > 0)
                esperados[bloques] = "dispositivo de bloques";
            HerramientasSsh herramientas = Herramientas();

            // Act
            Dictionary<string, string?> tipos = [];
            foreach (string ruta in esperados.Keys)
                tipos[ruta] = (await herramientas.ConsultarMetadatosAsync(Destino, ruta)).Tipo;

            // Assert
            _ = tipos.Should().Equal(esperados.ToDictionary(par => par.Key, par => (string?)par.Value));
        }

        [Fact]
        public async Task ReemplazarContenido_ArchivoMayorQueElMaximoEditable_SeRechazaSinTocarlo()
        {
            // Arrange: una línea de más del límite (773 184 bytes con el máximo por defecto).
            string archivo = Ruta("grande.txt");
            string contenido = "objetivo\n" + new string('x', 800_000) + "\n";
            await File.WriteAllTextAsync(archivo, contenido);
            DateTime modificado = File.GetLastWriteTimeUtc(archivo);
            HerramientasSsh herramientas = Herramientas();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "objetivo", "cambiado", 1, 1))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("supera el máximo editable");
            _ = error.Message.Should().Contain("773184");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be(contenido);
            _ = File.GetLastWriteTimeUtc(archivo).Should().Be(modificado);
            _ = Directory.GetFiles(_directorio).Should().ContainSingle();
        }

        [Fact]
        public async Task LeerArchivo_RangoCuyaSalidaSuperaElMaximo_LanzaErrorSinDevolverLaCola()
        {
            // Arrange: 2 000 líneas de 1 000 bytes = 2 MB > 1 MiB por petición.
            string archivo = Ruta("largo.txt");
            await File.WriteAllLinesAsync(archivo, Enumerable.Range(1, 2000).Select(i => $"{i:D6}" + new string('y', 993)));
            HerramientasSsh herramientas = Herramientas();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.LeerArchivoAsync(Destino, archivo, 1, 2000))
                .Should().ThrowAsync<NativeSshException>()).Which;
            string parcial = await herramientas.LeerArchivoAsync(Destino, archivo, 1999, 2000);

            // Assert
            _ = error.Message.Should().Contain("superó el máximo");
            _ = parcial.Should().StartWith("[Líneas 1999-2000 de 2000]\n001999");
        }

        [Fact]
        public async Task BuscarFindYListar_ResultadosAcotadosEnElServidorConAvisoDeLimite()
        {
            // Arrange: 300 archivos con una coincidencia cada uno y 300 subdirectorios.
            for (int i = 0; i < 300; i++)
            {
                await File.WriteAllTextAsync(Ruta($"a{i:D3}.txt"), "coincidencia_acotada\n");
                _ = Directory.CreateDirectory(Ruta($"d{i:D3}"));
            }

            HerramientasSsh herramientas = Herramientas();

            // Act
            string busqueda = await herramientas.BuscarAsync(Destino, "coincidencia_acotada", _directorio, maxResultados: 5);
            long bytesBusqueda = _fabrica.UltimosBytes("__NS_MOTOR_");
            string nombres = await herramientas.BuscarPorNombreAsync(Destino, "a*.txt", _directorio, maxResultados: 5);
            long bytesNombres = _fabrica.UltimosBytes("-name 'a*.txt'");
            string listado = await herramientas.ListarDirectoriosAsync(Destino, _directorio, profundidadMax: 1, maxResultados: 5);
            long bytesListado = _fabrica.UltimosBytes("-type d -print");

            // Assert: llegan como mucho limite + 1 líneas y se sigue avisando del límite.
            _ = busqueda.Should().Contain("[Límite alcanzado: se muestran 5 coincidencias");
            _ = busqueda.Split('\n').Count(l => l.Contains("coincidencia_acotada", StringComparison.Ordinal) && !l.StartsWith('[')).Should().Be(5);
            _ = bytesBusqueda.Should().BeLessThan(6 * 200);
            _ = nombres.Should().StartWith("a000.txt\na001.txt\na002.txt\na003.txt\na004.txt\n\n[Límite alcanzado: se muestran 5 resultados");
            _ = bytesNombres.Should().BeLessThan(6 * 20);
            _ = listado.Should().StartWith("d000\nd001\nd002\nd003\nd004\n\n[Límite alcanzado: se muestran 5 directorios");
            _ = bytesListado.Should().BeLessThan(6 * 20);
        }

        [Fact]
        public async Task Buscar_PatronPcre_EncuentraDigitosEIndicaElMotor()
        {
            // Arrange: con grep -E, '\d+' no encuentra nada (en ERE '\d' no es un dígito).
            await File.WriteAllTextAsync(Ruta("numeros.txt"), "valor 123\ntexto\n");
            HerramientasSsh herramientas = Herramientas();

            // Act
            string resultado = await herramientas.BuscarAsync(Destino, @"\d+", _directorio);

            // Assert
            _ = resultado.Should().StartWith($"{Ruta("numeros.txt")}:1:valor 123\n\n[motor: ");
            _ = resultado.Should().ContainAny("[motor: rg]", "[motor: grep -P]");
        }

        [Fact]
        public async Task LeerArchivo_InicioNegativo_DevuelveLasUltimasLineasConLaMismaCabecera()
        {
            // Arrange
            string archivo = Ruta("diez.txt");
            await File.WriteAllLinesAsync(archivo, Enumerable.Range(1, 10).Select(i => $"l{i}"));
            string vacio = Ruta("vacio.txt");
            await File.WriteAllTextAsync(vacio, string.Empty);
            string sinSalto = Ruta("sin_salto.txt");
            await File.WriteAllTextAsync(sinSalto, "a\nb\nc");
            HerramientasSsh herramientas = Herramientas();

            // Act
            string ultimas = await herramientas.LeerArchivoAsync(Destino, archivo, -3);
            string todas = await herramientas.LeerArchivoAsync(Destino, archivo, -20);
            string deVacio = await herramientas.LeerArchivoAsync(Destino, vacio, -5);
            string finSinSalto = await herramientas.LeerArchivoAsync(Destino, sinSalto, -2);
            string completoSinSalto = await herramientas.LeerArchivoAsync(Destino, sinSalto);

            // Assert
            _ = ultimas.Should().Be("[Líneas 8-10 de 10]\nl8\nl9\nl10\n");
            _ = todas.Should().Be("[Líneas 1-10 de 10]\n" + string.Concat(Enumerable.Range(1, 10).Select(i => $"l{i}\n")));
            _ = deVacio.Should().Be("[Líneas 0-0 de 0]\n");
            _ = finSinSalto.Should().Be("[Líneas 2-3 de 3]\nb\nc");
            _ = completoSinSalto.Should().Be("[Líneas 1-3 de 3]\na\nb\nc");
        }

        [Fact]
        public async Task ConsultarMetadatos_DevuelvePropietarioGrupoYDestinoDeEnlace()
        {
            // Arrange
            string archivo = Ruta("real.txt");
            await File.WriteAllTextAsync(archivo, "x");
            string enlace = Ruta("enlace.txt");
            _ = File.CreateSymbolicLink(enlace, archivo);
            string grupo = Bash("id -gn");
            HerramientasSsh herramientas = Herramientas();

            // Act
            ResultadoMetadatos real = await herramientas.ConsultarMetadatosAsync(Destino, archivo);
            ResultadoMetadatos deEnlace = await herramientas.ConsultarMetadatosAsync(Destino, enlace);

            // Assert
            _ = real.Propietario.Should().Be(Environment.UserName);
            _ = real.Grupo.Should().Be(grupo);
            _ = real.DestinoEnlace.Should().BeNull();
            _ = deEnlace.DestinoEnlace.Should().Be(archivo);
            _ = deEnlace.Propietario.Should().Be(Environment.UserName);
        }

        [Fact]
        public async Task ReemplazarContenido_ArchivoNoUtf8_SeRechazaSinTocarlo()
        {
            // Arrange: Latin-1 ('é' = 0xE9), inválido en UTF-8.
            string archivo = Ruta("latin1.txt");
            byte[] original = [.. "caf"u8, 0xE9, .. "\nsegunda\n"u8];
            await File.WriteAllBytesAsync(archivo, original);
            HerramientasSsh herramientas = Herramientas();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "segunda", "otra", 1, 2))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("UTF-8");
            _ = (await File.ReadAllBytesAsync(archivo)).Should().Equal(original);
        }

        // Sustituye un comando del servidor en el shell persistente (PATH exportado) para forzar casos difíciles. El falso
        // anota al arrancar su pid y, en FicheroPadres, su grupo, su instante de arranque, el pid de su padre (el script que lo
        // lanzó, vivo en ese momento) y el instante de este, y su nombre: las señales al script salen de ahí (ScriptDelFalso),
        // no de un 'ps -o ppid=' en el momento de señalar, que con el script ya muerto da el subreaper. En una subshell: no
        // toca las variables ni los argumentos del falso.
        private async Task SustituirComandoAsync(HerramientasSsh herramientas, string nombre, string script)
        {
            ArnesProgramas.Sustituir(_programas, nombre, $"#!/bin/bash\n{{ echo p $$ >> '{_falsos.Fichero}'; }} 2>/dev/null\n( l=; read -r l < /proc/$$/stat && l=${{l##*) }} && set -- $l && yo=\"$3 ${{20}}\" && read -r l < \"/proc/$PPID/stat\" && l=${{l##*) }} && set -- $l && echo \"$$ $yo $PPID ${{20}} {nombre}\" >> '{FicheroPadres}' ) 2>/dev/null\n{script}\n");
            await FijarPathAsync(herramientas, $"export PATH='{_programas}':\"$PATH\"");
        }

        // Donde los falsos anotan al arrancar su grupo y su padre (SustituirComandoAsync).
        private string FicheroPadres => _falsos.Fichero + ".padres";

        // El último falso 'nombre' que arrancó y lo que anotó: él (con su grupo) y su padre, el script, que tiene que ser un
        // bash. Sin anotación, la prueba falla con el motivo y no se manda nada.
        private (SenalesComprobadas.Proceso Falso, int Grupo, SenalesComprobadas.Proceso Script) ScriptDelFalso(string nombre)
        {
            string[] lineas = File.Exists(FicheroPadres) ? File.ReadAllLines(FicheroPadres) : [];
            string linea = lineas.LastOrDefault(l => l.EndsWith(" " + nombre, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"El falso '{nombre}' no anotó su padre en {FicheroPadres} (anotaciones: {string.Join(" | ", lineas)}): no se manda nada.");
            string[] c = linea.Split(' ');
            if (c.Length != 6)
                throw CamposPs.Diagnostico("línea del fichero de padres sin la forma '<pid> <grupo> <instante> <ppid> <instante del padre> <nombre>'", string.Empty, linea, string.Join('\n', lineas), FicheroPadres);
            int Entero(int i, string que) => CamposPs.Entero(c[i], que, linea, string.Join('\n', lineas), FicheroPadres);
            return (new SenalesComprobadas.Proceso(Entero(0, "pid del falso"), c[2], nombre), Entero(1, "grupo del falso"), new SenalesComprobadas.Proceso(Entero(3, "pid del script"), c[4], "bash"));
        }

        // Despierta al falso que espera en EsperaInterrumpible sin mandarle ninguna señal: una línea en su FIFO (abierta
        // en lectura y escritura, no se bloquea aunque ya no la lea nadie) y el falso termina con su 'exit 1'. Para soltar a
        // un falso huérfano (su script ya murió), que no desciende del maestro y no puede recibir una señal comprobada.
        private void SoltarEspera() => _ = Bash($"[ -p '{Ruta("espera")}' ] && exec 3<>'{Ruta("espera")}' && echo >&3");

        // Pone el PATH en el shell (lo que use ssh_exec) y el mismo, ya expandido, en los procesos limpios de las herramientas:
        // desde que el lanzador corre con 'env -i' y el PATH del login, un 'export PATH' en el shell ya no les llega.
        private async Task FijarPathAsync(HerramientasSsh herramientas, string export)
        {
            ResultadoComando fijado = await herramientas.EjecutarAsync(Destino, $"{export} && printf '%s' \"$PATH\"", esperarSegundos: 10).ComoComando();
            _ = fijado.CodigoSalida.Should().Be(0, fijado.Salida);
            _programasPrueba.PathProcesos = fijado.Salida;
        }

        private static string Stat(string ruta) => Bash($"stat -c '%a %G %i %h' -- '{ruta}'");

        // Donde el mktemp de la prueba anota cada ruta que crea (RegistrarTemporalesAsync).
        private string RegistroTemporales => Path.Combine(_programas, ".temporales");

        // Los scripts de las herramientas corren con el entorno vacío del lanzador (sin el TMPDIR del shell): sus temporales de
        // fuera del directorio del archivo van al /tmp de la sesión, que es de todas las pruebas a la vez. Para saber cuáles
        // son de esta, su mktemp anota cada ruta que crea y la devuelve igual. antes: órdenes de la prueba delante del mktemp
        // de verdad (p. ej. para hacerlo fallar con ciertas plantillas).
        private Task RegistrarTemporalesAsync(HerramientasSsh herramientas, string antes = ":") =>
            SustituirComandoAsync(herramientas, "mktemp", $"{antes}\nr=$(/usr/bin/mktemp \"$@\"); c=$?\n[ -n \"$r\" ] && printf '%s\\n' \"$r\" >> '{RegistroTemporales}' && printf '%s\\n' \"$r\"\nexit $c");

        // Las rutas que han creado los mktemp de los scripts de esta prueba.
        private string[] TemporalesRegistrados() => File.Exists(RegistroTemporales) ? File.ReadAllLines(RegistroTemporales) : [];

        // De ellas, las de fuera del directorio de la prueba.
        private string[] TemporalesFuera() => [.. TemporalesRegistrados().Where(t => !t.StartsWith(_directorio + "/", StringComparison.Ordinal))];

        // Ningún temporal de los scripts de la prueba queda fuera de su directorio. creadosFuera: los que tuvieron que crearse
        // en el /tmp de la sesión (por el principio de su nombre); sin ninguno, ni la copia de seguridad, ni el temporal de
        // la escritura, ni el fragmento de un anexado salieron del directorio del archivo.
        private void ComprobarSinRestosFuera(params string[] creadosFuera)
        {
            _ = TemporalesRegistrados().Should().NotBeEmpty("los mktemp de los scripts pasan por el de la prueba (si no, no vería nada)");
            string[] fuera = TemporalesFuera();
            foreach (string principio in creadosFuera)
                _ = fuera.Should().Contain(t => t.StartsWith("/tmp/" + principio, StringComparison.Ordinal), "el script creó en /tmp su {0}XXXXXX", principio);
            if (creadosFuera.Length == 0)
                _ = fuera.Where(t => Path.GetFileName(t).StartsWith(".ns_", StringComparison.Ordinal)).Should().BeEmpty("la copia de seguridad y los temporales van junto al archivo, no a /tmp");
            _ = fuera.Where(File.Exists).Should().BeEmpty("ningún temporal del script queda en el /tmp de la sesión");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Sobrescribir_EnlaceSimbolico_EscribeEnElDestinoYConservaElEnlace(bool isReplace)
        {
            // Arrange
            string real = Ruta("real.txt");
            await File.WriteAllTextAsync(real, "antes\n");
            string enlace = Ruta("enlace.txt");
            _ = File.CreateSymbolicLink(enlace, "real.txt");
            HerramientasSsh herramientas = Herramientas();

            // Act
            _ = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, enlace, "antes", "despues", 1, 1)
                : await herramientas.EscribirArchivoAsync(Destino, enlace, "despues\n", overwrite: true);

            // Assert
            _ = new FileInfo(enlace).LinkTarget.Should().Be("real.txt");
            _ = (await File.ReadAllTextAsync(real)).Should().Be("despues\n");
            _ = Directory.GetFiles(_directorio).Should().HaveCount(2);
        }

        [Theory]
        [InlineData("600", false)]
        [InlineData("755", false)]
        [InlineData("600", true)]
        [InlineData("755", true)]
        public async Task Sobrescribir_ConservaModoYGrupoDelOriginal(string modo, bool isReplace)
        {
            // Arrange: grupo secundario del usuario, distinto del primario que recibiría un archivo nuevo.
            string grupo = GrupoSecundario();
            string archivo = Ruta("modo.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            _ = Bash($"chmod {modo} '{archivo}' && chgrp '{grupo}' '{archivo}'");
            HerramientasSsh herramientas = Herramientas();

            // Act
            ResultadoEscritura resultado = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "antes", "despues", 1, 1)
                : await herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);

            // Assert
            _ = grupo.Should().NotBeEmpty();
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            _ = Stat(archivo).Should().StartWith($"{modo} {grupo} ");
            _ = resultado.IsAtomica.Should().BeTrue();
            _ = resultado.Mensaje.Should().NotContain("no atómica");
            _ = Directory.GetFiles(_directorio).Should().ContainSingle();
        }

        [Fact]
        public async Task Sobrescribir_ArchivoConEnlacesDuros_EscribeEnElSitioYAvisa()
        {
            // Arrange
            string archivo = Ruta("duro.txt");
            string otroNombre = Ruta("duro2.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            _ = Bash($"ln '{archivo}' '{otroNombre}'");
            string inodo = Stat(archivo).Split(' ')[2];
            HerramientasSsh herramientas = Herramientas();

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);

            // Assert
            _ = resultado.IsAtomica.Should().BeFalse();
            _ = resultado.Mensaje.Should().Contain("no atómica");
            _ = (await File.ReadAllTextAsync(otroNombre)).Should().Be("despues\n");
            _ = Stat(archivo).Split(' ')[2].Should().Be(inodo);
            _ = Directory.GetFiles(_directorio).Should().HaveCount(2);
        }

        // Sin sudo, el temporal no puede recibir el propietario de un archivo ajeno (cp lo ignora en silencio y stat lo
        // detecta): se escribe en el sitio, que conserva propietario, grupo, modo e inodo. Con los subuid de la simulación
        // de sudo el archivo es de verdad de otro uid y otro grupo (0666, para poder escribirlo); sin ellos se fuerza el
        // mismo camino con un 'stat' que da otro propietario al temporal.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Sobrescribir_SinPoderConservarElPropietario_EscribeEnElSitioYAvisa(bool isReplace)
        {
            // Arrange
            string archivo = Ruta("ajeno.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            HerramientasSsh herramientas = Herramientas();
            if (SudoSimulado.HasOtrosUsuarios)
                _ = SudoSimulado.ComoRoot("chown 1:2 -- \"$1\" && chmod 666 -- \"$1\"", archivo);
            else
                await SustituirComandoAsync(herramientas, "stat", "case \"$2 $4\" in '%u:%g:%a '*.tmp.*) echo '12345:12345:666'; exit 0 ;; esac\nexec /usr/bin/stat \"$@\"");
            string antes = Bash($"stat -c '%u:%g %a %i' -- '{archivo}'");

            // Act
            ResultadoEscritura resultado = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "antes", "despues", 1, 1)
                : await herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);

            // Assert
            _ = resultado.IsAtomica.Should().BeFalse();
            _ = resultado.Mensaje.Should().Contain("no atómica");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            _ = Bash($"stat -c '%u:%g %a %i' -- '{archivo}'").Should().Be(antes);
            _ = Directory.GetFiles(_directorio).Should().ContainSingle();
        }

        // La carrera se fuerza sustituyendo 'dirname', que se ejecuta después de comprobar que el archivo no existe.
        [Fact]
        public async Task EscribirSinSobrescribir_ArchivoCreadoDuranteLaEscritura_NoSeMachaca()
        {
            // Arrange
            string archivo = Ruta("carrera.txt");
            HerramientasSsh herramientas = Herramientas();
            await SustituirComandoAsync(herramientas, "dirname", $"[ -e '{archivo}' ] || printf 'ajeno' > '{archivo}'\nexec /usr/bin/dirname \"$@\"");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(Destino, archivo, "mio"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("ya existe");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("ajeno");
            _ = Directory.GetFiles(_directorio).Should().ContainSingle();
        }

        [Fact]
        public async Task EscribirSinSobrescribir_ArchivoNuevoConPermisosPorDefectoYEnlaceRotoNoSeSigue()
        {
            // Arrange
            string nuevo = Ruta("nuevo.txt");
            string enlaceRoto = Ruta("roto.txt");
            _ = File.CreateSymbolicLink(enlaceRoto, Ruta("no_existe.txt"));
            HerramientasSsh herramientas = Herramientas();
            string umask = Bash("umask");

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync(Destino, nuevo, "nuevo\n");
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(Destino, enlaceRoto, "x"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = resultado.Mensaje.Should().Contain("Archivo escrito correctamente");
            _ = resultado.Bytes.Should().Be(6);
            _ = (await File.ReadAllTextAsync(nuevo)).Should().Be("nuevo\n");
            _ = Stat(nuevo).Split(' ')[0].Should().Be(Convert.ToString(0x1B6 & ~Convert.ToInt32(umask, 8), 8));
            _ = error.Message.Should().Contain("ya existe");
            _ = File.Exists(Ruta("no_existe.txt")).Should().BeFalse();
            _ = Directory.GetFileSystemEntries(_directorio).Should().HaveCount(2);
        }

        // sudo sin contraseña simulado con un espacio de nombres de usuario (ver SudoSimulado): el "root" del espacio tiene
        // CAP_DAC_OVERRIDE sobre los archivos del usuario y, con sus subuid, sobre los de otros uid; atraviesa un directorio
        // 0000 o ajeno como root con sudo real. Los grupos secundarios del usuario no están mapeados (aparecen como 65534
        // y no se pueden asignar), así que con ellos se cae a la escritura en el sitio.
        // El sudo de la prueba (el del directorio de stubs, que es el que mide la sesión; nunca el del sistema), simulado.
        private async Task SimularSudoAsync(HerramientasSsh herramientas) =>
            await SustituirComandoAsync(herramientas, "sudo", SudoSimulado.Script);

        private static string GrupoSecundario() => Bash("id -Gn | tr ' ' '\\n' | grep -vx \"$(id -gn)\" | head -n 1");

        // Un certificado 0600/0640 root:ssl-cert en un directorio que el usuario no puede atravesar,
        // editado a través de un enlace con sudo=true. Las comprobaciones sin sudo veían "no existe".
        // Con el grupo primario (mapeado en la simulación) se recorre la rama atómica de producción: chown/chmod --reference
        // y mv como root. Con un grupo secundario la simulación no puede hacer chown y cae a la escritura en el sitio.
        [Theory]
        [InlineData("600", false, false)]
        [InlineData("600", false, true)]
        [InlineData("640", true, false)]
        [InlineData("640", true, true)]
        public async Task Sobrescribir_ConSudoEnDirectorioNoAtravesable_ConservaEnlaceModoYGrupo(string modo, bool isGrupoSecundario, bool isReplace)
        {
            // Arrange
            string grupo = isGrupoSecundario ? GrupoSecundario() : Bash("id -gn");
            string privado = Ruta("priv");
            _ = Directory.CreateDirectory(privado);
            string clave = Path.Combine(privado, "clave.pem");
            string enlace = Path.Combine(privado, "actual.pem");
            await File.WriteAllTextAsync(clave, "secreto\n");
            _ = File.CreateSymbolicLink(enlace, "clave.pem");
            _ = Bash($"chmod {modo} '{clave}' && chgrp '{grupo}' '{clave}' && chmod 000 '{privado}'");
            HerramientasSsh herramientas = Herramientas();
            await SimularSudoAsync(herramientas);

            // Act
            ResultadoEscritura resultado = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, enlace, "secreto", "nuevo", sudo: true)
                : await herramientas.EscribirArchivoAsync(Destino, enlace, "nuevo\n", overwrite: true, sudo: true);
            _ = Bash($"chmod 700 '{privado}'");

            // Assert: con el grupo secundario sin mapear la escritura puede ser en el sitio; lo que importa es conservarlo todo.
            _ = grupo.Should().NotBeEmpty();
            _ = resultado.Reemplazos.Should().Be(isReplace ? 1 : null);
            if (!isGrupoSecundario)
                _ = resultado.IsAtomica.Should().BeTrue();
            _ = new FileInfo(enlace).LinkTarget.Should().Be("clave.pem");
            _ = (await File.ReadAllTextAsync(clave)).Should().Be("nuevo\n");
            _ = Stat(clave).Should().StartWith($"{modo} {grupo} ");
            _ = Directory.GetFileSystemEntries(privado).Should().HaveCount(2);
        }

        [Fact]
        public async Task EscribirSinSobrescribir_ConSudoEnDirectorioNoAtravesable_DetectaQueYaExiste()
        {
            // Arrange
            string privado = Ruta("priv");
            _ = Directory.CreateDirectory(privado);
            string clave = Path.Combine(privado, "clave.pem");
            await File.WriteAllTextAsync(clave, "secreto\n");
            _ = Bash($"chmod 600 '{clave}' && chmod 000 '{privado}'");
            HerramientasSsh herramientas = Herramientas();
            await SimularSudoAsync(herramientas);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(Destino, clave, "otro\n", sudo: true))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = Bash($"chmod 700 '{privado}'");

            // Assert
            _ = error.Message.Should().Contain("ya existe");
            _ = (await File.ReadAllTextAsync(clave)).Should().Be("secreto\n");
            _ = Directory.GetFileSystemEntries(privado).Should().ContainSingle();
        }

        // Rama atómica con sudo sobre un archivo de OTRO usuario (con los subuid de la simulación; sin ellos, del propio
        // usuario): directorio ajeno 0700 que el usuario de las pruebas no puede atravesar y certificado 0640 de otro uid
        // y de un tercer grupo, con un atributo extendido, editado a través de una cadena de enlaces. Todo corre como root:
        // la escritura es atómica y conserva propietario, grupo, modo y atributo del certificado, los enlaces y el modo
        // del directorio.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Sobrescribir_ConSudoArchivoDeOtroUsuarioEnSuDirectorio_EsAtomicaYLoConservaTodo(bool isReplace)
        {
            // Arrange: dentro del espacio de nombres el usuario de las pruebas es 0; 1, 2 y 3 son uid y gid ajenos.
            bool isAjeno = SudoSimulado.HasOtrosUsuarios;
            string privado = Ruta("priv");
            _ = SudoSimulado.ComoRoot($"""
                set -e
                mkdir -- "$1"
                printf 'secreto\nlinea2\n' > "$1/clave.pem"
                ln -s clave.pem "$1/actual.pem"
                ln -s actual.pem "$1/cadena.pem"
                chown -h {(isAjeno ? "1:2" : "0:0")} -- "$1" "$1/clave.pem" "$1/actual.pem" "$1/cadena.pem"
                chgrp {(isAjeno ? "3" : "0")} -- "$1/clave.pem"
                chmod 640 -- "$1/clave.pem"
                setfattr -n user.marca -v valor -- "$1/clave.pem"
                chmod 700 -- "$1"
                """, privado);
            const string Inspeccion = "stat -c '%u:%g %a' -- \"$1/clave.pem\" \"$1\"; getfattr -n user.marca --only-values -- \"$1/clave.pem\"; echo; cat -- \"$1/clave.pem\"; readlink -- \"$1/actual.pem\" \"$1/cadena.pem\"; ls -A -- \"$1\"";
            string esperadoSinContenido = $"{(isAjeno ? "1:3" : "0:0")} 640\n{(isAjeno ? "1:2" : "0:0")} 700\nvalor\n";
            HerramientasSsh herramientas = Herramientas();
            await SimularSudoAsync(herramientas);

            // Act
            ResultadoEscritura resultado = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, Path.Combine(privado, "cadena.pem"), "secreto", "nuevo", sudo: true)
                : await herramientas.EscribirArchivoAsync(Destino, Path.Combine(privado, "cadena.pem"), "nuevo\nlinea2\n", overwrite: true, sudo: true);

            // Assert
            _ = resultado.IsAtomica.Should().BeTrue();
            _ = resultado.Reemplazos.Should().Be(isReplace ? 1 : null);
            _ = SudoSimulado.ComoRoot(Inspeccion, privado).Should().Be(esperadoSinContenido + "nuevo\nlinea2\nclave.pem\nactual.pem\nactual.pem\ncadena.pem\nclave.pem\n");
            if (isAjeno)
                _ = Bash($"ls '{privado}' >/dev/null 2>&1 && echo visible || echo invisible").Should().Be("invisible");
        }

        // $(...) quita los saltos de línea finales: un enlace a "victima\n" no debe acabar escribiendo en "victima".
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Sobrescribir_EnlaceADestinoQueTerminaEnSalto_NoTocaElArchivoSinSalto(bool isReplace)
        {
            // Arrange
            string victima = Ruta("victima");
            string conSalto = Ruta("victima\n");
            string enlace = Ruta("enlace");
            await File.WriteAllTextAsync(victima, "intacto\n");
            await File.WriteAllTextAsync(conSalto, "antes\n");
            _ = File.CreateSymbolicLink(enlace, "victima\n");
            HerramientasSsh herramientas = Herramientas();

            // Act
            _ = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, enlace, "antes", "nuevo")
                : await herramientas.EscribirArchivoAsync(Destino, enlace, "nuevo\n", overwrite: true);

            // Assert
            _ = (await File.ReadAllTextAsync(victima)).Should().Be("intacto\n");
            _ = (await File.ReadAllTextAsync(conSalto)).Should().Be("nuevo\n");
            _ = new FileInfo(enlace).LinkTarget.Should().Be("victima\n");
            _ = Directory.GetFileSystemEntries(_directorio).Should().HaveCount(3);
        }

        [Fact]
        public async Task ArchivoCuyoNombreTerminaEnSalto_SeCreaSobrescribeReemplazaYLeeSinPerderElSalto()
        {
            // Arrange
            string archivo = Ruta("salto_final\n");
            string enlace = Ruta("enlace_salto_final\n");
            HerramientasSsh herramientas = Herramientas();

            // Act
            _ = await herramientas.EscribirArchivoAsync(Destino, archivo, "uno\n");
            _ = await herramientas.EscribirArchivoAsync(Destino, archivo, "dos\n", overwrite: true);
            _ = await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "dos", "tres");
            string leido = await herramientas.LeerArchivoAsync(Destino, archivo, -1);
            _ = File.CreateSymbolicLink(enlace, "salto_final\n");
            _ = await herramientas.EscribirArchivoAsync(Destino, enlace, "cuatro\n", overwrite: true);
            ResultadoMetadatos metadatos = await herramientas.ConsultarMetadatosAsync(Destino, enlace);

            // Assert
            _ = leido.Should().Be("[Líneas 1-1 de 1]\ntres\n");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("cuatro\n");
            _ = new FileInfo(enlace).LinkTarget.Should().Be("salto_final\n");
            _ = metadatos.DestinoEnlace.Should().Be("salto_final\n");
            _ = Directory.GetFileSystemEntries(_directorio).Should().BeEquivalentTo([archivo, enlace]);
        }

        // dirname de "carpeta\n/archivo" es "carpeta\n": sin preservar el salto, el temporal se buscaría en "carpeta".
        [Fact]
        public async Task Sobrescribir_ArchivoEnDirectorioQueTerminaEnSalto_UsaEseDirectorio()
        {
            // Arrange
            string carpeta = Ruta("carpeta\n");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "archivo");
            await File.WriteAllTextAsync(archivo, "antes\n");
            HerramientasSsh herramientas = Herramientas();

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);

            // Assert
            _ = resultado.IsAtomica.Should().BeTrue();
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            _ = Directory.GetFileSystemEntries(_directorio).Should().ContainSingle();
            _ = Directory.GetFileSystemEntries(carpeta).Should().ContainSingle();
        }

        [Theory]
        [InlineData("a\nb")]
        [InlineData("termina_en_salto\n")]
        [InlineData("termina_en_retorno\r")]
        [InlineData(" espacios ")]
        public async Task ConsultarMetadatos_DestinoDeEnlaceConSaltosOEspacios_SeDevuelveExacto(string destinoEnlace)
        {
            // Arrange
            string enlace = Ruta("enlace");
            _ = File.CreateSymbolicLink(enlace, destinoEnlace);
            HerramientasSsh herramientas = Herramientas();

            // Act
            ResultadoMetadatos metadatos = await herramientas.ConsultarMetadatosAsync(Destino, enlace);

            // Assert
            _ = metadatos.Existe.Should().BeTrue();
            _ = metadatos.DestinoEnlace.Should().Be(destinoEnlace);
        }

        private static string AclYAtributos(string ruta) =>
            Bash($"getfacl -c -- '{ruta}' 2>&1; getfattr --absolute-names -d -m - -- '{ruta}' 2>&1 | grep -v '^# file:'");

        // Las ACL y los atributos extendidos se copian al temporal (cp --attributes-only) y se comprueban antes de renombrarlo
        // encima: la escritura es atómica y el archivo los conserva (con otro inodo).
        [Theory]
        [InlineData("acl", false)]
        [InlineData("acl", true)]
        [InlineData("xattr", false)]
        [InlineData("xattr", true)]
        public async Task Sobrescribir_ArchivoConAclOAtributosExtendidos_LosCopiaAlTemporalYEsAtomica(string tipo, bool isReplace)
        {
            // Arrange
            string archivo = Ruta("con_atributos.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            bool isAcl = tipo == "acl";
            _ = Bash(isAcl
                ? $"chmod 640 '{archivo}' && setfacl -m u:nobody:r '{archivo}'"
                : $"setfattr -n user.marca -v valor '{archivo}'");
            string atributos = AclYAtributos(archivo);
            string stat = Stat(archivo);
            HerramientasSsh herramientas = Herramientas();

            // Act
            ResultadoEscritura resultado = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "antes", "despues")
                : await herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);

            // Assert: modo y grupo iguales; el inodo es el del temporal.
            _ = atributos.Should().Contain(isAcl ? "user:nobody:r--" : "user.marca=\"valor\"");
            _ = resultado.IsAtomica.Should().BeTrue();
            _ = resultado.Mensaje.Should().NotContain("no atómica");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            _ = AclYAtributos(archivo).Should().Be(atributos);
            _ = Stat(archivo).Split(' ')[..2].Should().Equal(stat.Split(' ')[..2]);
            _ = Stat(archivo).Split(' ')[2].Should().NotBe(stat.Split(' ')[2]);
            _ = Directory.GetFileSystemEntries(_directorio).Should().ContainSingle();
        }

        // El temporal hereda la ACL por defecto del directorio y cp no se la quita si el original no tiene: renombrarlo pondría
        // al archivo una ACL que no tenía. La comprobación lo detecta y se escribe en el sitio.
        [Fact]
        public async Task Sobrescribir_EnDirectorioConAclPorDefecto_NoAnadeAclAlArchivo()
        {
            // Arrange
            string carpeta = Ruta("con_acl_defecto");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "sin_acl.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            _ = Bash($"chmod 600 '{archivo}' && setfacl -d -m u:nobody:rw '{carpeta}'");
            string atributos = AclYAtributos(archivo);
            string stat = Stat(archivo);
            HerramientasSsh herramientas = Herramientas();

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);

            // Assert
            _ = atributos.Should().NotContain("nobody");
            _ = resultado.IsAtomica.Should().BeFalse();
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            _ = AclYAtributos(archivo).Should().Be(atributos);
            _ = Stat(archivo).Should().Be(stat);
            _ = Directory.GetFileSystemEntries(carpeta).Should().ContainSingle();
        }

        // Un mutante que sobrevivía: una espera fija de 20 s en lugar del timeout de la herramienta. Un comando de
        // ≈22 s con un timeout de 40 s debe completarse, tanto por el shell PTY (escritura) como por un canal exec (búsqueda).
        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task Herramientas_ComandoQueDuraMasDe20sSinSuperarSuTimeout_SeCompletan()
        {
            // Arrange
            string archivo = Ruta("lento.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            string fifo = Ruta("fifo_lenta");
            _ = Bash($"mkfifo '{fifo}'");
            HerramientasSsh herramientas = Herramientas(timeout: TimeSpan.FromSeconds(40));
            // mktemp solo lo usa el script de escritura (base64 -d también decodifica cada comando enviado al shell).
            string mktemp = Bash("command -v mktemp");
            await SustituirComandoAsync(herramientas, "mktemp", $"sleep 22\nexec '{mktemp}' \"$@\"");
            Stopwatch cronometro = Stopwatch.StartNew();

            // Act: la búsqueda lee la FIFO, que no recibe datos hasta pasados 22 s (con tope por si nadie la abre).
            Task escritorFifo = Task.Run(() => Bash($"sleep 22; timeout 60 bash -c \"echo coincidencia > '{fifo}'\""));
            Task<ResultadoEscritura> escritura = herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);
            Task<string> busqueda = herramientas.BuscarAsync(Destino, "coincidencia", fifo);
            await Task.WhenAll(escritura, busqueda, escritorFifo);
            TimeSpan duracion = cronometro.Elapsed;

            // Assert
            _ = duracion.Should().BeGreaterThan(TimeSpan.FromSeconds(21));
            _ = (await escritura).IsAtomica.Should().BeTrue();
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            _ = (await busqueda).Should().Contain(":1:coincidencia");
        }

        // overwrite=true sobrescribe un archivo de solo lectura propio (como 'cp' sobre él no podría): el temporal recibe
        // su modo y se renombra encima, así que sigue siendo de solo lectura.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Sobrescribir_ArchivoPropioDeSoloLectura_LoSobrescribeConservandoSuModo(bool isReplace)
        {
            // Arrange
            string archivo = Ruta("solo_lectura.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            _ = Bash($"chmod 444 '{archivo}'");
            HerramientasSsh herramientas = Herramientas();

            // Act
            ResultadoEscritura resultado = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "antes", "despues")
                : await herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);

            // Assert
            _ = resultado.IsAtomica.Should().BeTrue();
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            _ = Stat(archivo).Should().StartWith("444 ");
            _ = Directory.GetFileSystemEntries(_directorio).Should().ContainSingle();
        }

        // Un archivo de solo lectura que hay que sobrescribir en el sitio (aquí por tener un enlace duro) no se puede abrir
        // para escritura sin sudo: falla con un mensaje claro y sin tocarlo, en lugar de un "Permiso denegado".
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Sobrescribir_SoloLecturaQueHayQueEscribirEnElSitio_FallaSinTocarloConMensajeClaro(bool isReplace)
        {
            // Arrange
            string archivo = Ruta("solo_lectura.txt");
            string otroNombre = Ruta("solo_lectura_2.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            _ = Bash($"ln '{archivo}' '{otroNombre}' && chmod 444 '{archivo}'");
            string stat = Stat(archivo);
            HerramientasSsh herramientas = Herramientas();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => isReplace
                    ? herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "antes", "despues")
                    : herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("no tiene permiso de escritura").And.Contain("No se ha modificado");
            _ = (await File.ReadAllTextAsync(otroNombre)).Should().Be("antes\n");
            _ = Stat(archivo).Should().Be(stat);
            _ = Directory.GetFileSystemEntries(_directorio).Should().HaveCount(2);
        }

        // La lectura previa de ssh_replace_file_content va por el PTY, donde el stderr de sudo se mezcla con el
        // base64. Un aviso con caracteres ajenos al base64 hacía fallar la edición; uno de solo letras (múltiplo de 4 y
        // UTF-8 válido al decodificarlo, como "Info root") se colaba delante del contenido y se escribía en el archivo.
        [Theory]
        [InlineData("sudo: unable to resolve host xyz: Name or service not known")]
        [InlineData("Info root")]
        public async Task ReemplazarContenido_ConSudoQueAvisaPorStderr_EditaSoloElContenidoDelArchivo(string aviso)
        {
            // Arrange
            string archivo = Ruta("con_aviso.txt");
            await File.WriteAllTextAsync(archivo, "objetivo\nsegunda\n");
            HerramientasSsh herramientas = Herramientas();
            await SustituirComandoAsync(herramientas, "sudo", $"echo '{aviso}' >&2\nexec \"$@\"");

            // Act
            ResultadoEscritura resultado = await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "objetivo", "cambiado", sudo: true);

            // Assert
            _ = resultado.Reemplazos.Should().Be(1);
            _ = resultado.Bytes.Should().Be(17);
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("cambiado\nsegunda\n");
            _ = Directory.GetFiles(_directorio).Should().ContainSingle();
        }

        // Los marcadores y un aviso de sudo caben en el margen reservado: el archivo del tamaño máximo documentado
        // (773 184 bytes con el máximo por defecto) sigue siendo editable.
        [Fact]
        public async Task ReemplazarContenido_ArchivoDelTamanoMaximoEditableConAvisoDeSudo_SeEdita()
        {
            // Arrange
            string archivo = Ruta("limite.txt");
            string contenido = "objetivo\n" + new string('x', 773_184 - 10) + "\n";
            await File.WriteAllTextAsync(archivo, contenido);
            HerramientasSsh herramientas = Herramientas();
            await SustituirComandoAsync(herramientas, "sudo", "echo 'sudo: unable to resolve host xyz: Name or service not known' >&2\nexec \"$@\"");

            // Act
            ResultadoEscritura resultado = await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "objetivo", "cambiado", sudo: true);

            // Assert
            _ = new FileInfo(archivo).Length.Should().Be(773_184);
            _ = contenido.Length.Should().Be(773_184);
            _ = resultado.Reemplazos.Should().Be(1);
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("cambiado" + contenido["objetivo".Length..]);
        }
    }
}

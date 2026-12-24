using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Seguridad.Permisos;

namespace NativeSsh.Test.Seguridad.Permisos
{
    // SEC, punto 4: la excepción de WSL2, con un montaje simulado y una ACL de Windows inyectada (la prueba de verdad, en la
    // VM, es del tramo RH). En el disco de Windows sin 'metadata' cuentan las ACL, no los permisos de Linux (ficticios: 0777).
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed partial class PermisosArchivoWslTests : IDisposable
    {
        private const string Usuario = "S-1-5-21-1-2-3-1001";
        private const string Usuarios = "S-1-5-32-545";
        // El usuario de la VM en la que se capturó la salida real de AclWindows_Interpretar_SalidaRealDeWindows.
        private const string UsuarioVm = "S-1-5-21-2427020868-2960404695-1156007612-1000";
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_wsl_{Guid.NewGuid():N}")).FullName;
        private int _lecturasAcl;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        private static readonly PermisosArchivo.InfoMontaje SinMetadata = new("9p", IsWindows: true, HasMetadata: false);

        private string Archivo(int modo = 0x1FF)
        {
            string ruta = Path.Combine(_directorio, "f_" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(ruta, "x");
            File.SetUnixFileMode(ruta, (UnixFileMode)modo);
            return ruta;
        }

        private static PermisosArchivo.AclWindows Acl(params PermisosArchivo.ReglaAclWindows[] reglas) =>
            new(Usuario, Usuario, [new(true, Usuario, 0x1F01FF), new(true, "S-1-5-18", 0x1F01FF), .. reglas], @"C:\Users\ana\.ssh\id_ed25519", null);

        private readonly NativeSsh.Test.Utilidades.Falsos.RelojFalso _reloj = new();

        private PermisosArchivo Permisos(bool isWsl, PermisosArchivo.InfoMontaje? montaje, PermisosArchivo.AclWindows acl) => new()
        {
            IsWsl = isWsl,
            LeerMontaje = _ => montaje,
            LeerAcl = (_, _) =>
            {
                _lecturasAcl++;
                return acl;
            },
            Reloj = _reloj
        };

        [Fact]
        public void ClaveEnWindowsSinMetadata_ConAclPropia_SeUsaYSeAvisaDeWsl()
        {
            // Arrange
            string ruta = Archivo();
            PermisosArchivo permisos = Permisos(true, SinMetadata, Acl());

            // Act
            string? motivo = permisos.DescribirClaveAbierta(ruta);

            // Assert
            _ = motivo.Should().BeNull("los 0777 de Linux son ficticios: cuenta la ACL, que es solo del usuario");
            _ = permisos.Avisos.Listar().Should().ContainSingle().Which.Should().Contain($"Máquina WSL2: la clave {ruta} está en el disco de Windows").And.Contain("la protección depende de las ACL de Windows").And.NotContain("no se han podido comprobar");
        }

        [Theory]
        [InlineData(Usuarios, 0x120089)]
        [InlineData("S-1-1-0", 0x1)]
        [InlineData("S-1-5-21-9-9-9-1002", 0x1F01FF)]
        public void ClaveEnWindowsSinMetadata_QueOtroPuedeLeer_SeRechaza(string sid, int derechos)
        {
            // Arrange
            string ruta = Archivo();
            PermisosArchivo permisos = Permisos(true, SinMetadata, Acl(new PermisosArchivo.ReglaAclWindows(true, sid, derechos)));

            // Act
            string? motivo = permisos.DescribirClaveAbierta(ruta);

            // Assert
            _ = motivo.Should().Contain("disco de Windows").And.Contain($"da permisos a {sid}").And.Contain($"icacls \"C:\\Users\\ana\\.ssh\\id_ed25519\" /remove:g \"*{sid}\" y después icacls \"C:\\Users\\ana\\.ssh\\id_ed25519\" /inheritance:r /grant:r \"*{Usuario}:F\"");
            _ = permisos.Avisos.Listar().Should().BeNull("una clave rechazada no se usa: no hay nada de qué avisar");
        }

        // OWNER RIGHTS (S-1-3-4) es el dueño, que ya es el usuario: no es otro (medido en la VM: un directorio temporal creado
        // por Python lo lleva, y el humo avisaba de un known_hosts que solo era del usuario).
        [Fact]
        public void ClaveEnWindowsSinMetadata_OwnerRightsNoEsOtro()
        {
            // Arrange
            PermisosArchivo permisos = Permisos(true, SinMetadata, Acl(new PermisosArchivo.ReglaAclWindows(true, "S-1-3-4", 0x1F01FF)));

            // Act
            string? motivo = permisos.DescribirClaveAbierta(Archivo());

            // Assert
            _ = motivo.Should().BeNull();
        }

        [Fact]
        public void ClaveEnWindowsSinMetadata_DenegarAOtroNoCuenta()
        {
            // Arrange
            PermisosArchivo permisos = Permisos(true, SinMetadata, Acl(new PermisosArchivo.ReglaAclWindows(false, Usuarios, 0x1F01FF)));

            // Act
            string? motivo = permisos.DescribirClaveAbierta(Archivo());

            // Assert
            _ = motivo.Should().BeNull();
        }

        // Si la ACL no se puede comprobar (sin interoperabilidad, sin powershell.exe, o PowerShell falla), la clave se rechaza
        // (fallo cerrado) y el resultado no se guarda: la conexión siguiente lo vuelve a intentar.
        [Fact]
        public void ClaveEnWindows_SinPoderComprobarLaAcl_SeRechazaSinGuardarlo()
        {
            // Arrange
            string ruta = Archivo();
            PermisosArchivo permisos = Permisos(true, SinMetadata, PermisosArchivo.AclWindows.ConError("PowerShell: no se pudo ejecutar"));

            // Act
            string? motivo = permisos.DescribirClaveAbierta(ruta);
            string? otraVez = permisos.DescribirClaveAbierta(ruta);

            // Assert
            _ = motivo.Should().Contain("no se ha podido comprobar su ACL de Windows (PowerShell: no se pudo ejecutar)").And.Contain("native_ssh no usa una clave del disco de Windows").And.Contain("chmod 600");
            _ = otraVez.Should().Be(motivo);
            _ = _lecturasAcl.Should().Be(2, "los errores no se guardan");
            _ = permisos.Avisos.Listar().Should().BeNull();
        }

        // Del known_hosts, solo avisos también si la ACL no se puede comprobar: se sigue usando y ssh_status lo dice (el error
        // se guarda un rato: KnownHosts_ElErrorDeLaAclSeGuarda60Segundos…).
        [Fact]
        public void KnownHostsEnWindows_SinPoderComprobarLaAcl_SeAvisa()
        {
            // Arrange
            string ruta = Archivo();
            PermisosArchivo permisos = Permisos(true, SinMetadata, PermisosArchivo.AclWindows.ConError("wslpath: terminó con el código 1"));

            // Act
            permisos.RevisarKnownHosts([ruta], null);
            permisos.RevisarKnownHosts([ruta], null);

            // Assert
            _ = permisos.Avisos.Listar().Should().ContainSingle().Which.Should().Contain($"Máquina WSL2: el known_hosts {ruta} está en el disco de Windows").And.Contain("no se han podido comprobar (wslpath: terminó con el código 1)").And.Contain("sin verificar");
            _ = _lecturasAcl.Should().Be(1);
        }

        // Fuera de WSL o fuera del disco de Windows: los permisos de Linux de siempre (y no se lee la ACL).
        [Theory]
        [InlineData(false, "9p", true, false)]
        [InlineData(false, "9p", true, true)]
        [InlineData(true, "ext4", false, false)]
        public void SinLaExcepcion_CuentanLosPermisosDeLinux(bool isWsl, string tipo, bool isWindows, bool hasMetadata)
        {
            // Arrange
            PermisosArchivo permisos = Permisos(isWsl, new(tipo, isWindows, hasMetadata), Acl());

            // Act
            string? abierta = permisos.DescribirClaveAbierta(Archivo(0x1FF));
            string? cerrada = permisos.DescribirClaveAbierta(Archivo(0x180));

            // Assert
            _ = abierta.Should().Contain("permisos 0777");
            _ = cerrada.Should().BeNull();
            _ = _lecturasAcl.Should().Be(0);
            _ = permisos.Avisos.Listar().Should().BeNull();
        }

        private static readonly PermisosArchivo.InfoMontaje ConMetadata = new("9p", IsWindows: true, HasMetadata: true);

        // Con 'metadata', los permisos de Linux son reales dentro de WSL, pero no cambian la ACL: desde Windows cuenta ella
        // (medido en la VM: una clave 0600 con lectura para Usuarios en su ACL). En el disco de Windows se mira siempre la ACL
        // y, con 'metadata', además los permisos de Linux.
        [Theory]
        [InlineData(Usuarios, 0x120089)]
        [InlineData("S-1-5-21-9-9-9-1002", 0x1F01FF)]
        public void ClaveEnWindowsConMetadata_0600PeroAclAbierta_SeRechaza(string sid, int derechos)
        {
            // Arrange
            PermisosArchivo permisos = Permisos(true, ConMetadata, Acl(new PermisosArchivo.ReglaAclWindows(true, sid, derechos)));

            // Act
            string? motivo = permisos.DescribirClaveAbierta(Archivo(0x180));

            // Assert
            _ = motivo.Should().Contain("disco de Windows").And.Contain($"da permisos a {sid}");
            _ = _lecturasAcl.Should().Be(1);
        }

        [Fact]
        public void ClaveEnWindowsConMetadata_AclPropiaPero0644_SeRechazaPorLosPermisosDeLinux()
        {
            // Arrange
            PermisosArchivo permisos = Permisos(true, ConMetadata, Acl());
            string ruta = Archivo(0x1A4);

            // Act
            string? abierta = permisos.DescribirClaveAbierta(ruta);
            string? cerrada = permisos.DescribirClaveAbierta(Archivo(0x180));

            // Assert
            _ = abierta.Should().Contain("permisos 0644").And.Contain($"chmod 600 {ruta}");
            _ = cerrada.Should().BeNull();
        }

        [Fact]
        public void KnownHostsEnWindowsConMetadata_AvisaPorLaAclAunqueSea0600()
        {
            // Arrange
            string ruta = Archivo(0x180);
            PermisosArchivo permisos = Permisos(true, ConMetadata, Acl(new PermisosArchivo.ReglaAclWindows(true, Usuarios, 0x1301BF)));

            // Act
            permisos.RevisarKnownHosts([ruta], null);

            // Assert
            _ = permisos.Avisos.Listar().Should().Contain(a => a.Contains($"El known_hosts {ruta} lo pueden modificar otros usuarios", StringComparison.Ordinal) && a.Contains(Usuarios, StringComparison.Ordinal));
        }

        [Fact]
        public void KnownHostsEnWindowsConMetadata_AvisaPorLosPermisosDeLinuxAunqueLaAclSeaPropia()
        {
            // Arrange
            string ruta = Archivo(0x1B4);
            PermisosArchivo permisos = Permisos(true, ConMetadata, Acl());

            // Act
            permisos.RevisarKnownHosts([ruta], null);

            // Assert
            _ = permisos.Avisos.Listar().Should().Contain(a => a.Contains($"El known_hosts {ruta} lo pueden modificar otros usuarios (permisos 0664)", StringComparison.Ordinal));
        }

        // La ACL se lee la primera vez y se guarda; Refrescar la olvida.
        [Fact]
        public void LaAclSeLeeUnaVezPorArchivo_HastaRefrescar()
        {
            // Arrange
            string ruta = Archivo();
            PermisosArchivo permisos = Permisos(true, SinMetadata, Acl());

            // Act
            _ = permisos.DescribirClaveAbierta(ruta);
            _ = permisos.DescribirClaveAbierta(ruta);
            int antes = _lecturasAcl;
            permisos.Refrescar();
            _ = permisos.DescribirClaveAbierta(ruta);

            // Assert
            _ = antes.Should().Be(1);
            _ = _lecturasAcl.Should().Be(2);
        }

        // Del known_hosts, un error de la ACL (sin interoperabilidad, PowerShell que no responde) se guarda 60 s, solo para su
        // aviso y con la firma del archivo: cada conexión y cada ssh_status no lo vuelven a pagar. De una clave, nunca.
        [Fact]
        public void KnownHosts_ElErrorDeLaAclSeGuarda60SegundosOHastaQueCambieElArchivo()
        {
            // Arrange
            string ruta = Archivo();
            PermisosArchivo permisos = Permisos(true, SinMetadata, PermisosArchivo.AclWindows.ConError("PowerShell: no respondió en 30 s"));

            // Act
            permisos.RevisarKnownHosts([ruta], null);
            permisos.RevisarKnownHosts([ruta], null);
            int dentroDelPlazo = _lecturasAcl;
            _reloj.Avanzar(TimeSpan.FromSeconds(61));
            permisos.RevisarKnownHosts([ruta], null);
            int trasElPlazo = _lecturasAcl;
            File.AppendAllText(ruta, "y");
            permisos.RevisarKnownHosts([ruta], null);
            string[]? avisos = permisos.Avisos.Listar();
            _ = permisos.DescribirClaveAbierta(ruta);

            // Assert
            _ = dentroDelPlazo.Should().Be(1);
            _ = trasElPlazo.Should().Be(2);
            _ = _lecturasAcl.Should().Be(4, "el archivo cambió (3) y una clave no usa el error guardado (4)");
            _ = avisos.Should().ContainSingle().Which.Should().Contain("no se han podido comprobar");
        }

        // Lo que se lanza para leer la ACL (wslpath, powershell.exe) atiende el token de la conexión o de la llamada: uno que
        // no responde no hace esperar su plazo entero (30 s). Cancelado, sale la cancelación y no un error: el de un known_hosts
        // se guardaba (CaducidadErrorKnownHosts) y avisaba durante un minuto de que no se pudo comprobar su ACL, y el de una clave
        // la descartaba en una conexión que solo se había cancelado.
        [Fact]
        public void TryEjecutar_ConElTokenCancelado_MataElProcesoYSaleLaCancelacion()
        {
            // Arrange
            using CancellationTokenSource cancelacion = new(TimeSpan.FromMilliseconds(300));
            System.Diagnostics.Stopwatch reloj = System.Diagnostics.Stopwatch.StartNew();

            // Act
            Action ejecutar = () => PermisosArchivo.TryEjecutar("sleep", ["30"], TimeSpan.FromSeconds(30), cancelacion.Token, out _, out _);

            // Assert
            _ = ejecutar.Should().Throw<OperationCanceledException>().Which.CancellationToken.Should().Be(cancelacion.Token);
            _ = reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        }

        // La lectura de la ACL de un known_hosts cortada por la cancelación no se guarda: la siguiente revisión la vuelve a leer y
        // no avisa de que no se pudo comprobar.
        [Fact]
        public void KnownHostsEnWindows_LecturaDeLaAclCancelada_NoSeGuardaYLaSiguienteLaVuelveALeer()
        {
            // Arrange
            string ruta = Archivo();
            using CancellationTokenSource cancelacion = new();
            cancelacion.Cancel();
            PermisosArchivo permisos = new()
            {
                IsWsl = true,
                LeerMontaje = _ => SinMetadata,
                LeerAcl = (_, token) =>
                {
                    _lecturasAcl++;
                    token.ThrowIfCancellationRequested();
                    return Acl();
                },
                Reloj = _reloj
            };

            // Act
            Exception? fallo = Record.Exception(() => permisos.RevisarKnownHosts([ruta], null, cancelacion.Token));
            permisos.RevisarKnownHosts([ruta], null);

            // Assert
            _ = fallo.Should().BeAssignableTo<OperationCanceledException>();
            _ = _lecturasAcl.Should().Be(2, "la cancelación no se guardó como la ACL del archivo");
            _ = (permisos.Avisos.Listar() ?? []).Should().NotContain(static a => a.Contains("no se han podido comprobar", StringComparison.Ordinal));
        }

        // Con el token ya cancelado no se lanza nada.
        [Fact]
        public void TryEjecutar_ConElTokenYaCancelado_NoLanzaElProceso()
        {
            // Arrange
            using CancellationTokenSource cancelacion = new();
            cancelacion.Cancel();

            // Act
            Action ejecutar = () => PermisosArchivo.TryEjecutar("programa-que-no-existe-ns", [], TimeSpan.FromSeconds(30), cancelacion.Token, out _, out _);

            // Assert
            _ = ejecutar.Should().Throw<OperationCanceledException>("sin la comprobación previa, el proceso se intentaba lanzar y daba otro error");
        }

        // El error de PowerShell no cita su stderr (CLIXML ilegible; va a la traza interna): solo el código. El de wslpath sí.
        [Fact]
        public void TryEjecutar_SinCitarErrores_SoloElCodigo()
        {
            // Act
            bool isBien = PermisosArchivo.TryEjecutar("sh", ["-c", "echo '#< CLIXML <Objs>' >&2; exit 3"], TimeSpan.FromSeconds(10), CancellationToken.None, out _, out string? sinCitar, isCitarErrores: false);
            _ = PermisosArchivo.TryEjecutar("sh", ["-c", "echo 'ruta no válida' >&2; exit 1"], TimeSpan.FromSeconds(10), CancellationToken.None, out _, out string? citado);

            // Assert
            _ = isBien.Should().BeFalse();
            _ = sinCitar.Should().Be("terminó con el código 3");
            _ = citado.Should().Be("terminó con el código 1: ruta no válida");
            _ = PermisosArchivo.ScriptAcl(@"C:\k").Should().StartWith("$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';");
        }

        // Lo guardado (aceptada o rechazada) vale mientras el archivo sea el mismo (montaje, inodo, ctime, mtime y tamaño de
        // statx): si cambia, se vuelve a leer la ACL sin esperar a Refrescar.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void LaAclGuardada_SeVuelveALeerSiCambiaElArchivo(bool isRechazada)
        {
            // Arrange
            string ruta = Archivo();
            PermisosArchivo.AclWindows acl = isRechazada ? Acl(new PermisosArchivo.ReglaAclWindows(true, Usuarios, 0x120089)) : Acl();
            PermisosArchivo permisos = Permisos(true, SinMetadata, acl);

            // Act
            string? primera = permisos.DescribirClaveAbierta(ruta);
            _ = permisos.DescribirClaveAbierta(ruta);
            int antes = _lecturasAcl;
            File.AppendAllText(ruta, "y");
            string? tras = permisos.DescribirClaveAbierta(ruta);

            // Assert
            _ = (primera is null).Should().Be(!isRechazada);
            _ = (tras is null).Should().Be(!isRechazada);
            _ = antes.Should().Be(1);
            _ = _lecturasAcl.Should().Be(2);
        }

        // La firma de statx (los desplazamientos de struct statx de linux/stat.h): tamaño, mtime e inodo del archivo; cambia con
        // el contenido y con los permisos (ctime).
        [Fact]
        public void TryLeerFirma_LeeTamanoFechasEInodo()
        {
            // Arrange
            string ruta = Archivo(0x180);
            string otro = Archivo(0x180);

            // Act
            bool isLeida = NativeSsh.Sistema.InteropLinux.TryLeerFirma(ruta, out NativeSsh.Sistema.InteropLinux.Firma firma);
            _ = NativeSsh.Sistema.InteropLinux.TryLeerFirma(otro, out NativeSsh.Sistema.InteropLinux.Firma firmaOtro);
            File.SetUnixFileMode(ruta, (UnixFileMode)0x100);
            _ = NativeSsh.Sistema.InteropLinux.TryLeerFirma(ruta, out NativeSsh.Sistema.InteropLinux.Firma trasChmod);

            // Assert
            _ = isLeida.Should().BeTrue();
            _ = firma.Longitud.Should().Be(1);
            _ = firma.ModificacionSegundos.Should().Be(new DateTimeOffset(File.GetLastWriteTimeUtc(ruta)).ToUnixTimeSeconds());
            _ = firma.Inodo.Should().NotBe(0).And.NotBe(firmaOtro.Inodo);
            _ = firma.Montaje.Should().Be(firmaOtro.Montaje);
            _ = trasChmod.Should().NotBe(firma, "chmod cambia el ctime");
            _ = trasChmod.ModificacionSegundos.Should().Be(firma.ModificacionSegundos);
        }

        // Del known_hosts en el disco de Windows, solo avisos: si otro puede modificarlo (leerlo no cuenta).
        [Theory]
        [InlineData(0x120089, false)]
        [InlineData(0x1301BF, true)]
        [InlineData(0x4, true)]
        public void KnownHostsEnWindowsSinMetadata_AvisaSiOtroPuedeModificarlo(int derechos, bool isAviso)
        {
            // Arrange
            string ruta = Archivo();
            PermisosArchivo permisos = Permisos(true, SinMetadata, Acl(new PermisosArchivo.ReglaAclWindows(true, Usuarios, derechos)));

            // Act
            permisos.RevisarKnownHosts([ruta], null);

            // Assert
            string[] avisos = permisos.Avisos.Listar()!;
            _ = avisos.Should().Contain(a => a.Contains($"Máquina WSL2: el known_hosts {ruta} está en el disco de Windows", StringComparison.Ordinal));
            _ = avisos.Any(a => a.Contains($"El known_hosts {ruta} lo pueden modificar otros usuarios", StringComparison.Ordinal) && a.Contains(Usuarios, StringComparison.Ordinal)).Should().Be(isAviso);
        }

        // El archivo de la passphrase (o del token) y la bandeja no se usan en el disco de Windows, con 'metadata' o sin ella:
        // ahí sus permisos de Linux no protegen frente a otros usuarios de Windows (antes, con 'metadata' y chmod 600, se
        // aceptaban aunque la ACL diera lectura a Usuarios). El mensaje lo dice y da la salida (una ruta de Linux).
        [Fact]
        public void FicheroSecretoEnElDiscoDeWindows_NoSeLee()
        {
            // Arrange
            string ruta = Archivo(0x180);
            DiscoWindows.SustitutoParaPruebas.Value = r => r == ruta;
            NativeSsh.Seguridad.DescripcionSecreto descripcion = new("de la passphrase de las claves", "la passphrase", "una passphrase", "NATIVE_SSH_PASSPHRASE_FICHERO", "NATIVE_SSH_PASSPHRASE");

            // Act
            bool isLeido = NativeSsh.Seguridad.FicheroSecreto.TryLeer(ruta, NativeSsh.Sistema.InteropLinux.UsuarioEfectivo(), descripcion, out NativeSsh.Seguridad.SecretoLeido? valor, out string? error);
            DiscoWindows.SustitutoParaPruebas.Value = null;
            bool isLeidoFuera = NativeSsh.Seguridad.FicheroSecreto.TryLeer(ruta, NativeSsh.Sistema.InteropLinux.UsuarioEfectivo(), descripcion, out NativeSsh.Seguridad.SecretoLeido? valorFuera, out _);
            using NativeSsh.Seguridad.SecretoLeido? leidoFuera = valorFuera;

            // Assert
            _ = isLeido.Should().BeFalse();
            _ = valor.Should().BeNull();
            _ = error.Should().Contain($"El fichero de la passphrase de las claves ({ruta}) está en el disco de Windows").And.Contain("sistema de archivos de Linux").And.Contain("wsl.localhost");
            _ = isLeidoFuera.Should().BeTrue();
            _ = new string(valorFuera!.Caracteres).Should().Be("x");
        }

        [Fact]
        public void BandejaEnElDiscoDeWindows_NoSeUsa()
        {
            // Arrange
            string raiz = Path.Combine(_directorio, "bandeja");
            DiscoWindows.SustitutoParaPruebas.Value = r => r.StartsWith(_directorio, StringComparison.Ordinal);
            NativeSsh.Seguridad.Bandeja.BandejaLocal bandeja = NativeSsh.Seguridad.Bandeja.BandejaLocal.Crear(raiz, Path.GetTempPath(), Environment.UserName);

            // Act
            Action asegurar = bandeja.Asegurar;

            // Assert
            _ = asegurar.Should().Throw<NativeSsh.Comun.NativeSshException>().Which.Message.Should().Contain("La bandeja").And.Contain("está en el disco de Windows").And.Contain("NATIVE_SSH_BANDEJA");
            _ = Directory.Exists(raiz).Should().BeFalse("se mira antes de crear nada");
            DiscoWindows.SustitutoParaPruebas.Value = null;
        }

        [Fact]
        public void DiscoWindows_FueraDeWslNoLoEs()
        {
            // Act
            bool isDisco = DiscoWindows.IsDiscoWindows(_directorio);

            // Assert
            _ = isDisco.Should().BeFalse();
        }

        // /proc/self/mountinfo: de Windows es drvfs o 9p con aname=drvfs; 'metadata' en las opciones o dentro del aname.
        [Theory]
        [InlineData("73 59 0:47 / /mnt/c rw,noatime - 9p C:\\134 rw,dirsync,aname=drvfs;path=C:\\;uid=1000;gid=1000;symlinkroot=/mnt/,mmap,access=client,msize=65536,trans=fd,rfd=5,wfd=5", "9p", true, false)]
        [InlineData("73 59 0:47 / /mnt/c rw,noatime - 9p C:\\134 rw,dirsync,aname=drvfs;path=C:\\;uid=1000;gid=1000;metadata;umask=077;symlinkroot=/mnt/,mmap,access=client,msize=65536,trans=fd,rfd=5,wfd=5", "9p", true, true)]
        [InlineData("73 59 0:47 / /mnt/c rw,noatime shared:5 - drvfs C: rw,metadata", "drvfs", true, true)]
        [InlineData("73 59 0:47 / /mnt/c rw,noatime - drvfs C: rw", "drvfs", true, false)]
        [InlineData("73 59 0:47 / /mnt/x rw,noatime - 9p tag rw,aname=otro,trans=virtio", "9p", false, false)]
        [InlineData("73 59 259:5 / /mnt/x rw,relatime - ext4 /dev/sdb1 rw", "ext4", false, false)]
        public void InterpretarMountinfo_TipoWindowsYMetadata(string linea, string tipo, bool isWindows, bool hasMetadata)
        {
            // Arrange
            string mountinfo = "40 1 0:33 / / rw - ext4 /dev/sda1 rw\n" + linea + "\n";

            // Act
            PermisosArchivo.InfoMontaje? montaje = PermisosArchivo.InterpretarMountinfo(mountinfo, 73);

            // Assert
            _ = montaje.Should().Be(new PermisosArchivo.InfoMontaje(tipo, isWindows, hasMetadata));
            _ = PermisosArchivo.InterpretarMountinfo(mountinfo, 74).Should().BeNull();
        }

        // La ruta de Windows llega al script de PowerShell en Base64 (UTF-16LE), nunca como texto: PowerShell cierra las
        // comillas simples también con las tipográficas (‘ ’ ‚ ‛), y una ruta con ellas inyectaba órdenes (medido en la VM con
        // «x’ $(mkdir nsinyectado) ’.key»). El script es el mismo para cualquier ruta salvo el literal Base64, y ese literal
        // devuelve la ruta exacta.
        [Theory]
        [InlineData("O’Connor.key")]
        [InlineData("x’ $(mkdir nsinyectado) ’.key")]
        [InlineData("a'b.key")]
        [InlineData("a$b $(x).key")]
        [InlineData("ñandú `á` é.key")]
        [InlineData("a‚b‛c‘d.key")]
        public void ScriptAcl_LaRutaVaEnBase64YNoComoTexto(string nombre)
        {
            // Arrange
            string ruta = @"C:\Users\ana\.ssh\" + nombre;
            string referencia = PermisosArchivo.ScriptAcl(@"C:\k");

            // Act
            string script = PermisosArchivo.ScriptAcl(ruta);

            // Assert
            string base64 = LiteralBase64(script);
            _ = base64.Should().NotBeNull("la ruta va en un literal Base64");
            _ = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(base64)).Should().Be(ruta);
            _ = script.Should().NotContain(nombre);
            _ = script.Replace(base64, string.Empty, StringComparison.Ordinal).Should().Be(referencia.Replace(LiteralBase64(referencia), string.Empty, StringComparison.Ordinal), "fuera del literal Base64, el script no depende de la ruta");
        }

        // A wslpath le llega la ruta absoluta detrás de '--': ni un nombre que empieza por '-' se toma por una opción.
        [Theory]
        [InlineData("-x")]
        [InlineData("--help")]
        [InlineData("/mnt/c/k")]
        public void ArgumentosWslpath_RutaAbsolutaDetrasDeDobleGuion(string ruta)
        {
            // Act
            string[] argumentos = PermisosArchivo.ArgumentosWslpath(ruta);

            // Assert
            _ = argumentos.Should().Equal("-w", "--", Path.GetFullPath(ruta));
            _ = argumentos[2].Should().StartWith("/");
        }

        // El contenido de FromBase64String('…') (null si no está).
        private static string LiteralBase64(string script)
        {
            const string Inicio = "FromBase64String('";
            int i = script.IndexOf(Inicio, StringComparison.Ordinal);
            int fin = i < 0 ? -1 : script.IndexOf('\'', i + Inicio.Length);
            return fin < 0 ? null! : script[(i + Inicio.Length)..fin];
        }
    }
}

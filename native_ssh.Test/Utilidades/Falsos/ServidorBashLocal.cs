using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Utilidades.Falsos
{
    // Un servidor hecho con un bash local: el shell de cada sesión es un bash de la máquina que empieza en
    // 'directorioInicial' con HOME='home', como el que deja sshd tras el login (sin perfil). Sirve para lo que sshd no deja
    // simular con el usuario de las pruebas: un $HOME que no existe (sshd deja el shell en '/') o un shell que empieza en
    // otro directorio que su $HOME. El usuario es 'ana', con 'home' como directorio en passwd (el de la cuenta, el que da
    // '~ana'): cada shell corre en un espacio de nombres de usuario y de montajes propio con un /etc/passwd falso montado
    // encima (unshare; dentro, el uid y los permisos son los de quien pasa las pruebas), sin tocar la máquina. Sin canales
    // exec ni sftp: lo que los necesite falla.
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se libera en DisposeAsync.")]
    public sealed class ServidorBashLocal(string directorioInicial, string home) : IAsyncDisposable
    {
        public const string Destino = "ana@127.0.0.1:22";

        private readonly List<CanalBash> _canales = [];
        private readonly Lock _candado = new();
        private GestorSesiones? _gestor;

        public int ShellsAbiertos
        {
            get
            {
                lock (_candado)
                    return _canales.Count;
            }
        }

        // Donde empieza y qué $HOME tiene el próximo shell que se abra (los ya abiertos no cambian).
        public string DirectorioInicial { get; set; } = directorioInicial;
        public string Home { get; set; } = home;

        public GestorSesiones Gestor => _gestor ??= CrearGestor();

        public HerramientasSsh Herramientas(TimeSpan? timeout = null) => new(Gestor, Opciones()) { TimeoutForzado = timeout };

        private readonly string _directorioPasswd = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_passwd_{Guid.NewGuid():N}")).FullName;

        private static OpcionesNativeSsh Opciones() => new() { UsuarioPorDefecto = "ana" };

        private GestorSesiones CrearGestor()
        {
            OpcionesNativeSsh opciones = Opciones();
            return new GestorSesiones(new Fabrica(this), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
        }

        private CanalBash AbrirCanal()
        {
            // El passwd de este shell: 'ana' (delante de las del sistema) con el Home de ahora.
            string passwd = Path.Combine(_directorioPasswd, $"passwd_{Guid.NewGuid():N}");
            File.WriteAllText(passwd, $"ana:x:{Uid}:{Gid}::{Home}:/bin/bash\n{File.ReadAllText("/etc/passwd")}");
            CanalBash canal = new(DirectorioInicial, Home, passwd);
            lock (_candado)
                _canales.Add(canal);
            return canal;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                lock (_candado)
                {
                    foreach (CanalBash canal in _canales)
                        canal.Dispose();
                    _canales.Clear();
                }

                Directory.Delete(_directorioPasswd, recursive: true);
            }
        }

        private static readonly string Uid = NativeSsh.Test.Utilidades.Procesos.BashLocal.Ejecutar("id -u");
        private static readonly string Gid = NativeSsh.Test.Utilidades.Procesos.BashLocal.Ejecutar("id -g");

        private sealed class Fabrica(ServidorBashLocal servidor) : IFabricaConexion
        {
            public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                Task.FromResult<IConexionSsh>(new Conexion(servidor));
        }

        private sealed class Conexion(ServidorBashLocal servidor) : IConexionSsh
        {
            public bool IsConectada { get; private set; } = true;
            public IPAddress? DireccionRemota => IPAddress.Loopback;
            public bool IsServidorWindows => false;
            public string? HuellaHost => "ssh-ed25519 SHA256:bash-local";
            public ICanalShell AbrirShell(bool isSinPerfil) => servidor.AbrirCanal();
            public ICanalSftp AbrirSftp() => throw new NotSupportedException("El bash local no tiene sftp.");
            public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                throw new NotSupportedException("El bash local no tiene canales exec.");
            public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                throw new NotSupportedException("El bash local no tiene canales exec.");
            public void Dispose() => IsConectada = false;
        }

        // El shell de login es un bash sin perfil que hace 'exec bash' como el de native_ssh, en un terminal (script, de
        // util-linux) con el eco y ONLCR quitados como los pide ConexionSshNet: los errores van a la salida, como en un
        // terminal, y la sesión lee línea a línea y tiene 'stty -g' (sin terminal no abre: RutasShell).
        private sealed class CanalBash : ICanalShell
        {
            private readonly Process _bash;
            private volatile bool _isCerrado;

            public CanalBash(string directorioInicial, string home, string passwd)
            {
                // Primero un espacio de usuario con root (para montar) y el passwd falso encima del de verdad; dentro, otro
                // espacio de usuario con el uid y el gid de quien pasa las pruebas, así que los permisos son los de siempre.
                string interior = $"exec unshare --user --map-user={Uid} --map-group={Gid} script -qfec 'stty -echo -onlcr; exec bash --noediting --norc --noprofile' /dev/null";
                ProcessStartInfo inicio = new("unshare", ["--user", "--map-root-user", "--mount", "bash", "--norc", "--noprofile", "-c", $"mount --bind -- \"$0\" /etc/passwd && {interior}", passwd])
                {
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    WorkingDirectory = directorioInicial
                };
                inicio.Environment["HOME"] = home;
                inicio.Environment["PS1"] = string.Empty;
                inicio.Environment["PS2"] = string.Empty;
                foreach (string variable in (string[])["__NS_TESTIGO", "__NS_CWD", "CDPATH", "BASH_ENV", "ENV"])
                    _ = inicio.Environment.Remove(variable);
                _bash = Process.Start(inicio)!;
            }

            public int Leer(Span<byte> destino)
            {
                if (_isCerrado)
                    return 0;

                int leidos = _bash.StandardOutput.BaseStream.Read(destino);
                if (leidos == 0)
                    _isCerrado = true;
                return leidos;
            }

            public void Escribir(ReadOnlySpan<byte> datos)
            {
                _bash.StandardInput.BaseStream.Write(datos);
                _bash.StandardInput.BaseStream.Flush();
            }

            public void Dispose()
            {
                _isCerrado = true;
                try
                {
                    _bash.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException ex)
                {
                    // Ya había terminado.
                    _ = ex;
                }

                _bash.Dispose();
            }
        }
    }
}

using System.Net.Sockets;
using System.Runtime.Versioning;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Utilidades
{
    // Sockets UNIX que escuchan en un directorio propio y corto bajo la raíz de los programas de las pruebas
    // (ArnesProgramas.Raiz, en /tmp): la dirección de un socket UNIX admite como mucho 108 bytes, y el directorio de una
    // prueba, bajo un TMPDIR largo, pasa de ahí (Bind lanzaba ArgumentOutOfRangeException). Bajo esa raíz y no suelto en
    // /tmp porque las sesiones del sshd confinado tienen su propio /tmp y de él solo ven lo que se les muestra al arrancar
    // (pruebas/sshd-local.sh): la raíz existe antes que ningún sshd y SshdLocal se la muestra, también a los que ya estaban
    // en marcha cuando se crea el socket. Dispose cierra los sockets y borra lo creado, uno a uno.
    [SupportedOSPlatform("linux")]
    public sealed class SocketsUnixCortos : IDisposable
    {
        private readonly string _raiz = Directory.CreateDirectory(Path.Combine(ArnesProgramas.Raiz, $"s_{Guid.NewGuid():N}"[..14])).FullName;
        private readonly List<(Socket Socket, string Ruta)> _sockets = [];
        private readonly List<string> _directorios = [];

        // Un socket escuchando en <raíz>/<relativa> (con sus directorios), y su ruta.
        public string Escuchar(string relativa)
        {
            string ruta = Path.Combine(_raiz, relativa);
            string directorio = Path.GetDirectoryName(ruta)!;
            if (!Directory.Exists(directorio))
            {
                _ = Directory.CreateDirectory(directorio);
                _directorios.Add(directorio);
            }

            Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(ruta));
            socket.Listen(1);
            _sockets.Add((socket, ruta));
            return ruta;
        }

        public void Dispose()
        {
            foreach ((Socket socket, string ruta) in _sockets)
            {
                socket.Dispose();
                File.Delete(ruta);
            }

            for (int i = _directorios.Count - 1; i >= 0; i--)
                Directory.Delete(_directorios[i]);
            Directory.Delete(_raiz);
        }
    }
}

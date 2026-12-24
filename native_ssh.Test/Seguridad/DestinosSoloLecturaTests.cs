using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Seguridad;

namespace NativeSsh.Test.Seguridad
{
    // Formato y comparación de NATIVE_SSH_SOLO_LECTURA (CI6).
    public sealed partial class DestinosSoloLecturaTests
    {
        private static DestinoSsh Destino(string texto)
        {
            _ = DestinoSsh.TryParse(texto, "ana", out DestinoSsh destino).Should().BeTrue();
            return destino;
        }

        // Resolución falsa: prod.ejemplo → 10.0.0.5, otro.ejemplo → 10.0.0.9, mi-portatil → 127.0.1.1; nadie.ejemplo da un fallo
        // pasajero (TryAgain: el DNS no responde); cualquier otro nombre no existe (HostNotFound).
        private static Task<IPAddress[]> ResolverFalso(string nombre, CancellationToken _) => nombre switch
        {
            "prod.ejemplo" => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") }),
            "otro.ejemplo" => Task.FromResult(new[] { IPAddress.Parse("10.0.0.9") }),
            "mi-portatil" => Task.FromResult(new[] { IPAddress.Parse("127.0.1.1") }),
            "nadie.ejemplo" => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.TryAgain)),
            _ => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound))
        };

        // Configuración de ssh falsa (el HostName de una entrada con ssh -G): prod → 10.0.0.5, interno → prod.ejemplo,
        // fantasma → noexiste.ejemplo (no existe en el DNS), mal → ssh -G falla; cualquier otro nombre no es un alias (null).
        private static string? HostNameFalso(string? usuario, string servidor, int? puerto) => servidor switch
        {
            "prod" => "10.0.0.5",
            "interno" => "prod.ejemplo",
            "fantasma" => "noexiste.ejemplo",
            "mal" => throw new NativeSshException("'ssh -G' no terminó en 5 s"),
            _ => null
        };

        private static DestinosSoloLectura ConConfiguracion(string configuracion, Func<string?, string, int?, string?>? hostName = null)
        {
            _ = DestinosSoloLectura.TryParsear(configuracion, out DestinosSoloLectura destinos, out string? error, ResolverFalso).Should().BeTrue(error);
            destinos.UsarConfiguracionSsh(hostName ?? HostNameFalso);
            return destinos;
        }

        private static async Task<bool> IsSoloLecturaAsync(string configuracion, string destino)
        {
            _ = DestinosSoloLectura.TryParsear(configuracion, out DestinosSoloLectura destinos, out string? error, ResolverFalso).Should().BeTrue(error);
            return await destinos.IsSoloLecturaAsync(Destino(destino), CancellationToken.None);
        }
    }
}

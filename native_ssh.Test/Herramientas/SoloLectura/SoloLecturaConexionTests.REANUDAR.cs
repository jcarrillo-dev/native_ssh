using System.Net;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    public sealed partial class SoloLecturaConexionTests
    {
        // ssh_upload_file cuya colocación se rechaza porque el destino pasó a otra identidad: lo subido queda en la sesión
        // anterior y el error no promete reanudarlo repitiendo la llamada (el temporal de la sesión nueva es otro), ni remite a
        // ssh_cancel, que ya no alcanza a la petición terminada.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task Subida_ColocacionEnOtraIdentidad_NoPrometeReanudarNiSshCancel()
        {
            string llave = NuevaLlave("id_b");
            EscribirConfig(ConfigWebConIdentidad(Path.Combine(_directorio, "id_a")));
            _ = Crear("");
            string rutaBandeja = Path.Combine(_directorio, "bandeja");
            NativeSsh.Configuracion.OpcionesNativeSsh opciones = _opciones! with { RutaBandeja = rutaBandeja };
            await using GestorSesiones gestor = new(new FabricaConFlujoDeCanal(_fabrica), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, new NativeSsh.Ssh.ResolutorConfiguracionSsh(opciones, Microsoft.Extensions.Logging.Abstractions.NullLogger<NativeSsh.Ssh.ResolutorConfiguracionSsh>.Instance));
            HerramientasSsh herramientas = new(gestor, opciones)
            {
                AntesDeColocarSubidaPrueba = () =>
                {
                    EscribirConfig(ConfigWebConIdentidad(llave));
                    return Task.CompletedTask;
                }
            };
            string envio = Path.Combine(rutaBandeja, NativeSsh.Seguridad.Bandeja.BandejaLocal.NombreEnvio);
            _ = Directory.CreateDirectory(envio);
            File.SetUnixFileMode(rutaBandeja, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(envio, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllBytesAsync(Path.Combine(envio, "subida.bin"), []);
            string sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData([]));
            _guionExtra = comando =>
            {
                const string Aguja = "printf 'D %s %s\\n' '";
                int idx = comando.IndexOf(Aguja, StringComparison.Ordinal);
                return idx >= 0
                    ? new RespuestaFalsa($"D {comando[(idx + Aguja.Length)..(idx + Aguja.Length + 32)]} /tmp/ns-ana/subidas\nH sha256sum\nS 0\n", 0)
                    : comando.Contains("W %s", StringComparison.Ordinal) && comando.Contains("/tmp/ns-ana/subidas/", StringComparison.Ordinal)
                    ? new RespuestaFalsa($"H sha256sum\nS 0\nW {sha256}\n", 0)
                    : null;
            };

            NativeSshException ex = (await FluentActions.Awaiting(() => herramientas.SubirArchivoAsync("web", "subida.bin", "/tmp/destino.bin", esperarSegundos: 10)).Should().ThrowAsync<NativeSshException>()).Which;

            _ = ex.Message.Should().Contain("La colocación de '/tmp/destino.bin' no se hizo")
                .And.Contain("repetir la llamada no lo reanuda, empieza de cero en la sesión nueva")
                .And.NotContain("ssh_cancel").And.NotContain("para reanudar");
        }

        private sealed class FabricaConFlujoDeCanal(FabricaFalsa interna) : IFabricaConexion
        {
            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new ConexionConFlujoDeCanal(await interna.ConectarAsync(destino, cancellationToken));
        }

        // Los canales exec con flujo de la fábrica falsa, como un canal exec normal cuya salida va al flujo.
        private sealed class ConexionConFlujoDeCanal(IConexionSsh interna) : IConexionSsh
        {
            public bool IsConectada => interna.IsConectada;

            public IPAddress? DireccionRemota => interna.DireccionRemota;

            public bool IsServidorWindows => interna.IsServidorWindows;

            public string? HuellaHost => interna.HuellaHost;

            public ICanalShell AbrirShell(bool isSinPerfil) => interna.AbrirShell(isSinPerfil);

            public ICanalSftp AbrirSftp() => interna.AbrirSftp();

            public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);

            public async Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
            {
                ResultadoCanalExec r = await interna.EjecutarExecAsync(comando, 1024 * 1024, alConfirmarseApertura, cancellationToken);
                if (salida is not null && !r.Salida.IsEmpty)
                    salida.Write(r.Salida.Span);
                return r with { Salida = ReadOnlyMemory<byte>.Empty, BytesFlujo = r.Salida.Length };
            }

            public void Dispose() => interna.Dispose();
        }
    }
}

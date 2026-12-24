using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Herramientas.Lectura
{
    // Lo que devuelve un canal exec (stdout, stderr, la línea de fin y lo recortado delante de la marca) llega en arrays que
    // nadie más usa: en cuanto la herramienta ha sacado de ellos su respuesta, o el error, quedan a cero. También cuando la
    // sesión rechaza el resultado (el programa no arrancó) o lo vacía (plazo vencido): lo que llegó y no se devuelve no se
    // queda en memoria hasta que el recolector lo pise. La fábrica recuerda los arrays que dio cada canal.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class SalidaCanalExecBorradaTests : IAsyncLifetime
    {
        private const string Contenido = "CLAVE_SECRETA=valor-de-prueba\nOTRA=4711\n";
        private readonly OpcionesNativeSsh _opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
        private readonly FabricaQueRecuerda _fabrica;
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;
        private Func<string, RespuestaFalsa?> _guion = _ => null;

        public SalidaCanalExecBorradaTests()
        {
            _fabrica = new FabricaQueRecuerda(new FabricaFalsa(comando => _guion(comando) ?? new RespuestaFalsa(string.Empty, 0)));
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, _opciones);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        // Los arrays que dieron los canales cuyo script nombra 'aguja'.
        private byte[][] ArraysDe(string aguja) => [.. _fabrica.Dados.Where(d => d.Script.Contains(aguja, StringComparison.Ordinal)).Select(d => d.Array)];

        private static void ExigirACero(byte[][] arrays)
        {
            _ = arrays.Should().NotBeEmpty("el canal tiene que haber devuelto algo");
            _ = arrays.Sum(a => a.Length).Should().BePositive();
            foreach (byte[] array in arrays)
                _ = array.Should().OnlyContain(b => b == 0, "lo que devolvió el canal exec queda a cero cuando la herramienta termina");
        }

        [Fact]
        public async Task LecturaCorrecta_LosBytesDelCanalQuedanACero()
        {
            // Arrange
            _guion = comando => comando.Contains("/srv/app/.env", StringComparison.Ordinal) ? new RespuestaFalsa(Contenido, 0) : null;

            // Act
            string texto = await _herramientas.LeerArchivoAsync("servidor", "/srv/app/.env");

            // Assert
            _ = texto.Should().Contain("CLAVE_SECRETA=valor-de-prueba");
            ExigirACero(ArraysDe("/srv/app/.env"));
        }

        [Fact]
        public async Task LecturaConError_LosBytesDelCanalQuedanACero()
        {
            // Arrange
            _guion = comando => comando.Contains("/srv/app/.env", StringComparison.Ordinal) ? new RespuestaFalsa(Contenido + "Error: sin permiso de lectura: /srv/app/.env\n", 1) : null;

            // Act
            Exception? error = await Record.ExceptionAsync(() => _herramientas.LeerArchivoAsync("servidor", "/srv/app/.env"));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            ExigirACero(ArraysDe("/srv/app/.env"));
        }

        // El shell de login no llegó al programa: lo que llegó (aquí, por stderr) es suyo, la sesión lo rechaza y la herramienta no
        // lo ve.
        [Fact]
        public async Task ProgramaSinArrancar_LosBytesDelCanalQuedanACero()
        {
            // Arrange
            _guion = comando => comando.Contains("/srv/app/.env", StringComparison.Ordinal) ? new RespuestaFalsa(string.Empty, 0, BytesErrores: System.Text.Encoding.ASCII.GetBytes("bash: /home/ana/.bashrc: CLAVE_SECRETA=valor-de-prueba: orden no encontrada\n"), IsSinPrograma: true) : null;

            // Act
            Exception? error = await Record.ExceptionAsync(() => _herramientas.LeerArchivoAsync("servidor", "/srv/app/.env"));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            ExigirACero(ArraysDe("/srv/app/.env"));
        }

        // Con el plazo remoto vencido (124) el programa no espera el recuento de su salida y la sesión entrega el resultado sin
        // ella, que nadie comprobó: el array de esa salida ya no está en el resultado, y también queda a cero.
        [Fact]
        public async Task PlazoRemotoVencido_LaSalidaQueNoSeEntregaQuedaACero()
        {
            // Arrange
            _guion = comando => comando.Contains("/srv/app/.env", StringComparison.Ordinal) ? new RespuestaFalsa(Contenido, 124, IsSinRecuento: true) : null;

            // Act
            Exception? error = await Record.ExceptionAsync(() => _herramientas.LeerArchivoAsync("servidor", "/srv/app/.env"));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            ExigirACero(ArraysDe("/srv/app/.env"));
        }

        [Fact]
        public async Task Info_LosBytesDelSondeoQuedanACero()
        {
            // Arrange
            _guion = comando => comando.Contains("uname", StringComparison.Ordinal) ? new RespuestaFalsa("dato-del-sondeo-4711\n", 0) : null;

            // Act
            _ = await Record.ExceptionAsync(() => _herramientas.InformarHerramientaAsync("servidor"));

            // Assert
            ExigirACero(ArraysDe("uname"));
        }

        private sealed class FabricaQueRecuerda(IFabricaConexion interna) : IFabricaConexion
        {
            public ConcurrentQueue<(string Script, byte[] Array)> Dados { get; } = new();

            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new Conexion(await interna.ConectarAsync(destino, cancellationToken), Dados);

            private sealed class Conexion(IConexionSsh interna, ConcurrentQueue<(string Script, byte[] Array)> dados) : IConexionSsh
            {
                public bool IsConectada => interna.IsConectada;
                public IPAddress? DireccionRemota => interna.DireccionRemota;
                public bool IsServidorWindows => interna.IsServidorWindows;
                public string? HuellaHost => interna.HuellaHost;
                public string? DescripcionSsh => interna.DescripcionSsh;

                public ICanalShell AbrirShell(bool isSinPerfil) => interna.AbrirShell(isSinPerfil);

                public async Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    ResultadoCanalExec resultado = await interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);
                    string script = ScriptExec.Decodificar(comando);
                    foreach (ReadOnlyMemory<byte> memoria in (ReadOnlyMemory<byte>[])[resultado.Salida, resultado.Errores, resultado.Fin, resultado.Recortado])
                        if (MemoryMarshal.TryGetArray(memoria, out ArraySegment<byte> segmento) && segmento.Array is { Length: > 0 } array)
                            dados.Enqueue((script, array));
                    return resultado;
                }

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

                public ICanalSftp AbrirSftp() => interna.AbrirSftp();

                public void Dispose() => interna.Dispose();
            }
        }
    }
}

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // Una bajada de tres trozos con tres canales contra un servidor que nunca tiene más de un canal abierto a la vez (como
    // MaxSessions 1), con los canales de los trabajadores uno detrás de otro: el primero termina y cierra antes de que los
    // demás abran el suyo (lo que hace la carga en el sshd real). native_ssh no puede saber cuántos canales tuvo el servidor
    // a la vez (por exec, el servidor cierra cada canal de trozo por su cuenta), así que la respuesta no dice un número de
    // canales; antes decía «con 3 canal(es)» con un servidor que nunca tuvo dos. Por sftp, los canales de más no se abren
    // si el primero ya vació la cola.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync o con await using.")]
    public sealed class TrozosUnCanalALaVezTests : IAsyncLifetime
    {
        private const int Trozo = 64 * 1024;
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(10);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_uncanal_{Guid.NewGuid():N}")).FullName;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        private async Task<(ResultadoComando Resultado, FabricaUnCanalALaVez Fabrica)> BajarAsync(bool isSftp)
        {
            byte[] datos = new byte[3 * Trozo];
            Random.Shared.NextBytes(datos);
            string nombre = isSftp ? "sftp" : "exec";
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                RutaBandeja = Path.Combine(_directorio, $"bandeja_{nombre}"),
                PrefijoParciales = Path.Combine(_directorio, $"parciales_{nombre}", "ns"),
                TamanoTrozoTransferencia = Trozo,
                CanalesTransferencia = 3
            };
            _ = Directory.CreateDirectory(Path.GetDirectoryName(opciones.PrefijoParciales)!);
            FabricaUnCanalALaVez fabrica = new(datos, isSftp);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones)
            {
                // Por sftp, el reparto sigue cuando el primer canal ya vació la cola y se cerró.
                TrozosPrueba = isSftp ? new HerramientasSsh.GanchosTrozosPrueba(null, null, () => fabrica.PrimerCanalSftpCerrado.Task.WaitAsync(Limite)) : null
            };
            ResultadoComando r = await h.BajarArchivoAsync("ana@servidor", "/srv/tres.bin", "tres.bin", esperarSegundos: 10).ComoComando();
            _ = File.ReadAllBytes(Path.Combine(opciones.RutaBandeja, "recv", "tres.bin")).Should().Equal(datos);
            return (r, fabrica);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Bajada_ConUnServidorDeUnCanalALaVez_NoDiceUnNumeroDeCanales(bool isSftp)
        {
            // Act
            (ResultadoComando r, FabricaUnCanalALaVez fabrica) = await BajarAsync(isSftp);

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = fabrica.MaxSimultaneos.Should().Be(1, "el servidor nunca tuvo más de un canal abierto a la vez");
            _ = r.Salida.Should().Contain(isSftp ? "Vía sftp" : "Vía exec").And.NotContain("canal(es)");
        }

        [Fact]
        public async Task Bajada_PorSftp_ConLaColaYaVacia_NoAbreMasCanales()
        {
            // Act
            (ResultadoComando r, FabricaUnCanalALaVez fabrica) = await BajarAsync(isSftp: true);

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = fabrica.LeerAperturasSftp().Should().Be(1, "el primer canal ya bajó los tres trozos: los de más no tendrían nada que hacer");
        }

        // Un servidor que nunca tiene más de un canal abierto a la vez (rechaza el segundo, CanalRechazadoException) y que, por
        // exec, no abre el canal del segundo trozo hasta que se cierra el del primero, ni el del tercero hasta el del segundo
        // (los tres trabajadores ya tomaron su trozo de la cola); por sftp, el tercer canal no se abre hasta que se cierra el
        // segundo.
        private sealed class FabricaUnCanalALaVez(byte[] datos, bool isSftp) : IFabricaConexion
        {
            private int _activos;
            private int _maxSimultaneos;
            private int _aperturasSftp;
            private int _ordenTrozoExec;
            private readonly TaskCompletionSource _primerExecCerrado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _segundoExecCerrado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _segundoSftpCerrado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly SemaphoreSlim _trozosTomados = new(0, 2);

            public TaskCompletionSource PrimerCanalSftpCerrado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int MaxSimultaneos => Volatile.Read(ref _maxSimultaneos);
            public int LeerAperturasSftp() => Volatile.Read(ref _aperturasSftp);

            public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                Task.FromResult<IConexionSsh>(new Conexion(this));

            private void EntrarCanal()
            {
                int ahora = Interlocked.Increment(ref _activos);
                if (ahora > 1)
                {
                    _ = Interlocked.Decrement(ref _activos);
                    throw new CanalRechazadoException("Un solo canal a la vez.");
                }

                int previo;
                while (ahora > (previo = Volatile.Read(ref _maxSimultaneos)) && Interlocked.CompareExchange(ref _maxSimultaneos, ahora, previo) != previo)
                {
                }
            }

            private void SalirCanal() => _ = Interlocked.Decrement(ref _activos);

            private static ResultadoCanalExec Resultado(string comando, int bytes) => new(0, null, ReadOnlyMemory<byte>.Empty, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaErrores(ScriptExec.Nonce(comando)) + ConstructorComandoExec.LineaFinErrores(ScriptExec.Nonce(comando))), false, true)
            {
                NonceInicio = ScriptExec.Nonce(comando),
                Fin = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFin(ScriptExec.Nonce(comando), 0, bytes)),
                BytesFlujo = bytes
            };

            private sealed class Conexion(FabricaUnCanalALaVez dueno) : IConexionSsh
            {
                public bool IsConectada => true;
                public IPAddress? DireccionRemota => IPAddress.Loopback;
                public bool IsServidorWindows => false;
                public string? HuellaHost => "SHA256:falsa";
                public string? DescripcionSsh => "falsa";

                public ICanalShell AbrirShell(bool isSinPerfil) => throw new NotSupportedException();

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    dueno.EntrarCanal();
                    try
                    {
                        alConfirmarseApertura();
                        byte[] salida = Encoding.UTF8.GetBytes($"H sha256sum\nS {dueno.Datos.Length}\nW {Convert.ToHexStringLower(SHA256.HashData(dueno.Datos))}\n");
                        return Task.FromResult(Resultado(comando, salida.Length) with { Salida = salida, BytesFlujo = null });
                    }
                    finally
                    {
                        dueno.SalirCanal();
                    }
                }

                public async Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    string script = ScriptExec.Decodificar(comando);
                    // La comprobación del archivo (al empezar y al terminar): su tamaño y su sha256.
                    if (!script.Contains("\nleer_tramo '", StringComparison.Ordinal))
                    {
                        dueno.EntrarCanal();
                        try
                        {
                            alConfirmarseApertura();
                            byte[] bytes = Encoding.UTF8.GetBytes($"H sha256sum\nS {dueno.Datos.Length}\nW {Convert.ToHexStringLower(SHA256.HashData(dueno.Datos))}\n");
                            salida!.Write(bytes);
                            alAvanzar(bytes.Length);
                            return Resultado(comando, bytes.Length);
                        }
                        finally
                        {
                            dueno.SalirCanal();
                        }
                    }

                    int orden = Interlocked.Increment(ref dueno._ordenTrozoExec);
                    if (orden is 2 or 3)
                        _ = dueno._trozosTomados.Release();
                    if (orden == 2)
                        await dueno._primerExecCerrado.Task.WaitAsync(Limite, cancellationToken);
                    else if (orden >= 3)
                        await dueno._segundoExecCerrado.Task.WaitAsync(Limite, cancellationToken);

                    dueno.EntrarCanal();
                    try
                    {
                        alConfirmarseApertura();
                        if (orden == 1)
                        {
                            // Los otros dos trabajadores ya tomaron su trozo antes de que el primero termine el suyo.
                            _ = await dueno._trozosTomados.WaitAsync(Limite, cancellationToken);
                            _ = await dueno._trozosTomados.WaitAsync(Limite, cancellationToken);
                        }

                        string[] partes = script[(script.LastIndexOf("\nleer_tramo '", StringComparison.Ordinal) + 1)..].Trim().Split(' ');
                        int desde = int.Parse(partes[2], System.Globalization.CultureInfo.InvariantCulture);
                        int longitud = int.Parse(partes[3], System.Globalization.CultureInfo.InvariantCulture);
                        salida!.Write(dueno.Datos, desde, longitud);
                        alAvanzar(longitud);
                        return Resultado(comando, longitud);
                    }
                    finally
                    {
                        dueno.SalirCanal();
                        if (orden == 1)
                            _ = dueno._primerExecCerrado.TrySetResult();
                        else if (orden == 2)
                            _ = dueno._segundoExecCerrado.TrySetResult();
                    }
                }

                public ICanalSftp AbrirSftp()
                {
                    if (!dueno.IsSftp)
                        throw new SubsistemaRechazadoException("Sin sftp.", new InvalidOperationException("sin sftp"));

                    int n = Interlocked.Increment(ref dueno._aperturasSftp);
                    if (n == 3)
                        _ = dueno._segundoSftpCerrado.Task.Wait(Limite);
                    dueno.EntrarCanal();
                    return new CanalSftp(dueno, n);
                }

                public void Dispose()
                {
                }
            }

            private byte[] Datos => datos;

            private bool IsSftp => isSftp;

            private sealed class CanalSftp(FabricaUnCanalALaVez dueno, int orden) : ICanalSftp
            {
                private int _cerrado;

                public void Escribir(string ruta, long desplazamiento, Stream origen) => throw new NotSupportedException();

                public long Leer(string ruta, long desplazamiento, long longitud, Stream destino, Action<long> alAvanzar)
                {
                    int n = (int)Math.Min(longitud, dueno.Datos.Length - desplazamiento);
                    destino.Write(dueno.Datos, (int)desplazamiento, n);
                    alAvanzar(n);
                    return n;
                }

                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _cerrado, 1) != 0)
                        return;

                    dueno.SalirCanal();
                    if (orden == 1)
                        _ = dueno.PrimerCanalSftpCerrado.TrySetResult();
                    else if (orden == 2)
                        _ = dueno._segundoSftpCerrado.TrySetResult();
                }
            }
        }
    }
}

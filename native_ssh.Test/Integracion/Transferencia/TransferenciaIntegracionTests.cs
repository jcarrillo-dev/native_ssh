using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // ssh_upload_file y ssh_download_file contra el sshd local. Las mismas pruebas por sftp (sshd con el subsistema)
    // y por la vía de reserva (sshd sin él: canales exec con dd). El servidor es esta misma máquina: lo subido se lee
    // directamente del disco. Trozos de 256 KiB para que un archivo de pocos MiB tenga muchos.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    [SupportedOSPlatform("linux")]
    public abstract partial class TransferenciaIntegracionTests : IAsyncLifetime
    {
        protected const int Trozo = 256 * 1024;

        private readonly SshdLocal _sshd;
        private protected readonly GestorSesiones _gestor;

        protected TransferenciaIntegracionTests(SshdLocal sshd, string via)
        {
            _sshd = sshd;
            Via = via;
            Directorio = Path.Combine(Path.GetTempPath(), $"ns_trans_{Guid.NewGuid():N}");
            _ = Directory.CreateDirectory(Path.Combine(Directorio, "remoto"));
            Opciones = sshd.Opciones() with
            {
                RutaBandeja = Path.Combine(Directorio, "bandeja"),
                PrefijoParciales = Path.Combine(Directorio, "parciales", "ns"),
                TamanoTrozoTransferencia = Trozo,
                CanalesTransferencia = 3
            };
            _ = Directory.CreateDirectory(Path.Combine(Directorio, "parciales"));
            _gestor = new GestorSesiones(sshd.Fabrica(Opciones), new LimitadorConexiones(Opciones, TimeProvider.System), new RegistroPeticiones(Opciones, TimeProvider.System), Opciones, TimeProvider.System, NullLoggerFactory.Instance);
        }

        protected string Via { get; }
        protected string Directorio { get; }
        protected OpcionesNativeSsh Opciones { get; }
        protected string Destino => _sshd.Destino.Clave;
        protected string Envio => Path.Combine(Opciones.RutaBandeja!, BandejaLocal.NombreEnvio);
        protected string Recepcion => Path.Combine(Opciones.RutaBandeja!, BandejaLocal.NombreRecepcion);
        protected string ParcialesRecepcion => Path.Combine(Opciones.RutaBandeja!, BandejaLocal.NombreParcialesRecepcion);
        protected string Remoto(string nombre) => Path.Combine(Directorio, "remoto", nombre);
        protected string DirectorioParciales => Path.Combine(Directorio, "parciales", $"ns-{_sshd.Usuario}", "subidas");

        protected HerramientasSsh Herramientas(OpcionesNativeSsh? opciones = null, TimeSpan? pausa = null) => new(_gestor, opciones ?? Opciones) { PausaEntreTrozos = pausa ?? TimeSpan.Zero };

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                await _gestor.DisposeAsync();
            }
            finally
            {
                if (Directory.Exists(Directorio))
                    Directory.Delete(Directorio, recursive: true);
            }
        }

        protected static byte[] Aleatorio(int bytes)
        {
            byte[] datos = new byte[bytes];
            Random.Shared.NextBytes(datos);
            // Con NUL a propósito (un binario que la vía de texto no admitiría).
            for (int i = 0; i < datos.Length; i += 997)
                datos[i] = 0;
            return datos;
        }

        protected byte[] EnEnvio(string nombre, byte[] datos)
        {
            _ = Herramientas(); // la bandeja la crea la herramienta; aquí se crea antes para dejar el archivo
            BandejaLocal bandeja = BandejaLocal.Crear(Opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.Asegurar();
            File.WriteAllBytes(Path.Combine(Envio, nombre), datos);
            return datos;
        }

        protected async Task<ResultadoComando> EsperarFinAsync(HerramientasSsh herramientas, string id)
        {
            for (int i = 0; i < 20; i++)
            {
                ResultadoComando r = await herramientas.LeerSalidaAsync(id, 0, 30).ComoComando();
                if (r.Estado.IsFinal())
                    return r;
            }

            throw new TimeoutException($"La transferencia {id} no terminó.");
        }

        protected async Task<ResultadoComando> SubirAsync(string nombreLocal, string ruta, bool isOverwrite = false, int esperar = 120)
        {
            HerramientasSsh h = Herramientas();
            ResultadoComando r = await h.SubirArchivoAsync(Destino, nombreLocal, ruta, isOverwrite, sudo: false, timeoutSegundos: 600, esperarSegundos: esperar).ComoComando();
            return r.Estado.IsFinal() ? r : await EsperarFinAsync(h, r.Id);
        }

        protected async Task<ResultadoComando> BajarAsync(string ruta, string nombreLocal, bool isOverwrite = false, int esperar = 120)
        {
            HerramientasSsh h = Herramientas();
            ResultadoComando r = await h.BajarArchivoAsync(Destino, ruta, nombreLocal, isOverwrite, timeoutSegundos: 600, esperarSegundos: esperar).ComoComando();
            return r.Estado.IsFinal() ? r : await EsperarFinAsync(h, r.Id);
        }
    }

    // Un flujo que entrega lo leído en tramos de 1–7 KiB con pausas cortas: cada tramo sale en su propio paquete del canal.
    internal sealed class FlujoIrregular(Stream interno) : Stream
    {
        private int _lecturas;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => interno.Length;

        public override long Position
        {
            get => interno.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (++_lecturas % 7 == 0)
                Thread.Sleep(2);
            return interno.Read(buffer, offset, Math.Min(count, Random.Shared.Next(1024, (7 * 1024) + 1)));
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Deja pasar solo los primeros 'maximo' bytes de lo que se escribe (como un 'dd count=' que contó lecturas cortas).
    internal sealed class FlujoCortado(Stream interno, int maximo) : Stream
    {
        private int _escritos;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _escritos;

        public override long Position
        {
            get => _escritos;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            int caben = Math.Max(0, Math.Min(count, maximo - _escritos));
            if (caben > 0)
                interno.Write(buffer, offset, caben);
            _escritos += caben;
        }

        public override void Flush() => interno.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [Collection(ColeccionSshdSftp.Nombre)]
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class TransferenciaSftpTests(SshdLocalSftp sshd) : TransferenciaIntegracionTests(sshd.Sshd, "sftp")
    {
        // ssh_status no enseña bytes de una transferencia sin su vía. El primer canal sftp mueve trozos en cuanto se abre, y el
        // reparto sigue en otra continuación (en el grupo de hilos, que con carga tarda): se retiene esa continuación hasta que
        // haya bytes, y se mira ssh_status entonces. Solo por sftp: por exec, la vía se fija antes de lanzar los canales.
        [Fact]
        public async Task SshStatus_ConBytesYaMovidos_DiceLaVia_AunqueElRepartoNoHayaSeguido()
        {
            // Arrange
            byte[] datos = EnEnvio("via.bin", Aleatorio(4 * Trozo));
            ResumenTransferencia? visto = null;
            HerramientasSsh? h = null;
            h = new HerramientasSsh(_gestor, Opciones with { CanalesTransferencia = 1 })
            {
                TrozosPrueba = new HerramientasSsh.GanchosTrozosPrueba(null, null, TrasAbrirseElPrimero: async () =>
                {
                    await EsperasPrueba.EsperarHastaAsync(() => EnCurso(h!) is { Bytes: > 0 }, EsperasPrueba.LimiteShell);
                    visto = EnCurso(h!);
                })
            };

            // Act
            ResultadoComando r = await h.SubirArchivoAsync(Destino, "via.bin", Remoto("via.bin"), esperarSegundos: 0).ComoComando();
            ResultadoComando fin = r.Estado.IsFinal() ? r : await EsperarFinAsync(h, r.Id);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            _ = visto.Should().NotBeNull("el primer canal se abrió y movió trozos");
            _ = visto!.Bytes.Should().BePositive();
            _ = visto.Via.Should().Be("sftp", "ssh_status ya enseña bytes de esta transferencia");
            _ = File.ReadAllBytes(Remoto("via.bin")).Should().Equal(datos);
        }

        // La única transferencia de esta prueba (cada prueba tiene su gestor), mientras sigue en curso.
        private static ResumenTransferencia? EnCurso(HerramientasSsh h) => h.Estado().Transferencias?.SingleOrDefault(t => !t.Estado.IsFinal());
    }

    [Collection(ColeccionSshdAislado.Nombre)]
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class TransferenciaExecTests(SshdLocalAislado aislado) : TransferenciaIntegracionTests(aislado.Sshd, "exec");
}

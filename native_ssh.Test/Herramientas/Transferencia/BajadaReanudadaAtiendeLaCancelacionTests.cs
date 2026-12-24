using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Comun;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // Una bajada que reanuda con todo el temporal ya en la bandeja no baja ningún trozo: solo calcula el sha256 de lo que tiene
    // (cada trozo y el archivo entero) y coloca. Ese cálculo atiende ssh_cancel y ssh_disconnect entre trozos, en el del archivo
    // entero, en la copia de la base de overwrite y antes de colocar: «ssh_cancel la corta y borra lo bajado», y la cortada por
    // ssh_disconnect termina con error y conserva lo bajado. Antes nada miraba la cancelación desde el script de comprobación
    // hasta colocar: se completaba y colocaba el archivo (medido por el AOT con 480 MiB: 26 s sin atender ssh_cancel).
    // Las ventanas se colocan con ganchos (AntesDeSha256LocalPrueba, AntesDeColocarBajadaPrueba y el script de comprobación),
    // sin esperas por tiempo.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class BajadaReanudadaAtiendeLaCancelacionTests : IAsyncLifetime
    {
        private const int Trozo = 64 * 1024;
        private const int Trozos = 4;
        private const string Destino = "ana@127.0.0.1";
        private static readonly TimeSpan Limite = EsperasPrueba.LimiteShell;

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_reanudada_{Guid.NewGuid():N}")).FullName;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        // ssh_cancel mientras se mira el primer trozo del temporal: no se miran los demás, termina cancelada y lo bajado se borra.
        [Fact]
        public async Task CancelarMientrasMiraLosTrozosDelTemporal_LaCortaYBorraLoBajado()
        {
            // Arrange
            Bajada b = new(_directorio, "cancelar_trozos");
            b.EscribirTemporalEntero();
            TaskCompletionSource entrado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HerramientasSsh h = b.Herramientas(antesDelSha256: async i =>
            {
                if (i != 0)
                    return;
                _ = entrado.TrySetResult();
                await soltar.Task.WaitAsync(Limite).ConfigureAwait(false);
            });

            // Act
            ResultadoComando lanzada = await h.BajarArchivoAsync(Destino, "/srv/origen.bin", "destino.bin", esperarSegundos: 0).ComoComando();
            await entrado.Task.WaitAsync(Limite);
            Task<ResultadoComando> cancelada = h.CancelarAsync(lanzada.Id).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => b.Gestor.BuscarPeticion(lanzada.Id).TokenInterrupcion.IsCancellationRequested, Limite);
            soltar.SetResult();
            _ = await cancelada.WaitAsync(Limite);
            ResultadoComando final = await h.LeerSalidaAsync(lanzada.Id, esperarSegundos: 30).ComoComando();
            await b.Gestor.DisposeAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado, final.Salida);
            _ = b.MiradosLocales.Should().Equal([0], "tras ssh_cancel no se mira ningún trozo más ni el archivo entero");
            _ = File.Exists(b.Temporal).Should().BeFalse("ssh_cancel borra lo bajado");
            _ = File.Exists(b.Recibido).Should().BeFalse("no se coloca nada");
        }

        // Mientras mira con su sha256 lo que ya tiene en la bandeja, la fase lo dice (ssh_status); antes seguía en «comprobando el
        // archivo en el servidor», que ya había terminado.
        [Fact]
        public async Task MientrasMiraLoQueYaTiene_LaFaseLoDice()
        {
            // Arrange
            Bajada b = new(_directorio, "fase");
            b.EscribirTemporalEntero();
            TaskCompletionSource<string> lanzada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            string? fase = null;
            HerramientasSsh h = b.Herramientas(antesDelSha256: async i =>
            {
                if (i != 0)
                    return;
                string id = await lanzada.Task.WaitAsync(Limite).ConfigureAwait(false);
                fase = b.Gestor.BuscarPeticion(id).Transferencia!.Fase;
            });

            // Act
            ResultadoComando primera = await h.BajarArchivoAsync(Destino, "/srv/origen.bin", "destino.bin", esperarSegundos: 0).ComoComando();
            lanzada.SetResult(primera.Id);
            ResultadoComando final = await h.LeerSalidaAsync(primera.Id, esperarSegundos: 30).ComoComando();
            await b.Gestor.DisposeAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Completado, final.Salida);
            _ = fase.Should().Be("comprobando con su sha256 lo que ya hay bajado en la bandeja");
        }

        // ssh_disconnect mientras se mira el primer trozo: la bajada termina con el error del cierre y conserva lo bajado para
        // reanudar; no coloca nada.
        [Fact]
        public async Task DisconnectMientrasMiraLosTrozosDelTemporal_TerminaConErrorYConservaLoBajado()
        {
            // Arrange
            Bajada b = new(_directorio, "disconnect_trozos");
            b.EscribirTemporalEntero();
            Task? desconexion = null;
            HerramientasSsh h = b.Herramientas(antesDelSha256: async i =>
            {
                if (i != 0)
                    return;
                SesionShell sesion = b.Gestor.ListarSesiones().Single();
                desconexion = b.Gestor.DesconectarConLimpiezaAsync(b.Gestor.ParsearDestino(Destino));
                await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada && sesion.TokenCierre.IsCancellationRequested, Limite).ConfigureAwait(false);
            });

            // Act
            ResultadoComando lanzada = await h.BajarArchivoAsync(Destino, "/srv/origen.bin", "destino.bin", esperarSegundos: 0).ComoComando();
            ResultadoComando final = await h.LeerSalidaAsync(lanzada.Id, esperarSegundos: 30).ComoComando();
            await desconexion!.WaitAsync(Limite);
            await b.Gestor.DisposeAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Error, final.Salida);
            _ = final.Salida.Should().Contain("se cerró (ssh_disconnect)").And.Contain("Lo bajado se conserva");
            _ = b.MiradosLocales.Should().Equal([0], "tras ssh_disconnect no se mira ningún trozo más ni el archivo entero");
            _ = File.Exists(b.Temporal).Should().BeTrue("lo bajado se conserva para reanudar");
            _ = File.Exists(b.Recibido).Should().BeFalse("no se coloca nada");
        }

        // ssh_cancel mientras se calcula el sha256 del archivo entero: no se llega a colocar.
        [Fact]
        public async Task CancelarMientrasMiraElArchivoEntero_NoLlegaAColocar()
        {
            // Arrange
            Bajada b = new(_directorio, "cancelar_entero");
            b.EscribirTemporalEntero();
            int colocaciones = 0;
            TaskCompletionSource entrado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HerramientasSsh h = b.Herramientas(antesDelSha256: async i =>
            {
                if (i != -1)
                    return;
                _ = entrado.TrySetResult();
                await soltar.Task.WaitAsync(Limite).ConfigureAwait(false);
            }, antesDeColocar: () =>
            {
                _ = Interlocked.Increment(ref colocaciones);
                return Task.CompletedTask;
            });

            // Act
            ResultadoComando lanzada = await h.BajarArchivoAsync(Destino, "/srv/origen.bin", "destino.bin", esperarSegundos: 0).ComoComando();
            await entrado.Task.WaitAsync(Limite);
            Task<ResultadoComando> cancelada = h.CancelarAsync(lanzada.Id).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => b.Gestor.BuscarPeticion(lanzada.Id).TokenInterrupcion.IsCancellationRequested, Limite);
            soltar.SetResult();
            _ = await cancelada.WaitAsync(Limite);
            ResultadoComando final = await h.LeerSalidaAsync(lanzada.Id, esperarSegundos: 30).ComoComando();
            await b.Gestor.DisposeAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado, final.Salida);
            _ = colocaciones.Should().Be(0, "el sha256 del archivo entero atiende ssh_cancel: no se llega a la colocación");
            _ = File.Exists(b.Temporal).Should().BeFalse("ssh_cancel borra lo bajado");
            _ = File.Exists(b.Recibido).Should().BeFalse("no se coloca nada");
        }

        // ssh_cancel justo antes de colocar, con todo ya comprobado: no se coloca, aunque su token aún no se haya cancelado
        // (ssh_cancel lo cancela en el pool, un poco después de pedirlo: aquí se pide en el propio gancho, que vuelve enseguida a
        // la bajada, como cuando llega a la vez que la colocación).
        [Fact]
        public async Task CancelarJustoAntesDeColocar_NoColoca()
        {
            // Arrange
            Bajada b = new(_directorio, "cancelar_colocar");
            b.EscribirTemporalEntero();
            TaskCompletionSource<string> lanzadaId = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HerramientasSsh? herramientas = null;
            Task<ResultadoComando>? cancelada = null;
            HerramientasSsh h = b.Herramientas(antesDelSha256: null, antesDeColocar: async () =>
            {
                string id = await lanzadaId.Task.WaitAsync(Limite).ConfigureAwait(false);
                cancelada = herramientas!.CancelarAsync(id).ComoComando();
            });
            herramientas = h;

            // Act
            ResultadoComando lanzada = await h.BajarArchivoAsync(Destino, "/srv/origen.bin", "destino.bin", esperarSegundos: 0).ComoComando();
            lanzadaId.SetResult(lanzada.Id);
            await EsperasPrueba.EsperarHastaAsync(() => cancelada is not null, Limite);
            _ = await cancelada!.WaitAsync(Limite);
            ResultadoComando final = await h.LeerSalidaAsync(lanzada.Id, esperarSegundos: 30).ComoComando();
            await b.Gestor.DisposeAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado, final.Salida);
            _ = File.Exists(b.Recibido).Should().BeFalse("no se coloca nada tras ssh_cancel");
            _ = File.Exists(b.Temporal).Should().BeFalse("ssh_cancel borra lo bajado");
        }

        // La marca de ssh_cancel con su token aún sin cancelar (ssh_cancel lo cancela en el pool, un poco después de pedirlo) justo
        // antes de colocar: es la ventana de la guarda de la marca, sin carrera. La marca se pone a mano en el gancho, sin tocar el
        // token (en CancelarJustoAntesDeColocar_NoColoca el pool podía cancelarlo antes y la guarda no se ejercía): sin ella, se
        // colocaba.
        [Fact]
        public async Task MarcaDeCancelacionConElTokenSinCancelar_NoColoca()
        {
            // Arrange
            Bajada b = new(_directorio, "marca_colocar");
            b.EscribirTemporalEntero();
            TaskCompletionSource<string> lanzadaId = new(TaskCreationOptions.RunContinuationsAsynchronously);
            bool? isTokenCancelado = null;
            HerramientasSsh h = b.Herramientas(antesDelSha256: null, antesDeColocar: async () =>
            {
                string id = await lanzadaId.Task.WaitAsync(Limite).ConfigureAwait(false);
                Peticion peticion = b.Gestor.BuscarPeticion(id)!;
                CampoCancelacionSolicitada.SetValue(peticion, true);
                isTokenCancelado = peticion.TokenInterrupcion.IsCancellationRequested;
            });

            // Act
            ResultadoComando lanzada = await h.BajarArchivoAsync(Destino, "/srv/origen.bin", "destino.bin", esperarSegundos: 0).ComoComando();
            lanzadaId.SetResult(lanzada.Id);
            ResultadoComando final = await h.LeerSalidaAsync(lanzada.Id, esperarSegundos: 30).ComoComando();
            await b.Gestor.DisposeAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = isTokenCancelado.Should().BeFalse("precondición: el token aún no estaba cancelado al colocar; solo la marca");
            _ = File.Exists(b.Recibido).Should().BeFalse("con la marca de ssh_cancel no se coloca, aunque su token aún no se haya cancelado");
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado, final.Salida);
        }

        // La marca de ssh_cancel de una petición (Peticion._isCancelacionSolicitada), que la prueba pone sin cancelar su token.
        private static readonly FieldInfo CampoCancelacionSolicitada = typeof(Peticion).GetField("_isCancelacionSolicitada", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Peticion ya no tiene el campo _isCancelacionSolicitada: la prueba de la marca antes de colocar hay que rehacerla.");

        // ssh_disconnect justo antes de colocar, con todo ya comprobado: no se coloca; termina con el error del cierre y conserva
        // lo bajado.
        [Fact]
        public async Task DisconnectJustoAntesDeColocar_NoColocaYConservaLoBajado()
        {
            // Arrange
            Bajada b = new(_directorio, "disconnect_colocar");
            b.EscribirTemporalEntero();
            Task? desconexion = null;
            HerramientasSsh h = b.Herramientas(antesDelSha256: null, antesDeColocar: async () =>
            {
                SesionShell sesion = b.Gestor.ListarSesiones().Single();
                desconexion = b.Gestor.DesconectarConLimpiezaAsync(b.Gestor.ParsearDestino(Destino));
                await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada && sesion.TokenCierre.IsCancellationRequested, Limite).ConfigureAwait(false);
            });

            // Act
            ResultadoComando lanzada = await h.BajarArchivoAsync(Destino, "/srv/origen.bin", "destino.bin", esperarSegundos: 0).ComoComando();
            ResultadoComando final = await h.LeerSalidaAsync(lanzada.Id, esperarSegundos: 30).ComoComando();
            await desconexion!.WaitAsync(Limite);
            await b.Gestor.DisposeAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Error, final.Salida);
            _ = final.Salida.Should().Contain("se cerró (ssh_disconnect)");
            _ = File.Exists(b.Recibido).Should().BeFalse("no se coloca nada tras ssh_disconnect");
            _ = File.Exists(b.Temporal).Should().BeTrue("lo bajado se conserva para reanudar");
        }

        // Con overwrite, el archivo local que se sustituye sirve de base: su copia en el temporal nuevo atiende ssh_cancel (pedido
        // con la comprobación del servidor ya dada) y no se llega a mirar ningún trozo.
        [Fact]
        public async Task CancelarAntesDeCopiarLaBaseDeOverwrite_NoCopiaNiMiraTrozos()
        {
            // Arrange
            Bajada b = new(_directorio, "cancelar_base");
            b.EscribirBaseLocal();
            using ManualResetEventSlim cancelada = new(false);
            TaskCompletionSource comprobando = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // El script de comprobación ya tiene su respuesta: la bajada sigue con ella aunque se cancele ahora.
            b.AlComprobar = () =>
            {
                _ = comprobando.TrySetResult();
                _ = cancelada.Wait(Limite);
            };
            HerramientasSsh h = b.Herramientas(antesDelSha256: _ => Task.CompletedTask);

            // Act
            ResultadoComando lanzada = await h.BajarArchivoAsync(Destino, "/srv/origen.bin", "destino.bin", overwrite: true, esperarSegundos: 0).ComoComando();
            string id = lanzada.Id;
            await comprobando.Task.WaitAsync(Limite);
            Task<ResultadoComando> cancelacion = h.CancelarAsync(id).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => b.Gestor.BuscarPeticion(id).TokenInterrupcion.IsCancellationRequested, Limite);
            cancelada.Set();
            _ = await cancelacion.WaitAsync(Limite);
            ResultadoComando final = await h.LeerSalidaAsync(id, esperarSegundos: 30).ComoComando();
            await b.Gestor.DisposeAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = b.Comprobaciones.Should().Be(1, "precondición: el servidor dio su comprobación");
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado, final.Salida);
            _ = b.MiradosLocales.Should().BeEmpty("la copia de la base atiende ssh_cancel: no se llega a mirar ningún trozo");
            _ = File.ReadAllBytes(b.Recibido).Should().Equal(b.Base, "el archivo local no se sustituye");
            _ = File.Exists(b.Temporal).Should().BeFalse("ssh_cancel borra el temporal");
        }

        // Una bajada de Trozos trozos contra un servidor falso que solo responde al script de comprobación (el tamaño, el sha256
        // del archivo y el de cada trozo): con el temporal entero no se baja nada.
        [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor lo libera cada prueba.")]
        private sealed class Bajada : IFabricaConexion
        {
            private readonly List<int> _mirados = [];
            private int _comprobaciones;

            public Bajada(string raiz, string nombre)
            {
                string directorio = Directory.CreateDirectory(Path.Combine(raiz, nombre)).FullName;
                Datos = new byte[Trozos * Trozo];
                Random.Shared.NextBytes(Datos);
                Base = new byte[Datos.Length];
                Random.Shared.NextBytes(Base);
                Opciones = new OpcionesNativeSsh
                {
                    UsuarioPorDefecto = "ana",
                    RutaBandeja = Path.Combine(directorio, "bandeja"),
                    PrefijoParciales = Path.Combine(directorio, "parciales", "ns"),
                    TamanoTrozoTransferencia = Trozo,
                    CanalesTransferencia = 1
                };
                BandejaLocal.Crear(Opciones.RutaBandeja, directorio, "ana").Asegurar();
                Temporal = Path.Combine(Opciones.RutaBandeja, "recv.parcial", ".destino.bin.ns_parcial");
                Recibido = Path.Combine(Opciones.RutaBandeja, "recv", "destino.bin");
            }

            public byte[] Datos { get; }
            public byte[] Base { get; }
            public OpcionesNativeSsh Opciones { get; }
            public string Temporal { get; }
            public string Recibido { get; }
            public GestorSesiones Gestor { get; private set; } = null!;
            public Action? AlComprobar { get; set; }
            public int Comprobaciones => Volatile.Read(ref _comprobaciones);

            public int[] MiradosLocales
            {
                get
                {
                    lock (_mirados)
                        return [.. _mirados];
                }
            }

            // Lo de una bajada anterior cortada justo antes de colocar: el temporal entero.
            public void EscribirTemporalEntero()
            {
                File.WriteAllBytes(Temporal, Datos);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(Temporal, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            // El archivo local que overwrite=true sustituye (y sirve de base), sin temporal.
            public void EscribirBaseLocal() => File.WriteAllBytes(Recibido, Base);

            public HerramientasSsh Herramientas(Func<int, Task>? antesDelSha256, Func<Task>? antesDeColocar = null)
            {
                Gestor = new GestorSesiones(this, new LimitadorConexiones(Opciones, TimeProvider.System), new RegistroPeticiones(Opciones, TimeProvider.System), Opciones, TimeProvider.System, NullLoggerFactory.Instance);
                return new HerramientasSsh(Gestor, Opciones)
                {
                    AntesDeSha256LocalPrueba = antesDelSha256 is null ? null : async i =>
                    {
                        lock (_mirados)
                            _mirados.Add(i);
                        await antesDelSha256(i).ConfigureAwait(false);
                    },
                    AntesDeColocarBajadaPrueba = antesDeColocar
                };
            }

            public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) => Task.FromResult<IConexionSsh>(new Conexion(this));

            private byte[] Comprobacion()
            {
                _ = Interlocked.Increment(ref _comprobaciones);
                StringBuilder salida = new(string.Create(CultureInfo.InvariantCulture, $"H sha256sum\nS {Datos.Length}\nW {Convert.ToHexStringLower(SHA256.HashData(Datos))}\n"));
                for (int i = 0; i < Trozos; i++)
                    _ = salida.Append(CultureInfo.InvariantCulture, $"T {i} {Trozo} {Convert.ToHexStringLower(SHA256.HashData(Datos.AsSpan(i * Trozo, Trozo)))}\n");
                AlComprobar?.Invoke();
                return Encoding.UTF8.GetBytes(salida.ToString());
            }

            private sealed class Conexion(Bajada dueno) : IConexionSsh
            {
                public bool IsConectada => true;
                public IPAddress? DireccionRemota => IPAddress.Loopback;
                public bool IsServidorWindows => false;

                public ICanalShell AbrirShell(bool isSinPerfil) => throw new NotSupportedException();

                public ICanalSftp AbrirSftp() => throw new NotSupportedException("con el temporal entero no se baja ningún trozo");

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    alConfirmarseApertura();
                    byte[] salida = dueno.Comprobacion();
                    string nonce = ScriptExec.Nonce(comando);
                    return Task.FromResult(new ResultadoCanalExec(0, null, salida, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaErrores(nonce) + ConstructorComandoExec.LineaFinErrores(nonce)), false, true)
                    {
                        NonceInicio = nonce,
                        Fin = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFin(nonce, 0, salida.Length))
                    });
                }

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    alConfirmarseApertura();
                    byte[] bytes = dueno.Comprobacion();
                    salida?.Write(bytes);
                    alAvanzar(bytes.Length);
                    string nonce = ScriptExec.Nonce(comando);
                    return Task.FromResult(new ResultadoCanalExec(0, null, ReadOnlyMemory<byte>.Empty, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaErrores(nonce) + ConstructorComandoExec.LineaFinErrores(nonce)), false, true)
                    {
                        NonceInicio = nonce,
                        Fin = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFin(nonce, 0, bytes.Length)),
                        BytesFlujo = bytes.Length
                    });
                }

                public void Dispose()
                {
                }
            }
        }
    }
}
